using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;
using VortexArena.Common.Menu;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Net;
using VortexArena.Net.Transport;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// The client's network driver — connects to a <see cref="ServerNet"/>, streams the local player's
/// <see cref="InputCommand"/>s up, and applies the authoritative snapshots that come back: the local player
/// is <b>predicted + reconciled</b> (via <see cref="PredictionBuffer"/> + <see cref="Reconciler"/>) and every
/// remote entity is <b>interpolated</b> (via a per-entity <see cref="InterpolationBuffer"/>). Effect,
/// temp-entity and notification messages are decoded and surfaced as C# events for the renderer to consume.
///
/// Per host frame the host calls, in order:
/// <list type="number">
///   <item><see cref="Poll"/> — pump the transport (handshake + snapshots + event bundles arrive here);</item>
///   <item><see cref="SendInput"/> — sample the local input, push it to the ring buffer, predict forward, and
///         send the redundant input tail to the server.</item>
/// </list>
/// then reads <see cref="PredictedOrigin"/> (+ <see cref="PredictedStairOffset"/>) for the local camera and
/// <see cref="SampleRemote"/> for each remote entity's render pose.
///
/// The movement maths is injected as an <see cref="IMovementStep"/> (the host wraps the shared deterministic
/// <see cref="Movement"/> sim over a scratch entity — see <see cref="EntityMovementStep"/>) so this driver
/// stays movement-agnostic and the SAME sim runs client-side prediction and server-side authority.
///
/// The client also echoes the latest snapshot's server-time in each input frame so the server can MEASURE its
/// round-trip latency for lag compensation (antilag.qc), and refreshes its predictor movement-vars from the
/// server's replicated <see cref="MoveVarsBlock"/> so prediction reads authoritative physics, not constants.
/// TODO(net): a client-side interpolation delay / jitter buffer tuned to RTT (we interpolate at the latest
/// received server time, which is correct but minimally buffered). The predict/reconcile/interpolate core is complete.
/// </summary>
public sealed partial class ClientNet : IDisposable
{
    private INetClientTransport _transport;
    private readonly Func<INetClientTransport?>? _reconnectFactory;
    private readonly PredictionBuffer _inputBuffer = new();
    private readonly Reconciler _reconciler;
    private readonly Func<InputCommand> _sampleInput;

    // reconnect: remembered target + loss detection so a dropped link can be re-established.
    private string _host = "";
    private int _port;
    private bool _wasConnected;

    // rate tuning: minimum seconds between input-frame transmits (0 = every tick). The redundant tail makes a
    // lower send rate loss-tolerant; raising this trades a little input latency for bandwidth (DP cl_netrate).
    private float _lastInputSend;

    private readonly BitWriter _writer = new(512);

    // delta-decompression baseline ring (reconstructs each snapshot from the server-named baseline).
    private readonly ClientSnapshotHistory _snapHistory = new();
    private readonly List<int> _staleScratch = new();

    // remote entities, keyed by their server net id.
    private readonly Dictionary<int, RemoteEntity> _remotes = new();
    private readonly Dictionary<int, NetEntityState> _brushModels = new();
    private readonly Dictionary<int, BrushTrack> _brushTracks = new();
    internal IReadOnlyDictionary<int, NetEntityState> BrushModels => _brushModels;
    internal event Action<IReadOnlyDictionary<int, NetEntityState>>? BrushesChanged;

    /// <summary>A remote client's solid bodies for the other players, in the world its movement is predicted in.
    /// Null on a listen server, where the real players stand in that world.</summary>
    internal RemotePlayerCollision? PlayerCollision { get; set; }

    internal sealed class BrushTrack
    {
        public readonly InterpolationBuffer Interp = new();
        public float LastServerTime;
        public NetEntityState State;
    }

    internal sealed class RemoteEntity
    {
        public readonly InterpolationBuffer Interp = new();
        public float LastServerTime;     // serverprevtime for the next Note()
        public NetEntityState State;     // latest decoded properties (model/frame/health/team) for the renderer
        public StairSmoother? Stairs;    // players only
    }

    /// <summary>The client's own network entity id (assigned by the server at handshake). 0 until accepted.</summary>
    public int LocalNetId { get; private set; }

    /// <summary>True once the server has accepted the build-parity handshake.</summary>
    public bool Accepted { get; private set; }

    /// <summary>The server tick rate (Hz) advertised at handshake (drives interpolation/decay timing).</summary>
    public float ServerTickRate { get; private set; } = 72f;

    /// <summary>The latest server time carried by a snapshot (the clock we interpolate remote entities at).</summary>
    public float LatestServerTime { get; private set; }

    /// <summary>
    /// The ENTITY render clock: the time every remote player model is drawn at (ClientEntityView) and the time a
    /// camera director samples its subject at (T77), named once so the two cannot drift apart — a camera sampled
    /// on another clock than the model it films trails or leads it by up to a snapshot interval. Aliases
    /// <see cref="PlayerRenderTime"/> so camera directors and <see cref="ClientEntityView"/> stay in exact phase.
    /// </summary>
    public float RemoteRenderTime => PlayerRenderTime;
    /// <summary>Monotonic revision bumped whenever a snapshot updates remote entities or disconnects clear them.</summary>
    public uint SnapshotRevision { get; private set; }
    /// <summary>True after a complete entity set has been decoded for the current connection, even if empty.</summary>
    public bool HasEntitySnapshot { get; private set; }
    private bool _hasSnapshot;
    private float _lastMoveVarsTime = -1f;
    private float _lastResolvedMoveVarsTime = -1f;
    private float _lastScoreInfoTime = -1f;
    private float _lastScoreboardTime = -1f;
    private float _lastModeStatusTime = -1f;

    /// <summary>The round-trip latency to the server in milliseconds (ENet's smoothed RTT estimate), or -1 when
    /// not connected — the value the HUD ping readout shows. ~0 on a loopback listen server, the real ping on a
    /// remote one. Distinct from the server-side antilag RTT (which the server measures from the snapshot echo).</summary>
    public int PingMs => _transport.RoundTripMs();

    /// <summary>Packet loss to the server in percent, as ENet measures it; -1 when not connected.</summary>
    public float PacketLossPercent
        => _transport.GetStats().Loss is >= 0 and var loss ? (float)(loss / 65536.0 * 100.0) : -1f;

    /// <summary>Payload bytes received and sent on this connection.</summary>
    public (long In, long Out) PayloadBytes => (_transport.PayloadBytesIn, _transport.PayloadBytesOut);

    /// <summary>The current predicted local origin (Quake space) — what the camera follows.</summary>
    // ---- DP cl_movement / cl_nolerp (r16 A/B switches) -------------------------------------------------
    // UseClientMovement=false (DP `cl_movement 0`): the VIEW rides the server-authoritative owner state —
    // extrapolated by the owner velocity over the sub-snapshot remainder — instead of the local prediction.
    // Commands still go to the server (movement stays server-authoritative); only the rendered origin
    // switches. The DP-faithful no-prediction mode, and the clean discriminator for prediction-path bugs.
    // NoLerp (DP `cl_nolerp 1`): remote entities render their raw newest snapshot state (no two-snapshot
    // interpolation). NetGame pushes both flags + RenderNow (the interp-domain clock) each frame.
    public bool UseClientMovement = true;
    public void ResetSmoothing() => _reconciler.ResetError();
    public WarpFrame ViewFrame => UseClientMovement ? _reconciler.Predicted.WarpFrame : _serverState.WarpFrame;
    public bool NoLerp;
    public float RenderNow;
    // Positions, body angles, lean and action clips share one presentation time.
    // Sampling at LatestServerTime always returns the newest endpoint.
    public float PlayerRenderTime => NoLerp ? LatestServerTime : RenderNow;
    private NVec3 _ownerOrigin, _ownerVelocity;
    private float _ownerTime = -1f;

    public NVec3 PredictedOrigin => UseClientMovement || _ownerTime < 0f
        ? _reconciler.Predicted.Origin
        : _ownerOrigin + _ownerVelocity * Math.Clamp(RenderNow - _ownerTime, 0f, 0.1f);

    /// <summary>The local player's own latest decoded entity state (kind/model/health/team/flags), captured from
    /// the snapshot before it is skipped for interpolation (we predict our own origin, not interpolate it). Lets
    /// the own name tag (chase_active + hud_shownames_self) read the same entcs slice QC iterates for self. Null
    /// until the first snapshot carrying the local entity arrives. Origin/angles here are the last SERVER values —
    /// the camera/own-tag should pair this with <see cref="PredictedOrigin"/> for the live position.</summary>
    public NetEntityState? LocalState { get; private set; }

    /// <summary>The current predicted local velocity (Quake space).</summary>
    public NVec3 PredictedVelocity => UseClientMovement || _ownerTime < 0f
        ? _reconciler.Predicted.Velocity
        : _ownerVelocity;

    /// <summary>Diagnostic (camera-trace): the magnitude (qu) of the last reconcile's prediction error — ~0 when
    /// client predict and server authority agree (the command-driven, fps-independent target); a steady nonzero
    /// value is the rubberband; a one-shot spike is a teleport/respawn.</summary>
    public float LastReconcileError => _reconciler.LastReconcileError;

    /// <summary>Owner HUD stats from the last snapshot (health/armor), for the client HUD.</summary>
    public int Health { get; private set; }
    public int Armor { get; private set; }

    /// <summary>Owner inventory stats from the last snapshot (QC the ammo RES_* STATs + STAT_WEAPONS +
    /// IT_UNLIMITED_AMMO + the STAT_ITEMS flag bits) — feeds the full HUD's ammo/weapons/powerups panels on a
    /// pure remote client (NetGame's HUD mirror player). One struct, read in lockstep with the server's
    /// <c>OwnerInventory.Write</c>.</summary>
    /// <remarks>The ammo and weapons are the predicted ones while the weapons are predicted.</remarks>
    public VortexArena.Net.OwnerInventory LocalInventory => PredictedWeapons?.ToInventory() ?? _serverInventory;
    private VortexArena.Net.OwnerInventory _serverInventory = VortexArena.Net.OwnerInventory.None;

    /// <summary>Whether the PREDICTED local player is on the ground this frame (the reconciler's live predicted
    /// state, seeded from the owner block's onground bool) — feeds the HUD mirror's OnGround flag so the
    /// physics/strafehud panels take the same ground branches on a pure client as on the listen host.</summary>
    public bool PredictedOnGround => _reconciler.Predicted.OnGround;
    public VortexArena.Common.Physics.LedgeMotion PredictedLedge => _reconciler.Predicted.Ledge;

    /// <summary>QC view punch (<c>punchangle</c>): the weapon-recoil view kick the server applies on firing and
    /// decays (PM_check_punch). Added to the rendered view angles ONLY (not the aim), so the gun kicks the
    /// camera without skewing where shots go. Owner-replicated; zero while not recently fired.</summary>
    public NVec3 PunchAngle { get; private set; }

    /// <summary>QC view punch ORIGIN kick (<c>punchvector</c>, PM_check_punch, decayed 30u/s): the weapon-recoil
    /// origin kick added to the rendered view ORIGIN ONLY (<c>vieworg += view_punchvector</c>, cl_player.qc:570),
    /// not the aim. Owner-replicated; zero while not recently fired (stock content never drives it non-zero).</summary>
    public NVec3 PunchVector { get; private set; }

    /// <summary>
    /// QC <c>STAT(RESPAWN_TIME)</c>: the absolute sim time the local player becomes/became respawnable while
    /// dead, NEGATED while a respawn is imminent (DEAD_RESPAWNING) and 0 while alive. The HUD shows the
    /// remaining countdown (<c>|RespawnTimeStat| − LatestServerTime</c>) / "Press fire to respawn".
    /// </summary>
    public float RespawnTimeStat { get; private set; }

    /// <summary>
    /// QC <c>spectatee_status</c>: 0 = the local client is a live player; <see cref="LocalNetId"/> = observing
    /// (free-fly, not following anyone); another player's net id (&gt;0) = spectating that player (the camera +
    /// HUD should track that entity). See <see cref="IsObserving"/> / <see cref="SpectatingNetId"/>.
    /// </summary>
    public int SpectateeStatus { get; private set; }

    /// <summary>QC <c>spectatee_status_changed_time</c>: the server time of the snapshot in which
    /// <see cref="SpectateeStatus"/> last changed. Drives the 1-second shownames grace window in which the freshly-followed player's own name tag
    /// stays visible even with <c>hud_shownames_self</c> off (<c>Draw_ShowNames</c>).</summary>
    public float SpectateeStatusChangedTime { get; private set; }

    /// <summary>QC STAT(MOVEVARS_HIGHSPEED) per-player: the server's resolved top-speed multiplier for the local
    /// player (Speed powerup / speed·disability buffs / entrap nade folded in). 1 while none are active. The host
    /// mirrors this onto the prediction carrier each frame so client prediction scales speed like authority.</summary>
    public float LocalSpeedMultiplier { get; private set; } = 1f;

    /// <summary>Server-replicated per-owner gravity multiplier (0 = 1.0x default, e.g. 0.375 inside Xoylent's
    /// <c>trigger_gravity</c>), active conveyor velocity, and ground brush mover carry state.</summary>
    public OwnerMoveCarry LocalMoveCarry { get; private set; } = OwnerMoveCarry.None;
    public float LocalGravity => LocalMoveCarry.Gravity;
    public NVec3 LocalConveyorMoveDir => LocalMoveCarry.ConveyorMoveDir;
    public int LocalGroundBrushNetId => LocalMoveCarry.GroundBrushNetId;
    public NVec3 LocalGroundVelocity => LocalMoveCarry.GroundVelocity;
    public bool PredictedOnGroundMover => _reconciler.Predicted.OnGroundMover;
    public NVec3 PredictedMoverCarryOffset => _reconciler.Predicted.MoverCarryOffset;

    /// <summary>True when the local client is observing (free-fly) and not following any specific player.</summary>
    public bool IsObserving => SpectateeStatus != 0 && SpectateeStatus == LocalNetId;

    /// <summary>The net id of the player the local client is spectating (following), or 0 if not following one.</summary>
    public int SpectatingNetId => (SpectateeStatus != 0 && SpectateeStatus != LocalNetId) ? SpectateeStatus : 0;

    // Spawn/respawn settle-snap state: a freshly spawned player teleports to the spawn point and falls to the
    // floor; the client predicts the whole fall instantly while the server lands tick-by-tick, so the reconcile
    // would fold that prediction LEAD into the view smoother. We snap (clear smoothing) until the server lands.
    private bool _wasAliveLastSnap;
    private bool _settlingAfterSpawn;

    /// <summary>
    /// Runs the local player's weapons ahead of the server, or null while there is no map to run them in. The host
    /// installs it with the map. Fed here with every command issued and every weapon state the server reports.
    /// </summary>
    public VortexArena.Net.WeaponPredictor? Predictor { get; set; }

    private readonly VortexArena.Net.OwnerWeaponState _incomingWeapons = new();

    /// <summary>The state of the local player's weapons to show: predicted if that is running, or null.</summary>
    public VortexArena.Net.OwnerWeaponState? PredictedWeapons
        => SpectateeStatus == 0 && Predictor is { Running: true } weapons ? weapons.State : null;

    /// <summary>The local player's active weapon id (registry id; -1 = none/holstered), from the owner block —
    /// the first-person viewmodel selector (QC wepent m_weapon → viewmodels[slot].activeweapon).</summary>
    /// <remarks>The predicted one while the weapons are predicted. A weapon that is still busy defers the switch,
    /// so until it is done the gun shown is the one in hand; the server applies the same rule to what it sends.</remarks>
    public int ActiveWeaponId => PredictedWeapons is { } mine
        ? mine.Phase == VortexArena.Common.Framework.WeaponFireState.InUse && mine.HeldWeaponId >= 0
            ? mine.HeldWeaponId : mine.ActiveWeaponId
        : _serverActiveWeaponId;
    private int _serverActiveWeaponId = -1;

    /// <summary>The last networked scoreboard (per-player columns + team totals), for the client scoreboard HUD. Null until first received.</summary>
    public VortexArena.Net.ScoreboardWire? LatestScoreboard { get; private set; }

    /// <summary>The last received score LAYOUT (QC ENT_CLIENT_SCORES_INFO): the active gametype/teamplay + the
    /// applied per-mode label/flag set, for the client scoreboard HUD's per-mode columns. Null until first received.
    /// Already applied to the shared <see cref="VortexArena.Common.Gameplay.Scoring.GameScores"/> when set.</summary>
    public VortexArena.Net.ScoreInfoBlock.Decoded? LatestScoreInfo { get; private set; }

    /// <summary>The latest per-mode round/objective HUD status (T53): the CA/FT alive counts + eliminated ids,
    /// the KH OBJECTIVE_STATUS key pack, the Survival role + disclosed hunter ids. Null until a tracked mode
    /// sends one. Consumers: NetGame.UpdateModIcons (ModIconsPanel) + UpdateScoreboard (eliminated grey-out).</summary>
    public VortexArena.Net.GametypeStatusBlock.Decoded? LatestModeStatus { get; private set; }

    /// <summary>The Race / CTS timer, splits and records, or the Assault role, of the player this client plays, spectates
    /// or follows in a replay. Null when there is none (another mode, a free observer).</summary>
    public VortexArena.Net.ModeHud? LatestModeHud { get; private set; }

    /// <summary>[T57] The local player's own per-weapon accuracy bytes (QC ENT_CLIENT_ACCURACY, owner-only):
    /// one QC accuracy_byte per Registry&lt;Weapon&gt; id (0 = never fired, 1..101 = pct+1, 255 = &gt;100%).
    /// Empty until the first owner block carrying the array arrives; updated only when the server's
    /// <see cref="LocalAccuracyGeneration"/> moves. NetGame polls the generation and decodes these into the
    /// scoreboard/weapons-panel accuracy grids.</summary>
    public byte[] LocalAccuracyBytes { get; private set; } = System.Array.Empty<byte>();

    /// <summary>[T57] The owner accuracy change counter the server replicated (QC the accuracy SendFlags
    /// generation). NetGame compares this against its last-fed value to rebuild the accuracy dictionaries only
    /// on a change.</summary>
    public int LocalAccuracyGeneration { get; private set; }

    /// <summary>[W-wepent-charges] The owner-only weapon-HUD ring scalars (QC the networked wepent.* fields:
    /// vortex charge/chargepool, clip load/size, hagar load/max, mine count/limit, arc heat), replicated on the
    /// owner block. <see cref="NetGame.UpdateCrosshairWeaponRings"/> feeds these to the crosshair on a pure
    /// remote / dedicated-server client (a listen host reads the same values off its LocalServerPlayer instead).
    /// Defaults to the panel's "no data" sentinels until the first snapshot.</summary>
    public VortexArena.Net.OwnerWeaponRings LocalWeaponRings { get; private set; } = VortexArena.Net.OwnerWeaponRings.None;

    /// <summary>QC STAT(PRESSED_KEYS): the view-player's held-key bitset (KEY_FORWARD..KEY_ATCK2, bits 0..7),
    /// replicated on the owner block — the local player's own keys while playing, the spectatee's keys while
    /// following. Feeds <see cref="NetGame"/>'s pressedkeys/strafe HUD cluster on a remote client (a listen host
    /// can read its own input locally).</summary>
    public int OwnerPressedKeys { get; private set; }

    /// <summary>The stair-smoothing Z offset to subtract from <see cref="PredictedOrigin"/> Z when placing the
    /// camera (so it glides over steps). Advanced by the REAL frame delta <paramref name="frameDt"/> (clamped),
    /// NOT the server-synced render clock — the rebasing clock's quantized jumps made the view jitter up/down.</summary>
    public float PredictedStairOffset(float frameDt, bool groundNetworkEntity = false)
        => _reconciler.GetStairSmoothOffset(frameDt, groundNetworkEntity);

    /// <summary>
    /// Push the live stair-smoothing tunables into the reconciler before reading <see cref="PredictedStairOffset"/>.
    /// <paramref name="smoothSpeed"/> is <c>cl_stairsmoothspeed</c> (&lt;= 0 turns smoothing OFF, matching the
    /// reference's single-cvar semantics); <paramref name="stepHeight"/> is the live <c>sv_stepheight</c> (the lag
    /// clamp); the two port-extension knobs (<c>cl_stairsmooth_snapspeed</c> / <c>cl_stairsmooth_catchuptime</c>)
    /// gate the airborne snap on vertical speed and scale the catch-up so a fast climb doesn't yank the camera.
    /// Cheap (a few field writes); call once per render frame so live cvar edits take effect immediately.
    /// </summary>
    public void ConfigureStairSmoothing(float smoothSpeed, float stepHeight, float snapSpeed, float catchupTime)
    {
        if (smoothSpeed <= 0f)
        {
            _reconciler.StairSmoothTime = 0f;       // cl_stairsmoothspeed <= 0 => off (reference semantics)
        }
        else
        {
            _reconciler.StairSmoothTime = 1f;
            _reconciler.StairSmoothSpeed = smoothSpeed;
        }
        if (stepHeight > 0f) _reconciler.StairStepHeight = stepHeight;
        if (snapSpeed > 0f) _reconciler.StairSnapVerticalSpeed = snapSpeed;
        _reconciler.StairCatchupTime = catchupTime >= 0f ? catchupTime : 0f;
    }

    /// <summary>The prediction-error smoothing offset to add to the rendered origin (decays to zero).</summary>
    public NVec3 PredictionErrorOffset(float now) => _reconciler.GetPredictionErrorOrigin(now);

    /// <summary>The prediction-error smoothing offset to add to the rendered VELOCITY (decays to zero) — QC
    /// <c>this.velocity += CSQCPlayer_GetPredictionErrorV()</c> (cl_player.qc). Feeds the view-effect velocity
    /// (bob/sway + sub-tic eye extrapolation) so a smoothed correction — notably a damage-knockback shove
    /// (<see cref="Reconciler.ForceSmoothWindow"/>) — ramps the rendered velocity instead of snapping it.</summary>
    public NVec3 PredictionVelocityErrorOffset(float now) => _reconciler.GetPredictionErrorVelocity(now);

    /// <summary>Push the live prediction-error smoothing knobs into the reconciler: <paramref name="errorComp"/>
    /// (<c>cl_movement_errorcompensation</c>) — the smoothing strength, 0 = snap to truth (no view smoothing) — and
    /// <paramref name="forceWindow"/> (<c>cl_movement_errorcompensation_force_time</c>) — the longer knockback-shove
    /// glide window. Cheap (two field writes); call once per render frame so a live cvar edit (or the settings-menu
    /// checkbox) takes effect immediately, alongside <see cref="ConfigureStairSmoothing"/>.</summary>
    public void ResetPredictionSmoothing() => _reconciler.ResetError();

    public void ConfigureErrorSmoothing(float errorComp, float forceWindow)
    {
        _reconciler.ErrorCompensation = errorComp;
        _reconciler.ForceSmoothWindow = forceWindow;
    }

    // ---- renderer-facing events ----

    /// <summary>Raised for each received effect/temp-entity (the client renderer spawns the particle/sound).</summary>
    public event Action<EffectEvent>? EffectReceived;
    public event Action<FireballBlastEffect>? FireballBlastReceived;
    public event Action<AttachedDamageWire>? AttachedDamageReceived;

    /// <summary>
    /// The server shows a damage number. The second argument is the predicted number it replaces
    /// (<see cref="PredictedHitLedger.Number.Id"/>), 0 for none.
    /// </summary>
    public event Action<DamageNumberWire, int>? DamageNumberReceived;
    public WarpzoneStateWire.Receiver MapPortals { get; private set; } = new();
    private readonly WarpzoneCameraWire.Receiver _warpzoneCameras = new();
    public IReadOnlyDictionary<int, WarpzoneCamera.Pose?> WarpzoneCameraPoses => _warpzoneCameras.Poses;

    public OnslaughtDestruction? OnslaughtCamera { get; private set; }
    public event Action<OnslaughtDestruction?>? OnslaughtDestructionChanged;
    public event Action? OnslaughtRadarRequested;
    public string QuickMenuFile { get; private set; } = "";
    public IReadOnlySet<int> ScoreboardIgnores { get; private set; } = new HashSet<int>();

    /// <summary>Raised for each received positional sound (the client renderer plays it spatially). DP SV_StartSound.</summary>
    public event Action<SoundEvent>? SoundReceived;
    public event Action<string>? SoundPrecacheReceived;

    /// <summary>Raised for each received notification (the client HUD shows the kill-feed / centerprint / announce).</summary>
    public event Action<NotificationEvent>? NotificationReceived;

    /// <summary>[T76] Raised for each decoded replay-discontinuity marker (spec §7). The host clears transients and
    /// feeds the marker's rebuild packets back through <see cref="ApplyReplayRebuildPacket"/>.</summary>
    public event Action<VortexArena.Net.Replay.ReplayDiscontinuityMarker>? ReplayDiscontinuityReceived;

    /// <summary>[T76] Whether this client is watching a replay its own process hosts. Markers are dropped unread
    /// otherwise (<see cref="VortexArena.Net.Replay.ReplayDiscontinuityPolicy.ViewerAcceptsMarkers"/>): a live-play
    /// server must not be able to wipe this client's effects and HUD. Evaluated per marker because the replay can
    /// fail to open after the client exists.</summary>
    public Func<bool>? HostsReplay { get; set; }

    // ≥ 0 while a replay rebuild packet is being dispatched: the age stamped on the notifications it raises.
    private float _rebuildAge = -1f;

    /// <summary>A decoded effect event (the client-side counterpart of <see cref="EffectRequest"/>).</summary>
    public readonly struct EffectEvent
    {
        public readonly Effect? Effect;       // resolved from the registry id; null if unknown / by-name fallback
        public readonly string EffectName;    // effectinfo name carried on the by-name engine-fallback path (Effect null)
        public readonly NVec3 Origin;
        public readonly NVec3 Velocity;
        public readonly int Count;
        public readonly NVec3 ColorMin;
        public readonly NVec3 ColorMax;
        public readonly bool FirstPersonCasing;
        public readonly bool OwnShot;         // a beam or tracer from the gun of the player this client plays or follows
        public readonly ArcPath? ArcPath;
        public readonly MuzzleFlashSource Flash;
        /// <summary>The local player's own muzzle flash, to be drawn on the gun in their hands. The server sends it
        /// for a shot of theirs that this client did not show itself.</summary>
        public readonly bool OwnFlash;
        public EffectEvent(Effect? effect, NVec3 origin, NVec3 velocity, int count, NVec3 colorMin, NVec3 colorMax)
            : this(effect, effect?.Name ?? "", origin, velocity, count, colorMin, colorMax) { }

        public EffectEvent(Effect? effect, string effectName, NVec3 origin, NVec3 velocity, int count,
            NVec3 colorMin, NVec3 colorMax, bool firstPersonCasing = false, MuzzleFlashSource flash = default, ArcPath? arcPath = null,
            bool ownFlash = false, bool ownShot = false)
        {
            OwnShot = ownShot;
            Effect = effect;
            EffectName = effectName;
            Origin = origin;
            Velocity = velocity;
            Count = count;
            ColorMin = colorMin;
            ColorMax = colorMax;
            FirstPersonCasing = firstPersonCasing;
            ArcPath = arcPath;
            Flash = flash;
            OwnFlash = ownFlash;
        }
    }

    /// <summary>A decoded positional sound (the client-side counterpart of the engine's <c>SoundEvent</c>). Kept
    /// distinct from <c>VortexArena.Engine.Simulation.SoundEvent</c> so the client net layer doesn't depend on the
    /// engine record (mirrors <see cref="EffectEvent"/> vs <c>EffectRequest</c>). <see cref="SourceNetId"/> +
    /// <see cref="Loop"/>/<see cref="Stop"/> carry DP's entity+channel looping-sound model.</summary>
    public readonly struct SoundEvent
    {
        public readonly string Sample;        // bare sample path or a registered GameSound name
        public readonly NVec3 Origin;
        public readonly float Volume;
        public readonly float Attenuation;
        public readonly int Channel;          // SoundChannel, carried as a byte on the wire
        public readonly int SourceNetId;      // emitter entity net id — keys a looping sound by (entity, channel)
        public readonly bool Loop;            // a persistent looping sound (QC loopsound)
        public readonly bool Stop;            // stop the (entity, channel) sound (DP sound(e, ch, SND_Null))
        public readonly float Pitch;          // pitch scale (1.0 = normal, DP percentage encoding)
        public SoundEvent(string sample, NVec3 origin, float volume, float attenuation, int channel,
            int sourceNetId, bool loop, bool stop, float pitch = 1f)
        {
            Sample = sample; Origin = origin; Volume = volume; Attenuation = attenuation; Channel = channel;
            SourceNetId = sourceNetId; Loop = loop; Stop = stop; Pitch = pitch;
        }
    }

    /// <summary>A decoded notification event for the HUD.</summary>
    public readonly struct NotificationEvent
    {
        public readonly Notification? Notification;  // resolved from the registry id; null if unknown
        public readonly MsgType Type;
        public readonly string Text;                 // pre-formatted message / announcer sound name
        public readonly string[] StringArgs;
        public readonly float[] FloatArgs;
        /// <summary>[T76] ≥ 0: a replay REBUILD of a notification that originally fired this many seconds before the
        /// new playhead — show it that far into its lifetime and play nothing. −1: a live notification.</summary>
        public readonly float RebuildAge;
        public NotificationEvent(Notification? n, MsgType type, string text, string[] s, float[] f, float rebuildAge = -1f)
        { Notification = n; Type = type; Text = text; StringArgs = s; FloatArgs = f; RebuildAge = rebuildAge; }

        public bool IsRebuild => RebuildAge >= 0f;
    }

    public ClientNet(INetClientTransport transport, IMovementStep movement, Func<InputCommand> sampleInput,
        PlayerIdentity? identity = null, Func<INetClientTransport?>? reconnectFactory = null)
    {
        Identity = identity ?? PlayerIdentity.Generate();
        _transport = transport;
        _reconnectFactory = reconnectFactory;
        _sampleInput = sampleInput;
        _entityMovement = movement as EntityMovementStep;
        _reconciler = new Reconciler(_inputBuffer, movement)
        {
            // smoothing on by default so corrections/steps are visually gradual (cl_movement_errorcompensation).
            ErrorCompensation = 1f,
            TickRate = 72f,
        };

        _transport.PacketSpanReceived += OnPacket;
    }

    /// <summary>Convenience: connect to <paramref name="host"/>:<paramref name="port"/> and build the driver.</summary>
    public static ClientNet? Connect(string host, int port, IMovementStep movement, Func<InputCommand> sampleInput)
    {
        NetTransport.Client? t = NetTransport.Client.Connect(host, port);
        return t is null ? null : CreateWithTransport(t, host, port, movement, sampleInput,
            reconnectFactory: () => NetTransport.Client.Connect(host, port));
    }

    /// <summary>
    /// Connect using a transport factory (for example WebRTC or ENet-with-WebRTC-fallback) so
    /// <see cref="Reconnect"/> recreates the same transport strategy cleanly.
    /// </summary>
    public static ClientNet? ConnectWithTransportFactory(
        Func<INetClientTransport?> transportFactory,
        string host,
        int port,
        IMovementStep movement,
        Func<InputCommand> sampleInput)
    {
        if (transportFactory is null)
            throw new ArgumentNullException(nameof(transportFactory));
        INetClientTransport? t = transportFactory();
        return t is null ? null : CreateWithTransport(t, host, port, movement, sampleInput, transportFactory);
    }

    /// <summary>Connect via an in-process listen-server loopback transport (zero UDP syscalls).</summary>
    public static ClientNet ConnectLocal(INetClientTransport localTransport, string host, int port,
        IMovementStep movement, Func<InputCommand> sampleInput)
        => CreateWithTransport(localTransport, host, port, movement, sampleInput, reconnectFactory: null);

    private static ClientNet CreateWithTransport(INetClientTransport t, string host, int port,
        IMovementStep movement, Func<InputCommand> sampleInput, Func<INetClientTransport?>? reconnectFactory)
    {
        PlayerIdentity? identity = null;
        try
        {
            identity = PlayerIdentityFile.LoadOrCreate(UserPaths.Resolve(PlayerIdentityFile.FileName));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                                  or System.Security.Cryptography.CryptographicException)
        {
            GD.PushWarning($"[ClientNet] Could not load the profile identity. This connection uses a temporary identity: {ex.Message}");
        }
        return new ClientNet(t, movement, sampleInput, identity, reconnectFactory) { _host = host, _port = port };
    }

    /// <summary>Minimum seconds between input-frame transmits (0 = every tick). DP <c>cl_netfps</c>-style pacing.</summary>
    public float InputSendInterval { get; set; }

    /// <summary>DP <c>cl_netimmediatebuttons</c>: when set, a command whose button bits CHANGED (or that carries an
    /// impulse) is transmitted immediately, bypassing the <see cref="InputSendInterval"/> rate gate — so fire/jump/
    /// weapon-switch reach the server with minimal latency at high fps while steady movement stays rate-limited.</summary>
    public bool ImmediateButtons { get; set; } = true;
    private int _lastSentButtons; // last transmitted button bits (for the ImmediateButtons change-detect)

    /// <summary>How many commands each input datagram repeats, so that lost datagrams lose no input.</summary>
    private InputTail _inputTail;

    /// <summary>(Fix B) Set by the host each frame when the last render frame was a HITCH (dt &gt; threshold) — i.e. the
    /// shared listen-server thread stalled (GC / heavy map streaming). Arms the post-hitch stall hold in
    /// <see cref="HandleSnapshot"/>: a moderate (non-teleport) correction right after a stall is the server being
    /// transiently behind, not a real desync, so we keep predicting forward (bounded) instead of snapping back.</summary>
    public bool RecentHitch { get; set; }
    // Diagnostics surfaced by net_input_trace (NetGame [nettrace]): DbgPush = input commands generated; DbgSend =
    // datagrams transmitted; DbgRedundancy = commands per datagram. DbgEnet = the server peer's ENet throttle/loss/RTT.
    public int DbgPush, DbgSend, DbgRedundancy;
    public (double Throttle, double ThrottleLimit, double Loss, double Rtt) DbgEnet => _transport.GetStats().ToTuple();
    private bool _hitchHoldActive;
    private int _hitchSkips;
    private const int MaxHitchSkips = 8; // bound: a real desync still corrects after this many held snapshots

    /// <summary>Optional client-side demo recorder tap (T62b). When attached on a pure remote client,
    /// <see cref="ClientNet"/> streams every decoded snapshot, scoreboard roster update, and event/sound/chat
    /// packet into it so <c>record</c>/<c>stop</c> and <c>cl_autodemo 1</c> work on any dedicated server.</summary>
    public VortexArena.Net.Demo.ClientDemoTap? DemoTap { get; set; }

    /// <summary>True when the link was established and has since dropped — the host can prompt/auto <see cref="Reconnect"/>.</summary>
    public bool ConnectionLost => _wasConnected && !_transport.IsActive;
    public ulong MapTransitionReceivedAt { get; private set; }

    /// <summary>
    /// Re-establish the link to the original server after a drop: rebuild the ENet transport and reset the
    /// handshake + delta baseline + remote-entity state so the fresh session starts clean. Returns false if the
    /// socket couldn't be created.
    ///
    /// <para><b>No callers yet</b>, by decision rather than by oversight: <see cref="ConnectionLost"/> exists to
    /// let the host prompt or auto-reconnect, and this is the other half of that, kept ready. Wiring it up is a
    /// feature (what to prompt, whether to retry unattended, how many times) rather than a fix, so it is left
    /// for whoever builds that.</para>
    ///
    /// <para>It used to be a trap as well as unused. NetGame's connect watchdog armed its deadline once and
    /// never cleared it, so the first call would have arrived with a deadline long past and been failed before
    /// its first packet — a bug nobody could hit, waiting for the day somebody wired this up and then had to
    /// find it. NetGame.CheckConnectionFailure now disarms on accept, so a re-armed handshake is measured on
    /// its own clock and this is safe to call.</para>
    /// </summary>
    public bool Reconnect()
    {
        INetClientTransport? t = _reconnectFactory is not null
            ? _reconnectFactory()
            : NetTransport.Client.Connect(_host, _port);
        if (t is null)
            return false;

        _transport.PacketSpanReceived -= OnPacket;
        _transport.Dispose();
        _transport = t;
        _transport.PacketSpanReceived += OnPacket;

        _handshakeSent = false;
        _wasConnected = false;
        Accepted = false;
        LocalNetId = 0;
        PendingWelcomeDetails = null;
        ServerMapVisualSuggestions = default;
        _mapVisualSubscription = false;
        QuickMenuFile = "";
        ScoreboardIgnores = new HashSet<int>();
        HasMatchState = false;
        ServerTimeScale = 1f;
        MapStats = default;
        MapWeaponBits = 0;
        RejectReason = null; // fresh session: clear any prior reject so a reconnect isn't born "failed"
        RedirectAddress = null;
        MapTransitionReceivedAt = 0;
        _fixAngle.Reset();
        _remotes.Clear();
        HasEntitySnapshot = false;
        SnapshotRevision++;
        _brushModels.Clear();
        _brushTracks.Clear();
        LocalMoveCarry = OwnerMoveCarry.None;
        _entityMovement?.SetMoveCarry(OwnerMoveCarry.None, default, hasGroundSnapOrigin: false);
        BrushesChanged?.Invoke(_brushModels);
        PlayerCollision?.Sync(_brushModels, LocalNetId, playing: false);
        LocalState = null; // drop the captured local entcs slice across reconnect/map change
        // session-scoped replication state: a fresh session re-sends all cvars and starts override-free.
        MovementParameters.PredictionOverride = null;
        ResetMovementMutators();
        _replicatedLastSent.Clear();
        _replicateSendAll = false;
        _radarPings.Clear();
        _nextRadarPings.Clear();
        _waypointSequence = null;
        _waypoints.Clear();
        _warpzoneCameras.Clear();
        MapPortals = new();
        ServerWarpzonePredictionKey = "";
        ServerMapPackage = null;
        _radarLinks.Clear();
        _radarLinkSequence = null;
        // Reset the echoed snapshot clock so the first post-reconnect input frame doesn't carry a stale large
        // server-time the server would read as a near-zero/negative RTT (it self-heals via the rtt<0 clamp, but
        // this avoids the brief under-report). 0 = "no snapshot yet", which the server treats as "measure nothing".
        LatestServerTime = 0f;
        _hasSnapshot = false;
        _lastMoveVarsTime = -1f;
        _lastResolvedMoveVarsTime = -1f;
        _lastScoreInfoTime = -1f;
        _lastScoreboardTime = -1f;
        _lastModeStatusTime = -1f;
        LatestModeHud = null;
        OnslaughtCamera = null;
        OnslaughtDestructionChanged?.Invoke(null);
        return true;
    }

    // =====================================================================================
    //  Per-frame drive
    // =====================================================================================


    private ulong _nextPausedPing;

    /// <summary>
    /// Pump the transport: completes the ENet connection, sends the build-parity handshake once connected,
    /// and dispatches any received snapshots / event bundles. Call once per host frame before reading state.
    /// </summary>
    public void Poll(bool localPaused = false)
    {
        _transport.Poll();

        // With the local simulation frozen, inputs and snapshots both stop.
        // Keep the loopback link alive on wall time without advancing the match.
        if (localPaused && _transport.IsConnected && Godot.Time.GetTicksMsec() >= _nextPausedPing) // capture-audit: paused keepalive ping cadence: network only
        {
            _nextPausedPing = Godot.Time.GetTicksMsec() + 250; // capture-audit: paused keepalive ping cadence
            _transport.PingServer();
        }

        if (_transport.IsConnected)
            _wasConnected = true; // arm loss detection (ConnectionLost / Reconnect)

        // Once the ENet link is up but we haven't sent our handshake, send it (the server replies accept/reject).
        if (_transport.IsConnected && !_handshakeSent)
        {
            SendHandshake();
            _handshakeSent = true;
        }

        // The link dropped (the server quit, changed map - a native server restarts its transport for that -
        // or kicked us): the server's mod stops with it. The session object is kept until this ClientNet is
        // disposed or re-accepted, so an "allow once" outlives a Reconnect() to the same server.
        if (_modSession && !_modLinkLostHandled && ConnectionLost)
        {
            _modLinkLostHandled = true;
            if (OwnedModLayer() is { } mods) mods.OnLevelChanged();
        }
    }

    // =====================================================================================
    //  Client mods: the server's offer (planning/specs/modding.md, section 9.6)
    // =====================================================================================

    // True once this connection handed the mod layer a session. Nothing here does anything until the server
    // accepts the handshake, and nothing is ever SENT unless the server offers a mod first.
    private bool _modSession;
    private bool _modLinkLostHandled;
    private Action<byte[]>? _modSend;
    private readonly BitWriter _modWriter = new(256);

    /// <summary>The mod layer, but only while the session it holds is the one this connection opened - so a
    /// connection that is being torn down can never end, or feed frames to, its successor's session.</summary>
    private VortexArena.Game.Modding.ModLayer? OwnedModLayer() =>
        _modSession && _modSend is not null && VortexArena.Game.Modding.ModLayer.Instance is { } mods && mods.OwnsServerSession(_modSend)
            ? mods
            : null;

    private void BeginModSession()
    {
        if (VortexArena.Game.Modding.ModLayer.Instance is not { } mods) return;   // no mod layer (never, in the shell)
        if (OwnedModLayer() is { } current)
        {
            // Accepted again on the same ClientNet (Reconnect): to the mod this is a level change - the running
            // instance stops and the server's next offer starts a fresh one, with this connection's answers kept.
            current.OnLevelChanged();
        }
        else
        {
            _modSend = SendModFrame;
            mods.BeginServerSession($"{_host}:{_port}", NetProtocol.BuildParity(), _modSend);
            _modSession = true;
        }
        _modLinkLostHandled = false;
    }

    private void SendModFrame(byte[] frame)
    {
        if (!Accepted) return;
        _modWriter.Reset();
        _modWriter.WriteByte((byte)NetControl.ModFrame);
        _modWriter.WriteBytes(frame);
        _transport.SendToServer(_modWriter.WrittenSpan, reliable: true);
    }

    private void HandleModFrame(byte[] data)
    {
        // Before the accept there is no session, and a frame then is dropped unread. After it, every byte past
        // the id goes to the offer flow, which is where a hostile server's input is actually judged.
        if (data.Length < 2 || OwnedModLayer() is not { } mods) return;
        mods.HandleServerFrame(data.AsSpan(1));
    }

    private bool _handshakeSent;

    /// <summary>This client's cryptographic identity (its public-key fingerprint is the stable player id). Defaults
    /// to a temporary key when the native profile is unavailable.</summary>
    public PlayerIdentity Identity { get; }

    private void SendHandshake()
    {
        _writer.Reset();
        _writer.WriteByte((byte)NetControl.HandshakeRequest);
        _writer.WriteULong(NetProtocol.BuildParity());
        _writer.WriteString(LocalPlayerName);
        byte[] pub = Identity.PublicKey;
        _writer.WriteUShort(pub.Length);
        _writer.WriteBytes(pub);
        HandshakeWire.WriteIntent(_writer, Intent); // [T80] tail: play or spectate
        HandshakeWire.WriteClientFeatures(_writer,
            HandshakeWire.ClientFeatures.RelayTimeline | HandshakeWire.ClientFeatures.MapPackageInfo);
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    /// <summary>Sign the server's session challenge and return the proof (SessionAuth). Admits us once verified.</summary>
    private void HandleChallenge(ref BitReader r)
    {
        ReadOnlySpan<byte> challenge = r.ReadBytes(r.ReadUShort());
        if (r.BadRead) return;
        HandshakeWire.ChallengeFlags flags = HandshakeWire.ReadChallengeFlags(ref r); // [T80] tail
        byte[] sig = Identity.Sign(challenge);
        _writer.Reset();
        _writer.WriteByte((byte)NetControl.HandshakeAuth);
        _writer.WriteUShort(sig.Length);
        _writer.WriteBytes(sig);
        HandshakeWire.WritePasswordProof(_writer, PasswordProofFor(flags, challenge)); // [T80] tail
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    /// <summary>The name advertised to the server at handshake. Host may set this before connecting.</summary>
    public string LocalPlayerName { get; set; } = "player";

    /// <summary>
    /// When true (cl_movement_perframe, driven by the host), the input frame is flagged so the server drains ALL
    /// pending commands that tick and runs movement per command with each command's DeltaTime (DP-style variable
    /// dt); false = the legacy one-command-per-tick consumption. Carried on the wire so client + server agree
    /// without a shared cvar store. The host is responsible for stamping the matching per-frame DeltaTime.
    /// </summary>
    public bool PerFrameInput { get; set; }

    /// <summary>
    /// Sample the local input this tick, push it to the input ring buffer, predict forward (replay from the
    /// last acked authoritative state), and send the redundant input tail to the server. Returns the seq
    /// stamped on this tick's command. No-op until the handshake is accepted.
    ///
    /// <para>The sampled <see cref="InputCommand"/> may carry a one-shot <see cref="InputCommand.Impulse"/> (QC
    /// usercmd.impulse — a weapon switch/reload, stamped by the host's sampler). It rides the command transparently
    /// through <see cref="InputCommand.Serialize"/>; because the impulse is part of THIS command's Seq, the
    /// redundant tail re-sends the same numbered command, and the server's Seq-dedup processes it exactly once
    /// (then zeroes it on its cached command so a starved tick can't re-fire it). No separate channel is needed —
    /// this matches QC, where the impulse is part of the move command.</para>
    /// </summary>
    public uint SendInput(float now)
    {
        if (!Accepted)
            return 0;

        // Push changed replicated cl_* cvars on the QC ReplicateVars cadence (piggybacks the input clock).
        PumpReplicatedCvars(now);

        // [zero-hitch 2026-08-03] cn.sample/cn.predict: the ng.input hitch class showed 14-18ms with its
        // children near zero -- the cost is INSIDE SendInput, split between the input sampler and the
        // prediction replay (a deep unacked buffer replays many movement steps in one frame). Scoped so
        // the census names the half; the transmit tail below is byte-writing and stays unscoped.
        InputCommand cmd;
        using (VortexArena.Common.Diagnostics.Prof.Sample("cn.sample"))
            cmd = _sampleInput();
        cmd.ViewAngles = ViewFrame.ToCommand(cmd.ViewAngles);
        cmd.ViewTime = cmd.FireHeld ? PlayerRenderTime : 0f;
        uint seq = _inputBuffer.Push(cmd);
        DbgPush++; // net_input_trace diagnostic
        _inputTail.Add();

        // Re-predict from the last authoritative state with the freshly-extended input history so the local
        // view reflects this tick immediately (client-side prediction). We reconcile against the last server
        // state we have; if none yet, the reconciler simply replays from the current predicted state.
        using (VortexArena.Common.Diagnostics.Prof.Sample("cn.predict"))
            Predict(now);

        // The weapons run for the command right after it moved the player, as they do on the server. This is where
        // the player's own shot happens; the server's version of it arrives a round trip later.
        if (Predictor is { } weapons)
            using (VortexArena.Common.Diagnostics.Prof.Sample("cn.weapons"))
            {
                cmd.Seq = seq;
                weapons.Step(cmd, _reconciler.Predicted, _entityMovement?.Body);
                if (weapons.Pushes.TakeFresh(out NVec3 push))
                    _reconciler.Push(push); // a rocket jump starts here, not when the server says so
            }

        // Send the redundant tail (unreliable): a single dropped datagram won't strand an input. Lead with the
        // newest snapshot we decoded so the server can delta the next snapshot against a baseline we hold. The
        // transmit is rate-gated to cl_netfps (InputSendInterval); the redundancy widens to still cover every tick.
        //
        // cl_netimmediatebuttons (DP cl_input.c): an IMPORTANT command — a weapon switch/reload (impulse) or any
        // button-state CHANGE (fire/jump/crouch press or release) — is sent RIGHT NOW, bypassing the rate gate, so
        // fire/aim/jump reach the server with minimal latency at high fps; steady movement-only input stays gated to
        // cl_netfps. Button changes are infrequent (you don't toggle fire 144×/s), so this doesn't flood the link —
        // it just removes the up-to-one-interval (~13.9 ms) wait a fire would otherwise sit through.
        bool important = cmd.Impulse != 0 || (ImmediateButtons && cmd.Buttons != _lastSentButtons);
        // Never let more commands pile up than the datagrams can carry and repeat: transmit early instead.
        bool tailFull = _inputTail.Full;
        if (important || tailFull || InputSendInterval <= 0f || now < _lastInputSend || now - _lastInputSend >= InputSendInterval)
        {
            // NO COMMAND IS EVER STRANDED. The tail must span every command pushed since the last datagram, not
            // a fixed "one tick's worth" — because each command carries its OWN DeltaTime and the server
            // integrates per command, so a command that never reaches the wire is simulated time the server
            // never advances. The old size, `(int)(InputSendInterval * ServerTickRate) + 3`, worked out to 4
            // commands at the default cl_netfps 72: fine up to ~288 fps, and quietly lossy above it. Measured
            // uncapped on a 3080: 626 commands generated, 482 delivered — 23% of the player's simulated time
            // deleted, which is felt as the whole world moving in slow motion (and gets worse the faster the
            // machine renders). DarkPlaces never has this problem because its move frametime is
            // `cl.cmd.time - cl.movecmd[1].time` (cl_input.c:1840) and the queue only shifts once a move is
            // actually sent, so a suppressed frame's time rolls into the next delivered move. We keep per-frame
            // commands (Path A predicts every frame), so the equivalent guarantee is to carry them all.
            // A lost datagram must not strand any either, so the tail repeats the two datagrams before this one.
            int redundancy = _inputTail.Take();
            _writer.Reset();
            _writer.WriteByte((byte)NetControl.InputFrame);
            _writer.WriteUShort(_snapHistory.LastDecodedSeq);
            // Echo the server-time of the latest snapshot we hold so the server can MEASURE our round-trip latency
            // (receive-time − this echoed time = RTT), the faithful port of DP's cmd.receivetime − cmd.time
            // (sv_user.c) that feeds ANTILAG_LATENCY. 0 before the first snapshot (the server then measures nothing).
            _writer.WriteFloat(LatestServerTime);
            // Per-frame (variable-dt) mode flag: tells the server to drain ALL pending commands this tick and run
            // movement per command with each command's DeltaTime, instead of one-per-tick. Rides the wire so the
            // two ends agree without a shared cvar store (and works for remote, not just the in-process listen path).
            _writer.WriteByte(PerFrameInput ? (byte)1 : (byte)0);
            _inputBuffer.WriteRedundant(_writer, redundancy);
            _transport.SendToServer(_writer.WrittenSpan, reliable: false);
            DbgSend++; DbgRedundancy = redundancy; // net_input_trace diagnostic
            // Flush this input onto the wire NOW (send-only) instead of letting it sit until the next Poll(): on
            // the in-process listen loop the server's next Tick then consumes it THIS frame rather than a render-
            // frame later, cutting the input→fire latency that makes firing (and Blaster trick-jump timing) feel
            // behind the keypress. Harmless on a remote client (the datagram just leaves a hair sooner).
            _transport.Flush();
            _lastInputSend = now;
            _lastSentButtons = cmd.Buttons; // for the cl_netimmediatebuttons change-detect above
        }
        return seq;
    }

    // The last authoritative state + acked seq we reconcile from (updated on each snapshot).
    private PredictedState _serverState;
    private uint _serverAckedSeq;
    private PlayerState _vars = DefaultVars();
    private PredictedState _previousPredictionAtAck;

    /// <summary>Replay unacked inputs on top of the last server state to refresh <see cref="PredictedOrigin"/>
    /// (replay-only — the prediction error is measured/armed in <see cref="HandleSnapshot"/> when a new ack
    /// lands, not on every input tick, so smoothing decays cleanly between snapshots).</summary>
    private void Predict(float now)
        => _reconciler.Predict(_serverState, _serverAckedSeq, _vars, now);

    // =====================================================================================
    //  Receive
    // =====================================================================================

    private void OnPacket(int from, int channel, ReadOnlySpan<byte> data)
    {
        var r = new BitReader(data);
        var control = (NetControl)r.ReadByte();
        switch (control)
        {
            case NetControl.HandshakeChallenge: HandleChallenge(ref r); break;
            case NetControl.HandshakeAccept: HandleAccept(ref r); break;
            case NetControl.HandshakeReject: HandleReject(ref r); break;
            case NetControl.HandshakeRedirect: HandleRedirect(ref r); break;
            case NetControl.Snapshot: HandleSnapshot(ref r); break;
            // [zero-hitch 2026-08-03] cn.events/cn.sounds: the ng.poll hitch class showed 10-15ms with
            // cn.snapshot at 0.2ms and the rest UNATTRIBUTED inside the poll — the event/sound bundle
            // handlers (a slaughter is a burst of effect + sound messages, each spawning into the particle
            // sim / audio) run inside the transport dispatch. Scoped so the next capture names the half.
            case NetControl.EventBundle:
                if (Accepted) DemoTap?.RecordPacket(data, reliable: false);
                using (VortexArena.Common.Diagnostics.Prof.Sample("cn.events")) HandleEventBundle(ref r);
                break;
            case NetControl.SoundBundle:
                if (Accepted) DemoTap?.RecordPacket(data, reliable: false);
                using (VortexArena.Common.Diagnostics.Prof.Sample("cn.sounds")) HandleSoundBundle(ref r);
                break;
            case NetControl.SoundPrecache:
                if (Accepted)
                {
                    string sample = r.ReadString();
                    if (!r.BadRead && r.Remaining == 0 && VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(sample))
                        SoundPrecacheReceived?.Invoke(sample);
                }
                break;
            case NetControl.ReliableBundle:
                if (Accepted) DemoTap?.RecordPacket(data, reliable: true);
                HandleReliableBundle(ref r);
                break;
            case NetControl.ReplayDiscontinuity:
                if (Accepted
                    && VortexArena.Net.Replay.ReplayDiscontinuityPolicy.ViewerAcceptsMarkers(HostsReplay?.Invoke() == true,
                        serverAnnouncedReplay: ServerAnnouncedReplay) // [T80] a relay's (or remote replay's) accept flag
                    && VortexArena.Net.Replay.ReplayDiscontinuityWire.Decode(data) is { } marker)
                    ReplayDiscontinuityReceived?.Invoke(marker);
                break;
            case NetControl.ServerPrint:
                if (Accepted) DemoTap?.RecordPacket(data, reliable: true);
                HandleServerPrint(ref r);
                break;
            case NetControl.RelayTimeline: HandleRelayTimeline(data); break; // [T80] ClientNet.Access.cs
            case NetControl.ReplayChat: HandleReplayChat(ref r, ageSeconds: 0f, rebuild: false); break;
            case NetControl.MapTransition:
                if (Accepted && r.Remaining == 0 && MapTransitionReceivedAt == 0)
                    MapTransitionReceivedAt = Math.Max(1UL, Time.GetTicksMsec()); // capture-audit: live-server map-change notice time (reconnect); a replay host sends none
                break;
            case NetControl.MinigameState: HandleMinigameState(ref r); break;
            case NetControl.MatchState: HandleMatchState(ref r); break;
            case NetControl.Waypoints: HandleWaypoints(ref r); break;
            case NetControl.ItemsTime: HandleItemsTime(ref r); break;
            case NetControl.RadarLinks: HandleRadarLinks(ref r); break;
            case NetControl.ClientInit: HandleClientInit(ref r); break;
            case NetControl.MapVote:
                if (Accepted && MapVoteWire.Read(ref r) is { } ballot) MapVote = ballot;
                break;
            case NetControl.VoteStatus:
                if (Accepted && VoteStatusWire.Read(ref r) is { } vote) Vote = vote;
                break;
            case NetControl.VoteMenu:
                if (Accepted) HandleVoteMenu(ref r);
                break;
            case NetControl.VoteMenuState:
                if (Accepted && VoteMenuStateWire.Read(ref r) is { } menuState) VoteMenuState = menuState;
                break;
            case NetControl.Weather:
                if (Accepted && WeatherWire.Read(ref r) is { } weather)
                    Weather = weather;
                break;
            case NetControl.WeaponBalance:
                if (Accepted)
                    HandleWeaponBalance(ref r);
                break;
            case NetControl.MovementMutators:
                if (Accepted)
                    HandleMovementMutators(ref r);
                break;
            case NetControl.DamageNumbers:
                if (Accepted)
                    HandleDamageNumbers(ref r);
                break;
            case NetControl.MapPackageInfo:
                if (Accepted && MapPackageWire.ReadBody(ref r) is { } mapPkg)
                {
                    ServerMapPackage = mapPkg;
                    MapPackageReceived?.Invoke(mapPkg);
                }
                break;
            case NetControl.EditorOp: HandleEditorOp(ref r); break;
            case NetControl.EditorSnapshot: HandleEditorSnapshot(ref r); break;
            case NetControl.EditorUndoState: HandleEditorUndoState(ref r); break;
            case NetControl.ModFrame: HandleModFrame(data.ToArray()); break;
            case NetControl.JoinNotice:
                if (Accepted && JoinNotice.Read(ref r) is { } notice)
                    JoinNoticeReceived?.Invoke(notice);
                break;
            case NetControl.WarpzoneState:
                if (Accepted && !MapPortals.Receive(ref r))
                    GD.PrintErr("[ClientNet] rejected invalid warpzone state");
                break;
            case NetControl.WarpzoneCameraPoses:
                if (Accepted)
                    _warpzoneCameras.Receive(ref r);
                break;
            case NetControl.OnslaughtDestruction:
                if (Accepted && OnslaughtDestructionWire.TryRead(ref r, out var destruction, out bool showCamera))
                {
                    OnslaughtCamera = showCamera ? destruction : null;
                    OnslaughtDestructionChanged?.Invoke(destruction);
                }
                break;
            case NetControl.ModeHud:
                if (Accepted && VortexArena.Net.ModeHud.Read(ref r) is { } modeHud)
                    LatestModeHud = modeHud.Kind == VortexArena.Net.ModeHudKind.None ? null : modeHud;
                break;
            case NetControl.OnslaughtRadar:
                if (Accepted && ServerGametype == "ons" && r.Remaining == 0)
                    OnslaughtRadarRequested?.Invoke();
                break;
            case NetControl.ScoreboardIgnores:
                if (Accepted)
                {
                    int count = r.ReadByte();
                    if (!r.BadRead && r.Remaining == count * sizeof(ushort))
                    {
                        var ignored = new HashSet<int>();
                        for (int i = 0; i < count; i++) ignored.Add(r.ReadUShort());
                        ScoreboardIgnores = ignored;
                    }
                }
                break;
            case NetControl.QuickMenuFile:
                if (Accepted)
                {
                    string file = r.ReadString();
                    if (!r.BadRead && r.Remaining == 0 && VortexArena.Legacy.Csqc.LegacyQcHost.IsSafePath(file))
                        QuickMenuFile = file;
                }
                break;
            case NetControl.FireballBlast:
                if (Accepted && FireballBlastWire.Read(ref r) is { } blast)
                    FireballBlastReceived?.Invoke(blast);
                break;
            case NetControl.DamageIndicator:
                if (Accepted && r.Remaining == 4 * sizeof(float))
                {
                    var src = new NVec3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
                    float dmg = r.ReadFloat();
                    if (!r.BadRead && float.IsFinite(src.X) && float.IsFinite(src.Y) && float.IsFinite(src.Z)
                        && float.IsFinite(dmg) && dmg > 0f)
                        DamageIndicatorReceived?.Invoke(src, dmg);
                }
                break;
            case NetControl.KilledBy:
                if (Accepted && KilledByWire.Read(ref r) is { } kill)
                    KilledByReceived?.Invoke(kill);
                break;
            case NetControl.FixAngle:
                _fixAngle.Receive(ref r, Accepted);
                break;
            default: break;
        }
    }

    public event Action<JoinNotice>? JoinNoticeReceived;

    /// <summary>Raised when the server reports non-self damage to the local player (or followed spectatee),
    /// carrying the attacker/inflictor world origin and total health+armor damage dealt.</summary>
    public event Action<NVec3, float>? DamageIndicatorReceived;

    /// <summary>Raised when another player killed the local player.</summary>
    public event Action<KilledBy>? KilledByReceived;

    private readonly EntityMovementStep? _entityMovement;
    public ViewLocationState? ActiveViewLocation { get; private set; }

    private readonly FixAngleInbox _fixAngle = new();

    /// <summary>Consume the most recent authoritative view snap before sampling new input.</summary>
    public NVec3? ConsumeFixAngle() => _fixAngle.Consume();

    /// <summary>Raised with a decoded minigame-session envelope (the S2C <see cref="NetControl.MinigameState"/>
    /// push) — the host drives the minigame board overlay + menu from it. A null
    /// <see cref="VortexArena.Game.Net.MinigameNetState.Envelope.Session"/> means the local player left / has no
    /// active minigame. The C# stand-in for CSQC <c>activate_minigame</c>/<c>deactivate_minigame</c>.</summary>
    public event Action<VortexArena.Game.Net.MinigameNetState.Envelope>? MinigameStateReceived;

    private void HandleMinigameState(ref BitReader r)
    {
        VortexArena.Game.Net.MinigameNetState.Envelope env = VortexArena.Game.Net.MinigameNetState.DecodeEnvelope(ref r);
        if (r.BadRead)
            return;
        MinigameStateReceived?.Invoke(env);
    }

    // ---- match clock (S2C NetControl.MatchState; QC STAT(GAMESTARTTIME)/TIMELIMIT/WARMUP) ----

    /// <summary>True once the first <see cref="NetControl.MatchState"/> has arrived (the TIMER panel stays hidden
    /// until then). The fields below are on the SAME clock as <see cref="LatestServerTime"/> (the server sim time).</summary>
    public bool HasMatchState { get; private set; }

    /// <summary>QC GAMESTARTTIME — absolute server time the match started (warmup-end). Elapsed = LatestServerTime − this.</summary>
    public float MatchStartTime { get; private set; }

    /// <summary>QC TIMELIMIT × 60 — the match time limit in seconds (0 = no limit).</summary>
    public float MatchTimeLimit { get; private set; }

    /// <summary>QC warmup_stage — true during the pre-match warmup phase.</summary>
    public bool MatchWarmup { get; private set; }
    private bool _movesBeforeStart;

    /// <summary>The server holds the players in place at <paramref name="serverTime"/> until the match starts, so the
    /// client must not predict movement.</summary>
    private bool HeldBeforeStart(float serverTime) =>
        HasMatchState && !MatchWarmup && !_movesBeforeStart && serverTime < MatchStartTime;

    /// <inheritdoc cref="HeldBeforeStart"/>
    public bool IsHeldBeforeStart => HeldBeforeStart(LatestServerTime);

    /// <summary>QC warmup_limit — warmup duration in seconds (≤ 0 = until ready / no limit).</summary>
    public float MatchWarmupLimit { get; private set; }

    /// <summary>End-of-match intermission/scoreboard-freeze flag.</summary>
    public bool MatchIntermission { get; private set; }

    /// <summary>QC GET_NEXTMAP / the <c>_nextmap</c> the server broadcasts (Send_NextMap_To_Player) — the upcoming
    /// map name shown on the scoreboard's "Next map:" line. Empty until the server has a queued/rotation pick.</summary>
    public string NextMap { get; private set; } = "";

    /// <summary>QC STAT(OVERTIMES) (common/stats.qh): 0 = none, N = the Nth overtime, OVERTIME_SUDDENDEATH (1&lt;&lt;24)
    /// = sudden death. Drives the TIMER panel's persistent "Overtime #N" / "Sudden Death" subtext.</summary>
    public int MatchOvertimes { get; private set; }

    /// <summary>[W14a] QC <c>randomseed.cnt</c> (server/world.qc): the server's networked deterministic-RNG seed
    /// (0..65535), re-rolled every 5s and delivered on the match-state channel. The client reseeds
    /// <see cref="RandomRng"/> from it so a future predicting effect can reproduce the server's random stream. There
    /// is no client effect consuming it yet (the seam is shipped additive); 0 until the first match-state arrives.</summary>
    public int RandomSeed { get; private set; }

    /// <summary>[W14a] The client's per-instance deterministic RNG (QC psrandom), reseeded from the networked
    /// <see cref="RandomSeed"/>. Per-instance (NOT the static <see cref="VortexArena.Common.Math.Prandom"/> default)
    /// so on a listen server the client's draws never corrupt the server world's stream. RESERVED — no consumer yet.</summary>
    public VortexArena.Common.Math.PrandomContext RandomRng { get; } = new();

    public (int MonstersTotal, int MonstersKilled, int SecretsTotal, int SecretsFound) MapStats { get; private set; }

    public ulong MapWeaponBits { get; private set; }

    /// <summary>Authoritative server <c>slowmo</c> / <c>host_timescale</c> factor replicated via
    /// <see cref="NetControl.MatchState"/> so remote clients stay in lockstep on interpolation, prediction,
    /// and visual animation speed. Defaults to 1 (real time).</summary>
    public float ServerTimeScale { get; private set; } = 1f;

    private void HandleMatchState(ref BitReader r)
    {
        // [T78] One layout for server, client and demo: MatchStateWire. A truncated packet (an old server's, or a
        // malformed one) leaves the clock as it was; the map stats and weapon bits are an optional suffix.
        if (!MatchStateWire.TryRead(ref r, out MatchStateWire m))
            return;
        MapStats = m.HasMapStats ? (m.MonstersTotal, m.MonstersKilled, m.SecretsTotal, m.SecretsFound) : default;
        MapWeaponBits = m.HasMapWeapons ? m.MapWeaponBits : 0;
        if (m.HasTimeScale)
            ServerTimeScale = m.TimeScale;
        MatchStartTime = m.GameStart;
        MatchTimeLimit = m.TimeLimitSeconds;
        MatchWarmup = m.Warmup;
        _movesBeforeStart = m.MovesBeforeStart;
        MatchWarmupLimit = m.WarmupLimit;
        MatchIntermission = m.Intermission;
        NextMap = m.NextMap ?? "";
        MatchOvertimes = m.Overtimes;
        int randomSeed = m.RandomSeed;
        // [W14a] reseed the per-instance deterministic RNG only when the seed actually changes (every 5s server-side),
        // so a steady ~1×/s match-state heartbeat doesn't keep resetting the stream mid-window.
        if (randomSeed != RandomSeed)
        {
            RandomSeed = randomSeed;
            RandomRng.Seed((uint)randomSeed);
        }
        HasMatchState = true;
    }

    // ---- client init constants (S2C NetControl.ClientInit; QC ENT_CLIENT_INIT / ClientInit_misc) ----

    /// <summary>[W14a-QW4] True once the first <see cref="NetControl.ClientInit"/> constant bundle has arrived.</summary>
    public bool HasClientInit { get; private set; }

    /// <summary>QC <c>hook_shotorigin</c> — the grappling-hook muzzle offset (the port models a single offset, not the
    /// Base per-cl_gunalign array; see ServerNet.SendClientInit). Used to position the hook reel/beam visual.</summary>
    public NVec3 HookShotOrigin { get; private set; }

    /// <summary>QC <c>autocvar_g_trueaim_minrange</c> — the min range below which true-aim crosshair correction is
    /// skipped (the client crosshair true-aim trace reads it).</summary>
    public float TrueAimMinRange { get; private set; }

    /// <summary>QC <c>g_balance_damagepush_speedfactor</c> — the knockback velocity scale (decoded for the client-side
    /// damage-push prediction; RESERVED until a client consumer reads it).</summary>
    public float DamagePushSpeedFactor { get; private set; }

    /// <summary>QC <c>g_balance_armor_blockpercent</c> (Base <c>armorblockpercent</c>) — the fraction of damage armor
    /// absorbs; the client damage/HUD math reads it.</summary>
    public float ArmorBlockPercent { get; private set; }

    /// <summary>QC networked <c>serverflags</c> — the SERVERFLAG_* bitmap (fullbright / forbid-pickuptimer / teamplay).
    /// The native night-vision overlay reads this bitmap.</summary>
    public int ServerFlags { get; private set; }

    /// <summary>Effective server map fog, with explicit "none" distinguished from an absent value.</summary>
    public string ServerFog { get; private set; } = "";

    /// <summary>The server's weather. Null until it sent one; the map's own keys count until then.</summary>
    public WeatherOrder? Weather { get; private set; }

    /// <summary>QC <c>g_nexball_meter_period</c> — the nexball powershot meter cycle period.</summary>
    public float NexballMeterPeriod { get; private set; }

    public MapClientVisualSettings ServerMapVisualSuggestions { get; private set; }
    private bool _mapVisualSubscription;

    public void UpdateMapVisualSubscription(bool accept)
    {
        if (!Accepted || accept == _mapVisualSubscription)
            return;

        _mapVisualSubscription = accept;
        if (!accept)
            ServerMapVisualSuggestions = default;
        _writer.Reset();
        _writer.WriteByte((byte)NetControl.MapVisualSubscription);
        _writer.WriteByte(accept ? 1 : 0);
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    private void HandleClientInit(ref BitReader r)
    {
        if (!Accepted)
            return;
        // Same field order as ServerNet.SendClientInit.
        NVec3 hookOrigin = r.ReadVector(NetPrecision.Float);
        float trueAimMin = r.ReadFloat();
        float damagePush = r.ReadFloat();
        float armorBlock = r.ReadFloat();
        int serverFlags = r.ReadLong();
        string fog = r.ReadString();
        float nexballMeter = r.ReadFloat();
        if (r.BadRead)
            return;
        HookShotOrigin = hookOrigin;
        TrueAimMinRange = trueAimMin;
        DamagePushSpeedFactor = damagePush;
        ArmorBlockPercent = armorBlock;
        ServerFlags = serverFlags;
        ServerFog = fog ?? "";
        NexballMeterPeriod = nexballMeter;
        ServerMapVisualSuggestions = _mapVisualSubscription ? MapVisualSuggestionsWire.Read(ref r) : default;
        HasClientInit = true;
    }

    /// <summary>
    /// True when this process also runs the server. Its weapon settings and weapon list are then already the
    /// server's own, so the copy sent to clients is not laid over them.
    /// </summary>
    public bool SharesServerSettings { get; set; }

    /// <summary>The server's weapon settings have arrived, so shots can be predicted with them.</summary>
    public bool HasWeaponBalance { get; private set; }

    private readonly WeaponBalanceOverlay _weaponBalance = new();

    private void HandleWeaponBalance(ref BitReader r)
    {
        if (WeaponBalanceBlock.Unpack(r.ReadBytes(r.Remaining)) is not { } values)
        {
            GD.PrintErr("[ClientNet] rejected invalid weapon settings from the server");
            return;
        }
        if (!SharesServerSettings)
            _weaponBalance.Apply(Api.Cvars, values);
        HasWeaponBalance = true;
    }

    private bool _serverMovementMutators;

    private void HandleMovementMutators(ref BitReader r)
    {
        System.Span<float> values = stackalloc float[MovementMutatorBlock.Count];
        if (!MovementMutatorBlock.TryRead(ref r, values))
        {
            GD.PrintErr("[ClientNet] rejected invalid movement settings from the server");
            return;
        }
        if (SharesServerSettings)
            return; // the server's own mutators are already the ones running here
        MovementMutatorBlock.Apply(values);
        _serverMovementMutators = true;
        _reconciler.InvalidatePrediction();
    }

    /// <summary>Forget what the server said about wall jumps, dodging and multijump.</summary>
    private void ResetMovementMutators()
    {
        if (!_serverMovementMutators)
            return;
        _serverMovementMutators = false;
        MovementMutatorBlock.Reset();
    }

    // ---- end-of-match map / gametype vote ballot (S2C NetControl.MapVote) ----

    /// <summary>The end-of-match ballot (QC the ReadMapVote net feed), or null when none has been sent.</summary>
    public MapVoteBallot? MapVote { get; private set; }

    /// <summary>The vote that is running; <see cref="VoteStatus.None"/> when there is none.</summary>
    public VoteStatus Vote { get; private set; } = VoteStatus.None;

    /// <summary>What this server lets players vote for, or null when it offers no menu.</summary>
    public VoteMenu? VoteMenu { get; private set; }

    /// <summary>What of <see cref="VoteMenu"/> this player can call now.</summary>
    public VoteMenuState? VoteMenuState { get; private set; }

    private void HandleVoteMenu(ref BitReader r)
    {
        if (!VoteMenuWire.TryRead(ref r, out VoteMenu? menu)) return;
        VoteMenu = menu;
        VoteMenuState = null;
    }

    /// <summary>Call the vote of a tile. The server answers with a vote, or with a line saying why not.</summary>
    public void SendVoteMenuCall(VoteMenuCall call)
    {
        if (!Accepted) return;
        _writer.Reset();
        _writer.WriteByte((byte)NetControl.VoteMenuCall);
        VoteMenuCallWire.Write(_writer, call);
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    // ---- waypoint sprites (S2C NetControl.Waypoints; QC the networked ENT_CLIENT_WAYPOINT entities) ----

    private readonly WaypointInterpolator _waypoints = new();

    /// <summary>The live waypoint sprites for this client (gametype objectives + player pings), already
    /// team/rule-filtered by the server. Drives the 3D in-world sprite layer + the radar icons. Replaced
    /// wholesale each <see cref="NetControl.Waypoints"/> message; empty in waypoint-less modes (plain DM).
    /// Positions are those at <see cref="PlayerRenderTime"/>, so a marker stays on the player or flag it marks.</summary>
    public IReadOnlyList<VortexArena.Common.Gameplay.Waypoints.WaypointNet> Waypoints => _waypoints.Sample(PlayerRenderTime);

    private sealed class RadarPingHistory
    {
        private readonly float[] _times = new float[32];
        private int _next;
        private int _count;
        private uint _lastSequence;

        public ReadOnlySpan<float> Times => _times.AsSpan(0, _count);

        public void Record(uint sequence, float time)
        {
            if (_count > 0 && sequence == _lastSequence)
                return;
            _lastSequence = sequence;
            _times[_next] = time;
            _next = (_next + 1) % _times.Length;
            _count = Math.Min(_count + 1, _times.Length);
        }
    }

    private uint? _waypointSequence;
    private Dictionary<int, RadarPingHistory> _radarPings = new();
    private Dictionary<int, RadarPingHistory> _nextRadarPings = new();

    public ReadOnlySpan<float> RadarPingTimes(int waypointId)
        => _radarPings.TryGetValue(waypointId, out var history) ? history.Times : default;

    // ---- onslaught radar links (S2C NetControl.RadarLinks; QC the networked ENT_CLIENT_RADARLINK entities) ----

    /// <summary>One Onslaught radar-link segment for the radar (QC draw_teamradar_link): the two endpoint world
    /// XY positions plus each end's team color code (0 = neutral/white). Z is irrelevant to the top-down radar.</summary>
    public readonly record struct RadarLink(NVec3 A, int TeamA, NVec3 B, int TeamB);

    private readonly List<RadarLink> _radarLinks = new();
    private uint? _radarLinkSequence;

    /// <summary>The live Onslaught control-point/generator connection lines (QC g_radarlinks). Drives the radar's
    /// draw_teamradar_link pass. Replaced wholesale each <see cref="NetControl.RadarLinks"/> message; empty in any
    /// non-Onslaught mode. Read by <see cref="Game.Hud.RadarPanel"/>.</summary>
    public IReadOnlyList<RadarLink> RadarLinks => _radarLinks;

    private void HandleRadarLinks(ref BitReader r)
    {
        // Reliable clears and best-effort updates can arrive in either order.
        uint sequence = unchecked((uint)r.ReadLong());
        if (_radarLinkSequence is uint previous && unchecked((int)(sequence - previous)) <= 0)
            return;
        int count = r.ReadByte();
        // Decode into a temp so a truncated packet never leaves a half-updated list on screen.
        var tmp = new List<RadarLink>(count);
        for (int i = 0; i < count; i++)
        {
            float ax = r.ReadFloat(), ay = r.ReadFloat();
            int ta = r.ReadByte();
            float bx = r.ReadFloat(), by = r.ReadFloat();
            int tb = r.ReadByte();
            tmp.Add(new RadarLink(new NVec3(ax, ay, 0f), ta, new NVec3(bx, by, 0f), tb));
        }
        if (r.BadRead)
            return;
        _radarLinks.Clear();
        _radarLinks.AddRange(tmp);
        _radarLinkSequence = sequence;
    }

    private void HandleWaypoints(ref BitReader r)
    {
        // Reliable clears and unordered updates share a sequence. Simulation time can stop during a pause.
        uint snapshotSequence = unchecked((uint)r.ReadLong());
        if (_waypointSequence is uint previous && unchecked((int)(snapshotSequence - previous)) <= 0)
            return;
        float packetTime = r.ReadFloat();
        if (!float.IsFinite(packetTime))
            return;
        int count = r.ReadByte();
        // Decode into a temp so a truncated packet never leaves a half-updated list on screen.
        var tmp = new List<VortexArena.Common.Gameplay.Waypoints.WaypointNet>(count);
        Span<uint?> pingSequences = stackalloc uint?[count];
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadLong();
            float x = r.ReadFloat(), y = r.ReadFloat(), z = r.ReadFloat();
            int team = r.ReadByte();
            string sprite = r.ReadString();
            int radarByte = r.ReadByte();
            int radarIcon = radarByte & 0x7F;
            pingSequences[i] = (radarByte & 0x80) != 0 ? unchecked((uint)r.ReadLong()) : null;
            float cr = r.ReadByte() / 255f, cg = r.ReadByte() / 255f, cb = r.ReadByte() / 255f;
            float health = r.ReadFloat();
            float fade = r.ReadFloat();
            int extra = r.ReadByte();
            float maxDist = r.ReadFloat();
            var display = (VortexArena.Common.Gameplay.Waypoints.WaypointDisplay)r.ReadByte();
            tmp.Add(new VortexArena.Common.Gameplay.Waypoints.WaypointNet(
                id, new NVec3(x, y, z), team, sprite, radarIcon, new NVec3(cr, cg, cb),
                health, fade, maxDist, display, extra == 255 ? -1 : extra));
        }
        if (r.BadRead)
            return;
        // Apply pulse events only after decoding the whole packet. A removed waypoint loses its history.
        for (int i = 0; i < tmp.Count; i++)
        {
            int id = tmp[i].Id;
            _radarPings.TryGetValue(id, out var history);
            if (pingSequences[i] is uint sequence)
            {
                history ??= new RadarPingHistory();
                history.Record(sequence, packetTime);
            }

            if (history is not null)
                _nextRadarPings[id] = history;
        }
        (_radarPings, _nextRadarPings) = (_nextRadarPings, _radarPings);
        _nextRadarPings.Clear();
        _waypointSequence = snapshotSequence;
        _waypoints.Note(tmp, packetTime, LatestServerTime);
    }

    // ---- items-time (S2C NetControl.ItemsTime; QC the CSQC itemstime net-temp message) ----

    private readonly Dictionary<string, float> _itemTimes = new(StringComparer.Ordinal);

    /// <summary>The item respawn-time table for this client (QC <c>ItemsTime_time[]</c>), already send-gated by
    /// the server — keyed by the HUD panel's item names with the negative "available now" encoding. Fed to
    /// <see cref="Game.Hud.ItemsTimePanel.SetItemTimes"/> on the remote-client path. Replaced wholesale per
    /// message.</summary>
    public IReadOnlyDictionary<string, float> ItemTimes => _itemTimes;

    /// <summary>True once an <see cref="NetControl.ItemsTime"/> message has arrived (the panel feed waits for it
    /// on the remote path, like <see cref="HasMatchState"/>).</summary>
    public bool HasItemsTime { get; private set; }

    /// <summary>The live <c>STAT(ITEMSTIME)</c> tier (= server <c>sv_itemstime</c>, 0/1/2), networked alongside the
    /// table — drives the panel enable gate (mode 2 "also alive players when ==2") and the spectator waypoint
    /// gate on a remote client.</summary>
    public int ItemsTimeTier { get; private set; }

    private void HandleItemsTime(ref BitReader r)
    {
        int tier = r.ReadByte();
        int count = r.ReadByte();
        var tmp = new List<KeyValuePair<string, float>>(count);
        for (int i = 0; i < count; i++)
        {
            string name = r.ReadString();
            float time = r.ReadFloat();
            tmp.Add(new KeyValuePair<string, float>(name, time));
        }
        if (r.BadRead)
            return;
        ItemsTimeTier = tier;
        _itemTimes.Clear();
        foreach (KeyValuePair<string, float> kv in tmp)
            if (!string.IsNullOrEmpty(kv.Key) && float.IsFinite(kv.Value) && kv.Value != -1f)
                _itemTimes[kv.Key] = kv.Value; // -1 = item type not present / reset → omit so the panel hides it
        HasItemsTime = true;
    }

    /// <summary>Raised with a line of server console output (a reply to <see cref="SendStringCommand"/> or a
    /// server notice) — the host appends it to the in-game console. DP <c>svc_print</c>.</summary>
    public event Action<string>? PrintReceived;

    /// <summary>
    /// Send a console command line to run on the server on our behalf (DP <c>clc_stringcmd</c>) — how the
    /// in-game console reaches a REMOTE server's gameplay commands (kill/say/team/…). Reliable; the reply (if
    /// any) arrives as a <see cref="NetControl.ServerPrint"/> raised on <see cref="PrintReceived"/>. No-op until
    /// the handshake is accepted (the server only honours commands from an authed peer).
    /// </summary>
    public void SendStringCommand(string line)
    {
        if (!Accepted || string.IsNullOrWhiteSpace(line))
            return;
        _writer.Reset();
        _writer.WriteByte((byte)NetControl.ClientCommand);
        _writer.WriteString(line);
        _transport.SendToServer(_writer.WrittenSpan, reliable: true);
    }

    private void HandleServerPrint(ref BitReader r)
    {
        string text = r.ReadString();
        if (r.BadRead)
            return;
        PrintReceived?.Invoke(text);
    }

    /// <summary>[T78] A recorded chat line from a replay host: forward playback (<c>rebuild</c> false, age 0) or a
    /// seek's rebuild window (backdated by its age). Kept apart from <see cref="PrintReceived"/> so the chat panel can
    /// clear and rebuild recorded lines on a seek without touching the replay session's own prints.</summary>
    public event Action<string, float, bool>? ReplayChatReceived;

    private void HandleReplayChat(ref BitReader r, float ageSeconds, bool rebuild)
    {
        string text = r.ReadString();
        if (r.BadRead || string.IsNullOrEmpty(text))
            return;
        ReplayChatReceived?.Invoke(text, ageSeconds, rebuild);
    }

    /// <summary>
    /// Raised with one applied map-editor op, as a <see cref="VortexArena.Formats.Vmap.VmapOpWire"/> line
    /// (design doc §11.7). The host decodes and applies it to its editing session — the server has already
    /// validated it, so a line arriving here is an edit that HAPPENED, not one being proposed.
    /// </summary>
    public event Action<string>? EditorOpReceived;

    /// <summary>
    /// Raised with a complete compressed <see cref="VortexArena.Formats.Vmap.VmapSnapshotWire"/> document
    /// snapshot sent by an editor host when joining a co-editing session.
    /// </summary>
    public event Action<byte[]>? EditorSnapshotReceived;

    private readonly VortexArena.Formats.Vmap.VmapSnapshotWire.Reassembler _editorSnapshot = new();
    private byte[]? _pendingEditorSnapshot;

    /// <summary>True while a multi-chunk <see cref="NetControl.EditorSnapshot"/> transfer is in flight.</summary>
    public bool IsReceivingEditorSnapshot => _editorSnapshot.IsReceiving;

    /// <summary>Take any snapshot that arrived before <see cref="EditorSnapshotReceived"/> was wired.</summary>
    public byte[]? TakePendingEditorSnapshot()
    {
        byte[]? snap = _pendingEditorSnapshot;
        _pendingEditorSnapshot = null;
        return snap;
    }

    private void HandleEditorSnapshot(ref BitReader r)
    {
        byte flags = (byte)r.ReadByte();
        int totalBytes = (flags & VortexArena.Formats.Vmap.VmapSnapshotWire.FlagFirst) != 0 ? r.ReadLong() : 0;
        int chunkLen = r.ReadUShort();
        ReadOnlySpan<byte> chunk = r.ReadBytes(chunkLen);
        if (r.BadRead)
        {
            _editorSnapshot.Reset();
            return;
        }

        if (!_editorSnapshot.Feed(flags, totalBytes, chunk, out byte[]? completed, out string? error))
        {
            VortexArena.Common.Diagnostics.Log.Warn($"editor: dropped malformed host snapshot chunk ({error})");
            return;
        }

        if (completed is null)
            return;

        if (EditorSnapshotReceived is { } handler)
            handler(completed);
        else
            _pendingEditorSnapshot = completed;
    }

    /// <summary>Raised when the server updates this co-editor guest's personal undo/redo stack state.</summary>
    public event Action<bool, bool, string?, string?>? EditorUndoStateReceived;

    public bool GuestCanUndo { get; private set; }
    public bool GuestCanRedo { get; private set; }
    public string? GuestUndoLabel { get; private set; }
    public string? GuestRedoLabel { get; private set; }

    private void HandleEditorUndoState(ref BitReader r)
    {
        byte flags = (byte)r.ReadByte();
        string undoLabel = r.ReadString();
        string redoLabel = r.ReadString();
        if (r.BadRead)
            return;

        GuestCanUndo = (flags & 1) != 0;
        GuestCanRedo = (flags & 2) != 0;
        GuestUndoLabel = string.IsNullOrEmpty(undoLabel) ? null : undoLabel;
        GuestRedoLabel = string.IsNullOrEmpty(redoLabel) ? null : redoLabel;
        EditorUndoStateReceived?.Invoke(GuestCanUndo, GuestCanRedo, GuestUndoLabel, GuestRedoLabel);
    }

    /// <summary>
    /// Longest op line we will reassemble. An op that large is not something a mapper produced, and without a
    /// ceiling a hostile server could grow this buffer for as long as it liked by never clearing the
    /// more-to-come flag.
    /// </summary>
    private const int MaxEditorOpChars = 8 * 1024 * 1024;

    private readonly System.Text.StringBuilder _editorOp = new();

    private void HandleEditorOp(ref BitReader r)
    {
        // Arrives in pieces (see ServerNet.BroadcastEditorOp) because the string length field is 16-bit and an
        // op line is not bounded. Reliable + ordered, so concatenating in arrival order rebuilds the line.
        bool more = r.ReadByte() != 0;
        string chunk = r.ReadString();
        if (r.BadRead)
        {
            _editorOp.Clear();
            return;
        }

        if (_editorOp.Length + chunk.Length > MaxEditorOpChars)
        {
            _editorOp.Clear();
            VortexArena.Common.Diagnostics.Log.Warn("editor: dropped an oversized replicated op");
            return;
        }

        _editorOp.Append(chunk);
        if (more)
            return;

        string line = _editorOp.ToString();
        _editorOp.Clear();
        EditorOpReceived?.Invoke(line);
    }

    private void HandleAccept(ref BitReader r)
    {
        if (Accepted)
            return; // A duplicate accept must not re-arm Welcome or restart the mod session.
        LocalNetId = r.ReadUShort();
        ServerTickRate = r.ReadFloat();
        if (ServerTickRate <= 0f) ServerTickRate = 72f;
        ServerName = r.ReadString();
        // The current map + gametype (appended to the accept): a pure client loads this BSP for the world render
        // and its prediction collision. Read in the same order ServerNet.HandleAuth writes them.
        ServerMapName = r.ReadString();
        ServerGametype = r.ReadString();
        string welcome = WelcomeBriefing.Read(ref r);
        if (r.BadRead)
            return;
        PendingWelcomeDetails = welcome;
        // Optional tail. Older servers omit it and older clients ignore it.
        ServerWarpzonePredictionKey = r.Remaining > 0 ? r.ReadString() : "";
        if (r.BadRead)
            ServerWarpzonePredictionKey = "";
        ReadAcceptReplayTail(ref r); // [T80] the replay flag (ClientNet.Access.cs)
        _reconciler.TickRate = ServerTickRate;
        Accepted = true;
        // ReplicateVars_Start (lib/replicate.qh:50-57): push ALL replicated cvars once at session init, then the
        // periodic watcher (PumpReplicatedCvars) only sends changes.
        _replicateSendAll = true;
        _nextReplicateTime = 0f;
        GD.Print($"[ClientNet] handshake accepted by '{ServerName}': netId {LocalNetId}, tickrate {ServerTickRate} Hz.");
        BeginModSession();
    }

    // =====================================================================================
    //  Replicated client cvars — the CSQC ReplicateVars watcher (lib/replicate.qh)
    // =====================================================================================

    /// <summary>
    /// The client cvars automatically replicated to the server via <c>cmd sentcvar</c> — the full QC REPLICATE
    /// set (common/replicate.qh) plus two port-specific entries. The server-side gate (Commands.SentCvarAllowlist)
    /// decides which it actually honours; a cvar unset locally reads "" and is skipped (see PushReplicatedSet), so
    /// listing one the server doesn't yet consume is harmless. The set mirrors Base in field-for-field order:
    /// <list type="bullet">
    ///   <item><c>cl_autoswitch</c> — auto-switch to a better weapon on pickup;</item>
    ///   <item><c>cl_autoscreenshot</c> — server-forced end-of-match screenshot opt-in (sv-intermission);</item>
    ///   <item><c>cl_clippedspectating</c> — keep the spectator camera inside walls;</item>
    ///   <item><c>cl_autoswitch_cts</c> — CTS weapon auto-switch;</item>
    ///   <item><c>cl_handicap</c> + <c>cl_handicap_damage_given</c>/<c>_taken</c> — self-imposed damage handicap;</item>
    ///   <item><c>cl_noantilag</c> — lag-compensation opt-out;</item>
    ///   <item><c>g_xonoticversion</c> — the client's build version (server compat check).</item>
    /// </list>
    /// Two port additions follow Base's list: <c>cl_weaponpriority</c> (weapon selection order, replicated + live
    /// in the port) and <c>cl_physics</c> (the T54 per-player physics-preset select cvar — not a Base REPLICATE
    /// entry). The per-choice <c>notification_CHOICE_*</c> cvars are pushed separately (see ReplicatedChoiceCvars).
    /// </summary>
    private static readonly string[] ReplicatedCvars =
    {
        "cl_autoswitch",
        "cl_weapon_switch_reload",
        "cl_weaponimpulsemode",
        "cl_weapon_switch_fallback_to_impulse",
        "cl_autoscreenshot",
        "cl_casings",
        "r_drawviewmodel",
        "cl_clippedspectating",
        "cl_autoswitch_cts",
        "cl_handicap",
        "cl_handicap_damage_given",
        "cl_handicap_damage_taken",
        "cl_noantilag",
        "cl_predict_kills",     // whether the server may send the health of enemies in view (sv_predict_kills)
        "cl_allow_uidtracking",
        "cl_allow_uid2name",
        "cl_spawn_near_teammate",
        "g_xonoticversion",
        "cl_gunalign",          // common/weapons/all.qc:804 REPLICATE(cvar_cl_gunalign) — the shot-origin side
        // --- port-specific (not in Base REPLICATE) ---
        "cl_weaponpriority",
        "cl_physics",
    };

    /// <summary>QC <c>notification_CHOICE_*</c> replicated cvars (notifications/all.qh:889 ReplicateVars): one per
    /// distinct MSG_CHOICE family (MULTITEAM_CHOICE team variants collapse to a single shared cvar via
    /// <see cref="Notification.CvarName"/>). Built LAZILY from the notification registry (Notifications.RegisterAll
    /// runs at GameInit, before the first replicate pump) so the watcher pushes the exact 18 choice cvars the
    /// server's gate accepts and the Game Settings menu writes.</summary>
    private string[]? _replicatedChoiceCvars;
    private int _replicatedChoiceNotifCount;
    private string[] ReplicatedChoiceCvars
    {
        get
        {
            if (_replicatedChoiceCvars is null || _replicatedChoiceNotifCount != Notifications.Count)
            {
                var s = new HashSet<string>(StringComparer.Ordinal);
                foreach (var n in Notifications.All)
                    if (n.Type == MsgType.Choice)
                        s.Add(n.CvarName);
                var arr = new string[s.Count];
                s.CopyTo(arr);
                _replicatedChoiceCvars = arr;
                _replicatedChoiceNotifCount = Notifications.Count;
            }
            return _replicatedChoiceCvars;
        }
    }

    /// <summary>
    /// Where the watcher reads the replicated <c>cl_*</c> values — the host wires this to the SHARED menu/console
    /// cvar store (where cl_* live; on a listen host <c>Api.Cvars</c> is the server world's PRIVATE store, which
    /// doesn't carry them). Falls back to <c>Api.Cvars</c> when unset (headless/loopback rigs).
    /// </summary>
    public Func<string, string>? ReplicatedCvarSource { get; set; }

    private readonly Dictionary<string, string> _replicatedLastSent = new(StringComparer.Ordinal);
    private bool _replicateSendAll;
    private float _nextReplicateTime;
    private readonly Random _replicateJitter = new();

    private string ReadReplicatedCvar(string name)
        => ReplicatedCvarSource is not null
            ? (ReplicatedCvarSource(name) ?? "")
            : (Api.Services is not null ? Api.Cvars.GetString(name) : "");

    /// <summary>
    /// The CSQC ReplicateVars poll (replicate.qh:43-57): on session start send every replicated cvar once
    /// (REPLICATEVARS_SEND_ALL), then every 0.8 + random()*0.4 s compare against the last-sent value and push
    /// only the changed ones (value != last → "cl_cmd sendcvar" → "cmd sentcvar <name> <value>"; here we send
    /// the sentcvar line directly). An UNSET cvar reads "" and is skipped — the server then keeps its own
    /// defaults (QC always has cfg-seeded values; pushing "" would zero them server-side).
    /// </summary>
    private void PumpReplicatedCvars(float now)
    {
        if (!Accepted)
            return;
        if (!_replicateSendAll && now < _nextReplicateTime && _nextReplicateTime - now < 5f)
            return;
        bool sendAll = _replicateSendAll;
        _replicateSendAll = false;
        _nextReplicateTime = now + 0.8f + (float)_replicateJitter.NextDouble() * 0.4f; // replicate.qh:48

        PushReplicatedSet(ReplicatedCvars, sendAll);
        // QC ReplicateVars also pushes the per-choice notification_CHOICE_* cvars (the client's verbose/terse
        // kill-message preference) so the server can pick option A/B per recipient.
        PushReplicatedSet(ReplicatedChoiceCvars, sendAll);
    }

    /// <summary>Push the changed (or, on send-all, every set) cvar in <paramref name="names"/> via sentcvar.</summary>
    private void PushReplicatedSet(string[] names, bool sendAll)
    {
        foreach (string name in names)
        {
            string value = ReadReplicatedCvar(name);
            if (value.Length == 0)
                continue; // unset locally → don't clobber the server's default
            if (!sendAll && _replicatedLastSent.TryGetValue(name, out string? last) && last == value)
                continue;
            _replicatedLastSent[name] = value;
            SendStringCommand($"sentcvar {name} \"{value}\"");
        }
    }

    /// <summary>The server's display name, learned at handshake (for the client UI / server browser).</summary>
    public string ServerName { get; private set; } = "";
    internal string? PendingWelcomeDetails { get; set; }

    /// <summary>The map the server is currently running, learned at handshake. A pure <c>--connect</c> client
    /// loads this BSP to render the world + build its prediction collision (NetGame.LoadClientMapFromServer);
    /// "" leaves the client on its flat prediction floor.</summary>
    public string ServerMapName { get; private set; } = "";
    public string ServerWarpzonePredictionKey { get; private set; } = "";

    /// <summary>The server's gametype short name, learned at handshake — the client drops the SAME gametype-
    /// conditional map submodels the server did, so its rendered world + prediction collision match authority.</summary>
    public string ServerGametype { get; private set; } = "";

    /// <summary>Optional active-map <c>.pk3</c> download metadata sent by the server via
    /// <see cref="NetControl.MapPackageInfo"/>, or null if the server did not advertise one.</summary>
    public MapPackageInfo? ServerMapPackage { get; private set; }

    /// <summary>Raised on the client poll thread whenever the server delivers <see cref="NetControl.MapPackageInfo"/>.</summary>
    public event Action<MapPackageInfo>? MapPackageReceived;

    /// <summary>The reason string from a server <c>HandshakeReject</c>, or null if we were never rejected. The host
    /// reads this to surface a graceful "couldn't join" notice instead of leaving the loading screen hung — a reject
    /// keeps <see cref="Accepted"/> false forever, which is otherwise indistinguishable from "still connecting".</summary>
    public string? RejectReason { get; private set; }

    private void HandleReject(ref BitReader r)
    {
        string reason = r.ReadString();
        GD.PrintErr($"[ClientNet] handshake REJECTED: {reason}");
        Accepted = false;
        RejectReason = string.IsNullOrWhiteSpace(reason) ? "The server refused the connection." : reason;
    }

    private void HandleSnapshot(ref BitReader r)
    {
        // [r16 #5] cn.snapshot: the snapshot decode+apply is the heavy slice of ng.poll (4-5ms spikes at
        // 150+ entities were landing in ng.process "(other)"); scoped so the census names it.
        using var _snapScope = VortexArena.Common.Diagnostics.Prof.Sample("cn.snapshot");
        float serverTime = r.ReadFloat();
        uint ackedSeq = r.ReadULong();

        int ownerNetId = r.ReadUShort();
        if (!Accepted || ownerNetId == 0 || ownerNetId != LocalNetId || r.BadRead)
            return;

        // Reliable snapshots (scoreboard/layout changes or over-MTU baselines) ride ENet's reliable channel while
        // ordinary snapshots ride the unreliable channel. Under packet loss a retransmitted reliable snapshot can
        // arrive hundreds of milliseconds AFTER newer unreliable snapshots: never let an older snapshot rewind
        // prediction, owner state, LatestServerTime, or remote interpolation — while still reading its stream so
        // one-shot reliable metadata blocks (MoveVars, ScoreInfo, Scoreboard, ModeStatus, Accuracy) still land.
        // An in-place server restart resets serverTime toward 0 while ackedSeq keeps advancing, so a strictly newer
        // ackedSeq is always accepted as fresh.
        bool stale = ClientSnapshotHistory.IsStaleSnapshot(
            _hasSnapshot, serverTime, LatestServerTime, ackedSeq, _serverAckedSeq);

        // owner authoritative state (full precision) — the reconcile seed.
        NVec3 origin = r.ReadVector(NetPrecision.Float);
        NVec3 velocity = r.ReadVector(NetPrecision.Float);
        bool onGround = r.ReadBool();
        var warpFrame = WarpFrameWire.Read(ref r);
        short health = (short)r.ReadShort();
        short armor = (short)r.ReadShort();
        short activeWeaponId = (short)r.ReadShort(); // owner block — same order as ServerNet.WriteOwnerState (viewmodel selector)
        float respawnTimeStat = r.ReadFloat(); // QC STAT(RESPAWN_TIME): dead respawn countdown / "press fire" prompt
        int newSpectatee = r.ReadShort(); // QC spectatee_status: 0 playing, own id observing, other id spectating
        ViewLocationState? viewLocation = ViewLocationWire.Read(ref r);
        short ownerPressedKeys = (short)r.ReadShort();
        NVec3 punchAngle = r.ReadVector(NetPrecision.Float); // QC view punch (recoil kick) — added to the view angles
        NVec3 punchVector = r.ReadVector(NetPrecision.Float); // QC view punch ORIGIN kick — added to the rendered origin
        float localSpeedMultiplier = r.ReadFloat(); // QC STAT(MOVEVARS_HIGHSPEED) — mirrored onto the prediction carrier

        // [T57 accuracy] — the owner's own per-weapon accuracy bytes (QC ENT_CLIENT_ACCURACY, owner-only).
        int accGen = r.ReadLong();
        if (r.ReadBool())
        {
            int n = r.ReadByte();
            ReadOnlySpan<byte> accBytes = r.ReadBytes(n);
            if (!r.BadRead && (!stale || accGen > LocalAccuracyGeneration))
            {
                LocalAccuracyBytes = accBytes.ToArray();
                LocalAccuracyGeneration = accGen;
            }
        }
        else if (!r.BadRead && !stale)
        {
            LocalAccuracyGeneration = accGen; // no change this frame; keep the generation current
        }

        var localWeaponRings = VortexArena.Net.OwnerWeaponRings.Read(ref r);
        var localInventory = VortexArena.Net.OwnerInventory.Read(ref r);
        var localMoveCarry = VortexArena.Net.OwnerMoveCarry.Read(ref r);
        _incomingWeapons.Read(ref r);
        _incomingWeapons.SetInventory(localInventory);

        if (!r.BadRead && !stale)
        {
            // DP cl_movement 0 rides these directly (see UseClientMovement above).
            _ownerOrigin = origin;
            _ownerVelocity = velocity;
            _ownerTime = serverTime;
            Health = health;
            Armor = armor;
            // A server mod may add weapons this client has never heard of; to it, such a one is no weapon.
            _serverActiveWeaponId = activeWeaponId < Registry<Weapon>.Count ? activeWeaponId : -1;
            RespawnTimeStat = respawnTimeStat;
            OwnerPressedKeys = ownerPressedKeys;
            PunchAngle = punchAngle;
            PunchVector = punchVector;
            LocalSpeedMultiplier = localSpeedMultiplier;
            LocalWeaponRings = localWeaponRings;
            _serverInventory = localInventory;
            if (localMoveCarry != LocalMoveCarry)
            {
                LocalMoveCarry = localMoveCarry;
                _reconciler.InvalidatePrediction();
            }
        }

        // movevars: when the server's physics changed, stamp the replicated values into our cvar store.
        if (r.ReadBool())
        {
            float[] mv = MoveVarsBlock.Deserialize(ref r);
            if (!r.BadRead && Api.Services is not null && (!stale || serverTime >= _lastMoveVarsTime))
            {
                _lastMoveVarsTime = serverTime;
                MoveVarsBlock.Apply(Api.Cvars, mv);
                _vars = VarsFromCvars();
                _reconciler.InvalidatePrediction(); // movevars changed: the incremental replay base is stale
            }
        }

        // [v7] per-peer preset-RESOLVED physics (T54).
        if (r.ReadBool())
        {
            float[] resolved = MoveVarsBlock.Deserialize(ref r);
            if (!r.BadRead && (!stale || serverTime >= _lastResolvedMoveVarsTime))
            {
                _lastResolvedMoveVarsTime = serverTime;
                if (resolved.Length == 0)
                {
                    MovementParameters.PredictionOverride = null;
                    if (Api.Services is not null)
                        _vars = VarsFromCvars(); // back to the replicated global movevars
                    _reconciler.InvalidatePrediction(); // movevars changed: the incremental replay base is stale
                }
                else
                {
                    MovementParameters mp = MovementParameters.FromValues(resolved);
                    MovementParameters.PredictionOverride = mp;
                    _vars = ToPlayerVars(mp); // keep the carried stat subset honest for its consumers
                    _reconciler.InvalidatePrediction(); // movevars changed: the incremental replay base is stale
                }
            }
        }

        // ScoreInfo (QC ENT_CLIENT_SCORES_INFO).
        if (r.ReadBool())
        {
            VortexArena.Net.ScoreInfoBlock.Decoded? si = VortexArena.Net.ScoreInfoBlock.Deserialize(ref r);
            if (si is not null && Api.Services is not null && (!stale || serverTime >= _lastScoreInfoTime))
            {
                _lastScoreInfoTime = serverTime;
                VortexArena.Net.ScoreInfoBlock.Apply(si);
                LatestScoreInfo = si;
            }
        }

        // scoreboard: when a score changed, parse the networked per-player columns + team totals.
        if (r.ReadBool())
        {
            VortexArena.Net.ScoreboardWire? sb = VortexArena.Net.ScoreboardBlock.Deserialize(ref r);
            if (sb is not null && (!stale || serverTime >= _lastScoreboardTime))
            {
                _lastScoreboardTime = serverTime;
                LatestScoreboard = sb;
                DemoTap?.UpdateRoster(sb);
            }
        }

        // Gametype status (T53).
        if (r.ReadBool())
        {
            VortexArena.Net.GametypeStatusBlock.Decoded? ms = VortexArena.Net.GametypeStatusBlock.Deserialize(ref r,
                out bool modeStatusCleared);
            // [T78 recorder gaps] A cleared block (a replay seeked to before the first recorded one) takes it down.
            if ((ms is not null || modeStatusCleared) && !r.BadRead && (!stale || serverTime >= _lastModeStatusTime))
            {
                _lastModeStatusTime = serverTime;
                LatestModeStatus = ms;
            }
        }

        if (r.BadRead || stale)
            return;

        if (newSpectatee != SpectateeStatus)
            SpectateeStatusChangedTime = serverTime;
        if (viewLocation != ActiveViewLocation || newSpectatee != SpectateeStatus)
        {
            ActiveViewLocation = viewLocation;
            SpectateeStatus = newSpectatee;
            _entityMovement?.SetViewLocation(newSpectatee == 0 ? viewLocation : null);
            _reconciler.InvalidatePrediction();
        }

        _hasSnapshot = true;
        LatestServerTime = serverTime;

        // Reconstruct brush poses before replaying input. A missing baseline must not
        // erase the last good scene. Never feed inline models to the alias-model renderer.
        Dictionary<int, NetEntityState>? entities = _snapHistory.DecodeSnapshot(ref r);
        var ledge = entities is null ? default : LedgeMotionWire.Read(ref r);
        if (entities is not null)
        {
            DemoTap?.RecordSnapshot(serverTime, entities);
            bool hadBrushes = _brushModels.Count > 0;
            _brushModels.Clear();
            foreach (var (id, state) in entities)
            {
                if (state.Kind != NetEntityKind.BrushCollider)
                    continue;
                _brushModels.Add(id, state);
                if (!_brushTracks.TryGetValue(id, out BrushTrack? track))
                {
                    track = new BrushTrack();
                    _brushTracks[id] = track;
                }
                track.State = state;
                bool brushTeleported = (state.Flags & NetEntityFlags.Teleported) != 0;
                var bsnap = new Snapshot
                {
                    Time = serverTime,
                    Origin = state.Origin,
                    Angles = state.Angles,
                    Velocity = state.Velocity,
                };
                track.Interp.AutoVelocity = state.Velocity == NVec3.Zero;
                track.Interp.Note(bsnap, brushTeleported, track.LastServerTime);
                track.LastServerTime = serverTime;
            }
            if (_brushTracks.Count > _brushModels.Count)
            {
                _staleScratch.Clear();
                foreach (int id in _brushTracks.Keys)
                    if (!_brushModels.ContainsKey(id))
                        _staleScratch.Add(id);
                for (int i = 0; i < _staleScratch.Count; i++)
                    _brushTracks.Remove(_staleScratch[i]);
            }
            if (hadBrushes || _brushModels.Count > 0)
                BrushesChanged?.Invoke(_brushModels);

            if (PlayerCollision is { } others)
                using (VortexArena.Common.Diagnostics.Prof.Sample("cn.players"))
                    if (others.Sync(entities, LocalNetId, playing: SpectateeStatus == 0))
                        _reconciler.InvalidatePrediction(); // somebody may stand where the last run passed
        }

        // Feed the fresh owner physics carry (gravity, conveyor, ground brush mover) and the ground brush's
        // snapshot origin into EntityMovementStep BEFORE Reconcile replays unacked inputs.
        NetEntityState groundBrushState = default;
        bool hasGroundBrushSnap = localMoveCarry.GroundBrushNetId != 0
            && _brushModels.TryGetValue(localMoveCarry.GroundBrushNetId, out groundBrushState);
        _entityMovement?.SetMoveCarry(localMoveCarry, hasGroundBrushSnap ? groundBrushState.Origin : default, hasGroundBrushSnap);

        // Fix B — POST-HITCH STALL HOLD (defense-in-depth for the spawn-rubberband; Fix A removes the pre-match-freeze
        // case, this covers any other shared-thread stall: mid-match GC, a heavier map). After a frame hitch the
        // listen server is transiently BEHIND — it hasn't simulated our queued input yet — so this snapshot's
        // authoritative origin sits well behind our prediction. Snapping to it teleports the camera backward even
        // though our prediction is the correct future the server is about to reproduce. So when a hitch armed the
        // hold and the pending correction is MODERATE (a stall lag: between the teleport-snap threshold and a genuine
        // teleport/respawn jump), HOLD: keep the old authoritative baseline and keep predicting forward, WITHOUT
        // snapping. Bounded to MaxHitchSkips snapshots so a genuine desync still corrects; it releases the moment the
        // server catches up (pending error drops back under the snap threshold) or the player teleports for real.
        float pendingErr = (_reconciler.Predicted.Origin - origin).Length();
        if (RecentHitch) _hitchHoldActive = true;
        bool holdPlayer = warpFrame == _serverState.WarpFrame && warpFrame == _reconciler.Predicted.WarpFrame
            && _hitchHoldActive && _hitchSkips < MaxHitchSkips
            && pendingErr > Reconciler.MaxErrorOrigin && pendingErr < Reconciler.MaxForceOrigin;
        if (holdPlayer)
        {
            _hitchSkips++; // keep _serverState/_serverAckedSeq from before the stall → keep predicting forward
        }
        else
        {
            _hitchSkips = 0;
            _hitchHoldActive = false;
            // Stash the previous prediction at the (newly) acked frame for the error measurement, then update the
            // authoritative state the reconciler replays from.
            _previousPredictionAtAck = _reconciler.Predicted;
            _serverState = new PredictedState
            {
                WarpFrame = warpFrame,
                Origin = origin,
                Velocity = velocity,
                OnGround = onGround,
                Ledge = ledge,
                OnGroundMover = onGround && localMoveCarry.GroundBrushNetId != 0 && localMoveCarry.GroundVelocity != NVec3.Zero,
                MoverCarryOffset = NVec3.Zero,
            };
            _serverAckedSeq = ackedSeq;
            _reconciler.Pushes = Predictor?.Pushes;
            _reconciler.Pushes?.OnServer(_incomingWeapons, ackedSeq, _inputBuffer.NextSeq - 1);

            // Reconcile immediately so prediction error is measured + smoothing armed the moment the ack lands.
            _reconciler.Reconcile(_serverState, _serverAckedSeq, _vars, serverTime, _previousPredictionAtAck);
        }
        // The weapons have no view to smooth, so the hold above does not apply: they always follow the newest ack.
        // After the brushes and the players' stand-ins moved, because the commands since the ack may run again.
        if (Predictor is { } weapons)
            using (VortexArena.Common.Diagnostics.Prof.Sample("cn.weapons"))
                weapons.OnServerState(_incomingWeapons, ackedSeq, _inputBuffer);

        // Spawn/respawn settle-snap: a freshly spawned player teleports to its spawn point and FALLS to the floor.
        // The client predicts that whole fall in one replay (it lands instantly) while the server descends one tick
        // per frame — so the reconcile measures a big positive prediction LEAD every fall snapshot and folds it
        // into the view smoother, floating the camera ~150u up for seconds. Treat the spawn+settle as a teleport
        // (QC csqcmodel_teleported: a respawn snaps the view, never smooths): keep the smoother cleared until the
        // server reports the player has landed (on-ground). After that the player is stable (oErr≈0) so normal
        // smoothing resumes cleanly. The mid-game teleporter/respawn-in-place cases are still caught by the
        // teleport-sized origin reset in Reconciler.SetPredictionError.
        if (Health > 0 && !_wasAliveLastSnap)
            _settlingAfterSpawn = true;
        _wasAliveLastSnap = Health > 0;
        if (_settlingAfterSpawn)
        {
            _reconciler.ResetError();
            if (_serverState.OnGround)
                _settlingAfterSpawn = false; // landed: prediction has converged, resume smoothing
        }

        // PRE-MATCH FREEZE: keep the view smoother CLEARED for the whole pre-match countdown (server holds the
        // player at spawn, canMove=false, while serverTime < MatchStartTime and we're not in freely-playable
        // warmup). The predictor is also frozen (EntityMovementStep.Frozen) so the error should be ~0, but any
        // residual from inputs buffered before the first MatchState arrived (the MatchStartTime-race) would
        // otherwise be smoothed + re-armed each snapshot and take a freeze-length to bleed off — the vibrate the
        // user saw lingering ~5s into live play. Clearing it every frozen snapshot makes go-live instant + clean.
        // The match-end hold is the same shape (#92): the server stops moving the player at intermission and the
        // predictor is frozen with it, so clear any residual instead of gliding it across the scoreboard.
        if (HeldBeforeStart(serverTime) || MatchIntermission)
            _reconciler.ResetError();

        if (entities is null)
            return; // bad read or missing baseline — wait for a full snapshot

        foreach (KeyValuePair<int, NetEntityState> kv in entities)
        {
            int netId = kv.Key;
            if (kv.Value.Kind == NetEntityKind.BrushCollider)
            {
                _remotes.Remove(netId);
                continue;
            }
            if (netId == LocalNetId)
            {
                // Never interpolate our own entity (we predict it) — but keep its decoded slice so the own name tag
                // (QC Draw_ShowNames self branch: chase_active + hud_shownames_self) can read kind/health/team/flags.
                LocalState = kv.Value;
                continue;
            }

            NetEntityState s = kv.Value;
            RemoteEntity re = GetOrCreateRemote(netId);
            // [T76] A SpawnParity flip is a respawn: snap, even if the segment would unfold through a warpzone.
            bool respawned = re.Interp.HasData
                && ((re.State.Flags ^ s.Flags) & NetEntityFlags.SpawnParity) != 0;
            re.State = s;
            bool teleported = (s.Flags & NetEntityFlags.Teleported) != 0;
            var snap = new Snapshot { Time = serverTime, Origin = s.Origin, Angles = s.Angles, Lean = s.Lean };
            if (s.Kind == NetEntityKind.Player)
                snap.StairOffset = StairOffsetOf(re, s, serverTime, teleported || respawned);
            re.Interp.Note(snap, teleported, re.LastServerTime, _entityMovement?.MapWarpzones ?? WarpzoneTrace.AmbientManager,
                respawned);
            re.LastServerTime = serverTime;
        }

        // drop remotes the server removed this frame (no longer in the reconstructed set).
        _staleScratch.Clear();
        foreach (int id in _remotes.Keys)
            if (id != LocalNetId && !entities.ContainsKey(id))
                _staleScratch.Add(id);
        for (int i = 0; i < _staleScratch.Count; i++)
            _remotes.Remove(_staleScratch[i]);

        // The own entity left the set (we became an observer — the server's entity set skips observers): drop
        // the captured slice so the "watched == self" consumers see NO state rather than the last alive frame
        // (e.g. a fire viewmodel frame latched at the moment of death).
        if (LocalNetId != 0 && !entities.ContainsKey(LocalNetId))
            LocalState = null;

        if (Predictor is { } predictor)
        {
            if (LocalState is { } own)
                predictor.Hits.OnServer(ackedSeq, predictor.Shots.TimeOf(ackedSeq), own.HitTime, own.HitDamageDealtTotal,
                    own.TypeHitTime, own.KillTime);
            else
                predictor.Hits.Clear();
            predictor.Projectiles?.OnSnapshot(serverTime, ackedSeq, _inputBuffer.NextSeq - 1, LocalNetId, entities);
        }

        HasEntitySnapshot = true;
        SnapshotRevision++;
    }

    /// <summary>Sees the stairs other players are on. Null draws them at the height the server says.</summary>
    public StairProbe? PlayerStairs;
    /// <summary>Seconds another player's body takes to glide over a single step.</summary>
    public float PlayerStairTime;
    public float PlayerJumpStepHeight;

    // Smoothed from snapshot to snapshot, where a step is whole, and blended between them with the origin.
    private float StairOffsetOf(RemoteEntity re, in NetEntityState s, float serverTime, bool snapped)
    {
        if (PlayerStairs is null)
        {
            re.Stairs = null;
            return 0f;
        }
        // A server tick holds whole commands of the player, so the origin may be most of a tick off the clock.
        StairSmoother stairs = re.Stairs ??= new StairSmoother { ClockSlack = 1f / 72f };
        stairs.Probe = PlayerStairs;
        stairs.StepHeight = PlayerStairs.StepHeight;
        stairs.JumpStepHeight = PlayerJumpStepHeight;
        stairs.EaseTime = PlayerStairTime;
        float passed = serverTime - re.LastServerTime;
        return stairs.Advance(new(s.Origin, s.Velocity, passed, (s.Flags & NetEntityFlags.OnGround) != 0)
        {
            // Out of sight for a while, or a replay that was wound back: what happened between is not known.
            Snap = snapped || passed < 0f || passed >= InterpolationBuffer.MaxInterval || s.VehicleView.VehKind != 0
                || (s.Flags & NetEntityFlags.Climbing) != 0,
        });
    }

    private RemoteEntity GetOrCreateRemote(int netId)
    {
        if (!_remotes.TryGetValue(netId, out RemoteEntity? re))
        {
            re = new RemoteEntity();
            _remotes[netId] = re;
        }
        return re;
    }

    /// <summary>The net ids of all known remote entities (the renderer iterates these to place nodes).</summary>
    public IReadOnlyCollection<int> RemoteIds => _remotes.Keys;

    /// <summary>
    /// Resolve the smoothed visual pose of an inline brush mover for this render frame. Non-ridden movers
    /// smoothly interpolate between snapshots at <see cref="PlayerRenderTime"/> (matching remote players).
    /// When the local player is actively riding a moving brush with client prediction enabled, its visual
    /// origin rides in lockstep with <see cref="PredictedMoverCarryOffset"/> (plus any sub-tic lead) so the
    /// elevator floor never lags behind or clips through the player's feet.
    /// </summary>
    internal bool TrySampleBrushPose(int id, float subticLead, out NVec3 origin, out NVec3 angles)
    {
        if (!_brushTracks.TryGetValue(id, out BrushTrack? track) || !track.Interp.HasData)
        {
            origin = default;
            angles = default;
            return false;
        }
        Snapshot s = track.Interp.Sample(PlayerRenderTime);
        origin = s.Origin;
        angles = s.Angles;

        if (UseClientMovement
            && id == LocalGroundBrushNetId
            && _reconciler.Predicted.OnGroundMover)
        {
            // Keep the ridden platform floor in exact phase with the predicted rider (LatestServerTime +
            // MoverCarryOffset + optional Path-B sub-tic lead). Clamp subticLead so a hitch cannot overshoot.
            float clampedLead = Math.Clamp(subticLead, 0f, 0.05f);
            origin = track.State.Origin + _reconciler.Predicted.MoverCarryOffset + track.State.Velocity * clampedLead;
        }
        return true;
    }

    /// <summary>Concrete non-boxing key collection for hot-path snapshot iteration.</summary>
    internal Dictionary<int, RemoteEntity>.KeyCollection RemoteIdKeys => _remotes.Keys;

    /// <summary>Replaces <paramref name="into"/> with the remote entity ids in ascending order - a stable
    /// numbering for a consumer that indexes entities 0..N-1 (the mod sandbox's entity records).</summary>
    public void CopyRemoteIds(List<int> into)
    {
        into.Clear();
        foreach (int id in _remotes.Keys) into.Add(id);
        into.Sort();
    }

    /// <summary>As <see cref="SampleRemote(int, float, out NVec3, out NVec3)"/>, but where the player's hull is,
    /// for what collides or is hit: on stairs the drawn body is up to a step above or below it.</summary>
    public bool SampleRemoteHull(int netId, float now, out NVec3 origin)
    {
        origin = default;
        if (NoLerp || !_remotes.TryGetValue(netId, out RemoteEntity? re) || !re.Interp.HasData)
            return false;
        origin = re.Interp.Sample(now).Origin;
        return true;
    }

    /// <summary>
    /// The interpolated render pose of remote entity <paramref name="netId"/> at client time
    /// <paramref name="now"/> (origin + seam-safe blended angles). Returns false when interpolation is disabled
    /// or there is no sample.
    /// Interpolate slightly behind the latest server time for smoothness; here <paramref name="now"/> is
    /// typically <see cref="RenderNow"/>. Passing <see cref="LatestServerTime"/> selects the newest pose.
    /// </summary>
    public bool SampleRemote(int netId, float now, out NVec3 origin, out NVec3 angles)
        => SampleRemote(netId, now, out origin, out angles, out _);

    /// <inheritdoc cref="SampleRemote(int, float, out NVec3, out NVec3)"/>
    public bool SampleRemote(int netId, float now, out NVec3 origin, out NVec3 angles, out NVec3 lean)
    {
        if (NoLerp)
        {
            // DP cl_nolerp 1: no two-snapshot interpolation — callers fall back to the raw newest state.
            origin = default;
            angles = default;
            lean = default;
            return false;
        }
        if (_remotes.TryGetValue(netId, out RemoteEntity? re) && re.Interp.HasData)
        {
            Snapshot s = re.Interp.Sample(now);
            origin = s.Origin + new NVec3(0f, 0f, s.StairOffset);
            angles = s.Angles;
            lean = s.Lean;
            return true;
        }
        origin = default;
        angles = default;
        lean = default;
        return false;
    }

    /// <summary>Resolve the followed player's view pose on <see cref="PlayerRenderTime"/> (interpolated across
    /// snapshots, matching <see cref="ClientEntityView"/>), falling back to the latest snapshot when interpolation
    /// is disabled or unavailable.</summary>
    internal bool TryGetFollowedPose(out NVec3 origin, out NVec3 angles)
        => TryGetFollowedPose(out origin, out angles, out _, out _, out _);

    /// <summary>
    /// Resolve the followed player's interpolated pose, interpolated velocity, ground flag, and teleport flag
    /// on <see cref="PlayerRenderTime"/> so the first-person spectate <c>ViewModel</c> can sway smoothly
    /// without reading discrete snapshot velocities or the local <c>MOVETYPE_NONE</c> spectator carrier.
    /// </summary>
    internal bool TryGetFollowedPose(out NVec3 origin, out NVec3 angles, out NVec3 velocity, out bool onGround, out bool teleported)
    {
        int followId = SpectatingNetId;
        if (followId != 0)
        {
            bool hasState = TryGetViewedState(followId, out var state);
            onGround = hasState && (state.Flags & NetEntityFlags.OnGround) != 0;
            teleported = hasState && (state.Flags & NetEntityFlags.Teleported) != 0;

            if (!NoLerp && _remotes.TryGetValue(followId, out RemoteEntity? re) && re.Interp.HasData)
            {
                Snapshot s = re.Interp.Sample(PlayerRenderTime);
                origin = s.Origin + new NVec3(0f, 0f, s.StairOffset);
                angles = s.Angles;
                velocity = s.Velocity;
                return true;
            }
            if (hasState)
            {
                origin = state.Origin;
                angles = state.Angles;
                velocity = state.Velocity;
                return true;
            }
        }

        origin = angles = velocity = default;
        onGround = teleported = false;
        return false;
    }

    /// <summary>The latest decoded properties (kind/model/frame/health/team/flags) of a remote entity, for the
    /// renderer to pick the right model + nameplate. Returns false if the entity is unknown.</summary>
    public bool TryGetRemoteState(int netId, out NetEntityState state)
    {
        if (_remotes.TryGetValue(netId, out RemoteEntity? re)) { state = re.State; return true; }
        state = default;
        return false;
    }

    /// <summary>
    /// The decoded entity slice of the player this client is LOOKING THROUGH — works for the OWN entity too.
    /// The own entity never enters the remote table (<see cref="HandleSnapshot"/> diverts it to
    /// <see cref="LocalState"/> so it's never interpolated), so a <see cref="TryGetRemoteState"/> on
    /// <see cref="LocalNetId"/> always MISSES — the silent breaker of every pure-client "watched == self"
    /// consumer (viewmodel anim frame, viewmodel colors, vortex glow). Use THIS for view-through reads.
    /// (v14: the server actually SENDS the own entity — before that the divert branch was dead and LocalState
    /// stayed null for the whole session, which is why the #49/#51/#58 fixes didn't land on the wire.)
    /// </summary>
    public bool TryGetViewedState(int netId, out NetEntityState state)
    {
        if (netId != 0 && netId == LocalNetId && LocalState is { } ls) { state = ls; return true; }
        return TryGetRemoteState(netId, out state);
    }

    /// <summary>Drop a remote entity (the renderer calls this when the server stops sending it / it's removed).</summary>
    public void ForgetRemote(int netId) => _remotes.Remove(netId);

    // ---- event bundles ----

    private void HandleEventBundle(ref BitReader r)
    {
        int count = r.ReadUShort();
        int shot = 0; // which of the player's own shots the following effects belong to (ShotTag)
        bool ownFlash = false;
        for (int i = 0; i < count; i++)
        {
            int effectId = r.ReadUShort();
            int bodyLen = r.ReadUShort();
            ReadOnlySpan<byte> body = r.ReadBytes(bodyLen);
            if (r.BadRead)
                return;
            if (effectId == AttachedDamageWire.EffectRecordId)
            {
                if (Accepted && AttachedDamageWire.Read(body) is { } hit && hit.WeaponId < Weapons.Count
                    && !AlreadyShown(shot, PredictedShotLedger.HitKey(hit.TargetId, hit.WeaponId), default))
                    AttachedDamageReceived?.Invoke(hit);
            }
            else if (effectId == ShotTag.EffectRecordId)
            {
                (shot, ownFlash) = ShotTag.ReadEffectRecord(body);
            }
            else if (effectId == EffectNetProtocol.ByNameSentinelId)
                DecodeEffectByName(body, shot, ownFlash);
            else
                DecodeEffect(effectId, body, shot, ownFlash);
        }
    }

    private void HandleDamageNumbers(ref BitReader r)
    {
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            if (DamageNumberWire.Read(ref r) is not { } number)
                return;
            uint shot = ShotTag.Resolve(number.Shot, _inputBuffer.NextSeq - 1);
            int predicted = shot != 0 && Predictor is { } weapons
                ? weapons.Hits.Confirm(shot, weapons.Shots.TimeOf(shot), number.Target, number.Weapon) : 0;
            DamageNumberReceived?.Invoke(number, predicted);
        }
    }

    /// <summary>Whether the prediction of the player's own shots has already shown this (section 4.4 of the spec).</summary>
    private bool AlreadyShown(int shot, long key, NVec3 at)
        => shot != 0 && Predictor is { } weapons
            && weapons.Covers(ShotTag.Resolve(shot, _inputBuffer.NextSeq - 1), ShotTag.IndexOf(shot), key, at);

    /// <summary>
    /// Decode an engine-fallback by-name effect record (the QC <c>Send_Effect_</c> →
    /// <c>__pointparticles(_particleeffectnum(name))</c> path): the body is a length-prefixed effectinfo NAME
    /// followed by the usual EFF_NET payload for a POINT effect. We resolve nothing through the registry; the name
    /// is carried verbatim so the renderer can look it up in the effectinfo.txt catalog (DP's _particleeffectnum
    /// equivalent), exactly as the listen-server in-process mirror already does.
    /// </summary>
    private void DecodeEffectByName(ReadOnlySpan<byte> body, int shot, bool ownFlash)
    {
        var br = new BitReader(body);
        string name = br.ReadString();

        NVec3 origin = new(br.ReadFloat(), br.ReadFloat(), br.ReadFloat());
        int flags = br.ReadByte();

        NVec3 velocity = default, colorMin = default, colorMax = default;
        if ((flags & EffectNetProtocol.NetVelocity) != 0)
            velocity = new NVec3(br.ReadFloat(), br.ReadFloat(), br.ReadFloat());
        if ((flags & EffectNetProtocol.NetColorMin) != 0)
            colorMin = ReadColor(ref br);
        if ((flags & EffectNetProtocol.NetColorSame) != 0)
            colorMax = colorMin;
        else if ((flags & EffectNetProtocol.NetColorMax) != 0)
            colorMax = ReadColor(ref br);

        int count = br.ReadByte(); // __pointparticles is always a point effect → count present
        var flash = MuzzleFlashSource.Read(ref br, flags);
        if (br.BadRead || string.IsNullOrEmpty(name))
            return;
        if (AlreadyShown(shot, PredictedShotLedger.EffectKey(null, name), origin))
            return;

        EffectReceived?.Invoke(new EffectEvent(null, name, origin, velocity, count, colorMin, colorMax,
            flash: flash, ownFlash: ownFlash));
    }

    /// <summary>
    /// Decode one EFF_NET_* effect body (the inverse of <see cref="EffectNetProtocol.Encode"/>) and raise
    /// <see cref="EffectReceived"/>. The body is: origin vector (3 floats), an extraflags byte, then — gated
    /// by the flags — velocity (3 floats), color-min triple, color-max triple, and (point effects only) a
    /// count byte. Trail effects carry no count.
    /// </summary>
    private void DecodeEffect(int effectId, ReadOnlySpan<byte> body, int shot, bool ownFlash)
    {
        Effect? effect = (effectId >= 0 && effectId < Effects.Count) ? Effects.ById(effectId) : null;
        var br = new BitReader(body);

        NVec3 origin = new(br.ReadFloat(), br.ReadFloat(), br.ReadFloat());
        int flags = br.ReadByte();

        NVec3 velocity = default, colorMin = default, colorMax = default;
        if ((flags & EffectNetProtocol.NetVelocity) != 0)
            velocity = new NVec3(br.ReadFloat(), br.ReadFloat(), br.ReadFloat());
        if ((flags & EffectNetProtocol.NetColorMin) != 0)
            colorMin = ReadColor(ref br);
        // EFF_NET_COLOR_SAME means min == max; only color-max is sent when distinct.
        if ((flags & EffectNetProtocol.NetColorSame) != 0)
            colorMax = colorMin;
        else if ((flags & EffectNetProtocol.NetColorMax) != 0)
            colorMax = ReadColor(ref br);

        bool trail = effect is { IsTrail: true };
        int count = trail ? 0 : br.ReadByte();
        var flash = MuzzleFlashSource.Read(ref br, flags);
        if (br.BadRead)
            return;
        if (AlreadyShown(shot, PredictedShotLedger.EffectKey(effect, ""), origin))
            return;

        ArcPath? path = (flags & ArcPathWire.Flag) != 0 && trail
            ? ArcPathWire.Read(ref br, origin, velocity) : null;
        bool firstPersonCasing = (flags & EffectNetProtocol.NetFirstPersonCasing) != 0;
        EffectReceived?.Invoke(new EffectEvent(effect, effect?.Name ?? "", origin, velocity, count,
            colorMin, colorMax, firstPersonCasing, flash, path, ownFlash, (flags & EffectNetProtocol.NetOwnShot) != 0));
    }

    // EFF_NET color components are quantized as rint(bound(0,16*c,255)); decode back to the [0,16) float range.
    private static NVec3 ReadColor(ref BitReader r)
    {
        float x = r.ReadByte() / 16f;
        float y = r.ReadByte() / 16f;
        float z = r.ReadByte() / 16f;
        return new NVec3(x, y, z);
    }

    /// <summary>
    /// Decode a <see cref="NetControl.SoundBundle"/> via the shared <see cref="VortexArena.Net.SoundWire"/> codec
    /// (the inverse of <c>ServerNet.WriteSound</c>) and raise <see cref="SoundReceived"/> per record — sample,
    /// origin, volume, attenuation, channel, the source entity net id, and the loop/stop flags.
    /// <see cref="BitReader.BadRead"/> guards a truncated/oversized record — bail like <see cref="DecodeEffect"/>.
    /// </summary>
    private void HandleSoundBundle(ref BitReader r)
    {
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            VortexArena.Net.SoundWire rec = VortexArena.Net.SoundWire.Read(ref r);
            if (r.BadRead)
                return;
            // Naming one of this player's own commands, a sound without a source is an impact and one with
            // another source is that player's or thing's own voice, which is never predicted. One of the
            // command's projectiles makes its own sounds, such as a bounce.
            bool fromPlayer = rec.SourceNetId != 0 && rec.SourceNetId == LocalNetId;
            if (rec.Shot != 0 && (rec.SourceNetId == 0 || fromPlayer || (ShotTag.IndexOf(rec.Shot) != 0 && !rec.Loop && !rec.Stop))
                && AlreadyShown(rec.Shot, PredictedShotLedger.SoundKey(rec.Channel, fromPlayer), fromPlayer ? default : rec.Origin))
                continue;
            SoundReceived?.Invoke(new SoundEvent(rec.Sample, rec.Origin, rec.Volume, rec.Attenuation,
                rec.Channel, rec.SourceNetId, rec.Loop, rec.Stop, rec.Pitch));
        }
    }

    /// <summary>
    /// [T76] Dispatch one packet from a replay-discontinuity marker's rebuild window. Only three kinds are accepted
    /// (anything else from a misbehaving server is dropped rather than dispatched, so a marker cannot smuggle a
    /// handshake or a snapshot): notification bundles, whose notifications carry
    /// <see cref="NotificationEvent.RebuildAge"/> = <paramref name="ageSeconds"/>; [T78] recorded chat lines, raised
    /// on <see cref="ReplayChatReceived"/> backdated by the age; and [T78] the loop-sound bundle (spec §7), of which
    /// only LOOP records are dispatched — a rebuild restarts what was looping at the new instant and must never
    /// re-fire a one-shot.
    /// </summary>
    public void ApplyReplayRebuildPacket(byte[] packet, float ageSeconds)
    {
        if (packet.Length == 0 || !float.IsFinite(ageSeconds))
            return;
        if (packet[0] == (byte)NetControl.ReplayChat)
        {
            var cr = new BitReader(packet);
            cr.ReadByte();
            HandleReplayChat(ref cr, Math.Max(0f, ageSeconds), rebuild: true);
            return;
        }
        if (packet[0] == (byte)NetControl.SoundBundle)
        {
            ApplyRebuildLoops(packet);
            return;
        }
        if (packet[0] != (byte)NetControl.ReliableBundle)
            return;
        var r = new BitReader(packet);
        r.ReadByte();
        _rebuildAge = Math.Max(0f, ageSeconds);
        try
        {
            HandleReliableBundle(ref r);
        }
        finally
        {
            _rebuildAge = -1f;
        }
    }

    private void ApplyRebuildLoops(byte[] packet)
    {
        var r = new BitReader(packet);
        r.ReadByte();
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            VortexArena.Net.SoundWire rec = VortexArena.Net.SoundWire.Read(ref r);
            if (r.BadRead)
                return;
            if (!rec.Loop || rec.Stop)
                continue;
            SoundReceived?.Invoke(new SoundEvent(rec.Sample, rec.Origin, rec.Volume, rec.Attenuation,
                rec.Channel, rec.SourceNetId, loop: true, stop: false, rec.Pitch));
        }
    }

    private void HandleReliableBundle(ref BitReader r)
    {
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            int notifId = r.ReadUShort();
            var type = (MsgType)r.ReadByte();
            string text = r.ReadString();
            int strN = r.ReadByte();
            var strs = strN > 0 ? new string[strN] : Array.Empty<string>();
            for (int s = 0; s < strN; s++) strs[s] = r.ReadString();
            int fltN = r.ReadByte();
            var flts = fltN > 0 ? new float[fltN] : Array.Empty<float>();
            for (int f = 0; f < fltN; f++) flts[f] = r.ReadFloat();
            if (r.BadRead)
                return;

            Notification? notif = (notifId >= 0 && notifId < Notifications.Count) ? Notifications.ById(notifId) : null;
            NotificationReceived?.Invoke(new NotificationEvent(notif, type, text, strs, flts, _rebuildAge));
        }
    }

    // =====================================================================================
    //  Helpers
    // =====================================================================================

    private static PlayerState DefaultVars()
    {
        // The movement-var seed the predictor carries before the first movevar block arrives. Built from the
        // shared deterministic defaults (NOT a lone hardcoded constant) so it already agrees with the server's
        // stock physics; once a MoveVarsBlock lands, HandleSnapshot refreshes this from the REPLICATED cvars via
        // VarsFromCvars() so a mid-match physics/mutator change is reflected in prediction.
        return ToPlayerVars(MovementParameters.Defaults);
    }

    /// <summary>
    /// Rebuild the predictor's <see cref="PlayerState"/> movement-var set from the live cvar store after the
    /// server's replicated <see cref="MoveVarsBlock"/> was applied — i.e. read the SERVER's
    /// sv_maxspeed/accelerate/airaccelerate/friction/stopspeed/jumpvelocity/gravity/stepheight rather than the
    /// hardcoded defaults. <c>MovementParameters.FromCvars()</c> consults <c>Api.Cvars</c>, which the
    /// just-run <c>MoveVarsBlock.Apply</c> stamped, so this picks up the authoritative physics.
    /// </summary>
    private static PlayerState VarsFromCvars() => ToPlayerVars(MovementParameters.FromCvars());

    /// <summary>Project the movement-var subset of a <see cref="MovementParameters"/> onto the owner-replicated
    /// <see cref="PlayerState"/> the reconciler carries (the MOVEVARS_* the predictor depends on). Local mapping so
    /// this stays in the net layer without touching the shared physics/stat types.</summary>
    private static PlayerState ToPlayerVars(in MovementParameters mp) => new()
    {
        MaxSpeed = mp.MaxSpeed,
        Accelerate = mp.Accelerate,
        AirAccelerate = mp.AirAccelerate,
        Friction = mp.Friction,
        StopSpeed = mp.StopSpeed,
        JumpVelocity = mp.JumpVelocity,
        Gravity = mp.Gravity,
        StepHeight = mp.StepHeight,
    };

    public void Dispose()
    {
        // Drop the per-player physics override this session may have installed — it's session state, and a
        // later session (or a local GameDemo) must not predict with a stale preset.
        MovementParameters.PredictionOverride = null;
        ResetMovementMutators();
        // Same for the server's weapon settings: put this player's own values back.
        if (_weaponBalance.Active && Api.Services is not null)
            _weaponBalance.Restore(Api.Cvars);
        // The connection is over: the server's mod stops and everything about this connection's offer is forgotten.
        OwnedModLayer()?.EndServerSession();
        _modSession = false;
        _transport.Dispose();
        Identity.Dispose();
    }
}
