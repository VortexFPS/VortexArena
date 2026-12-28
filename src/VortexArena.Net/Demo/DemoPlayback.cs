using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Demo;

/// <summary>
/// The replay entity injector (planning/specs/demo-replay-and-spectator.md §6): when installed on
/// <c>ServerNet.ReplaySource</c>, <c>BuildEntitySet</c> uses this INSTEAD of the live world scan — the recorded
/// set becomes the only source of networked entities (all humans on a replay host are observers, which the
/// scan skips anyway), and the normal snapshot broadcast + client interpolation pipeline does the rest.
/// </summary>
public interface IReplayEntitySource
{
    /// <summary>Copy the entity set at the current playhead into <paramref name="into"/> (already cleared by
    /// the caller), remapped into the replay id space so recorded ids never collide with live viewer ids.
    /// <paramref name="replayServerTime"/> is the replay world's own clock (the snapshot's time): recorded
    /// absolute-time fields are rebased onto it so the client's <c>now − t</c> phases come out right ([T76]).</summary>
    void CopyEntities(Dictionary<int, NetEntityState> into, float replayServerTime);

    /// <summary>Move every recorded event packet the playhead crossed since the last drain into
    /// <paramref name="into"/>, in recorded order, entity ids already remapped. The server calls this right
    /// after the snapshot that carries the matching entity state, on the same thread and in the same encode, so
    /// a viewer receives snapshot then events in the order the live match sent them ([T76]).</summary>
    void DrainEvents(List<DemoEventPacket> into);
}

/// <summary>
/// [T78] The recorded match STATE at the playhead (format v3's sticky blocks — <see cref="DemoStateChannel"/>), for a
/// replay host to send in place of its own inert world's: the scoreboard and score layout ride the snapshot, the
/// match clock and the Onslaught radar graph go out as their own packets. A v2 demo has none of it, and the host
/// then falls back to its own (empty) state.
/// </summary>
public interface IReplayStateSource
{
    /// <summary>The latest recorded block of <paramref name="channel"/> at the playhead, already in the replay's id
    /// space, and a version that changes whenever the block's bytes do (seek included) — the per-peer send gate.</summary>
    bool TryGetState(DemoStateChannel channel, out byte[] block, out int version);

    /// <summary>The recorded match-clock packet with its game-start time moved onto the replay world's clock (so the
    /// HUD timer shows the recorded match time, frozen while paused), or null when the demo has none.</summary>
    byte[]? RebasedMatchState();

    /// <summary>The recorded clock is standing still (paused, rewinding, held at the end): the match timer must show a
    /// frozen time although the replay world's clock runs on (<see cref="ReplayMatchClockGate"/>).</summary>
    bool MatchClockFrozen { get; }

    // [T78 recorder gaps] Defaults so a source without the 2026-12-17 channels (a test double) keeps compiling and
    // simply has none of them; DemoPlayback and the relay's RelayViewers implement them.

    /// <summary>The latest block of a KEYED channel (<see cref="DemoStateChannel.PlayerView"/>) for the player the
    /// replay shows as <paramref name="replayId"/>, at the playhead. False when that player has none (left, not yet
    /// recorded, a v2 or an older v3 demo).</summary>
    bool TryGetPlayerState(DemoStateChannel channel, int replayId, out byte[] block, out int version)
    {
        block = Array.Empty<byte>();
        version = 0;
        return false;
    }

    /// <summary>The replay ids (ascending) that have a block on keyed <paramref name="channel"/> at the playhead: the
    /// players a viewer can follow with a HUD.</summary>
    void CollectPlayerStateIds(DemoStateChannel channel, List<int> into) { }

    /// <summary>Seconds to add to a recorded absolute time (the recording's clock) to put it on the replay world's
    /// clock — the same offset the entity time fields are rebased by. 0 before the first copy.</summary>
    double ReplayClockOffset => 0.0;

    /// <summary>What a block's version number belongs to: a send gate compares versions only within one identity
    /// (a relay's shared playback is replaced on a relink, and the new one numbers its versions from 1 again).</summary>
    object StateIdentity => this;
}

/// <summary>One recorded event packet due for re-broadcast (raw wire bytes + the channel it was sent on).</summary>
public readonly struct DemoEventPacket
{
    public readonly byte[] Data;
    public readonly bool Reliable;

    public DemoEventPacket(byte[] data, bool reliable)
    {
        Data = data;
        Reliable = reliable;
    }
}

/// <summary>
/// Plays a <c>.xgd</c> demo back into a replay host (T63, planning/specs/demo-replay-and-spectator.md §3/§6):
/// owns the playhead, reconstructs the recorded entity set at any time (nearest keyframe ≤ target, deltas
/// re-applied forward — the seek contract), and windows the recorded event packets so effects/sounds/kill-feed
/// re-fire exactly when the playhead crosses them (forward only; a seek skips them and flags every entity
/// <see cref="NetEntityFlags.Teleported"/> so clients snap instead of lerping across the discontinuity).
///
/// Two-clock model (§3): the host advances the playhead by <c>realDelta × Speed</c> (<see cref="Advance"/>)
/// while the replay server's own sim clock keeps running at real time — pause freezes the recorded entities
/// but snapshots keep flowing, so spectators keep moving smoothly through a frozen scene.
///
/// [T76] correctness at the data/timing layer:
/// <list type="bullet">
///   <item>The playhead is a <c>double</c>, so a long run of tiny frame deltas lands on the same recorded frames
///   as one large step. Frame selection uses a small epsilon (float ULP of the recorded clock), not half a
///   tick, because sub-tick interpolation now covers the gap between two recorded frames.</item>
///   <item>Sub-tick interpolation: between recorded frame t0 and the next frame t1, origin, velocity and
///   angles are blended by the playhead's fraction, so 0.25× slow motion is smooth instead of repeating each
///   recorded tick four times.</item>
///   <item>Discontinuities survive folding: when several recorded frames collapse into one injected set
///   (fast-forward, a host hitch, every rewind step), any entity that teleported, spawned or despawned in the
///   folded span is stamped Teleported. Rewind folds the span it crossed backwards the same way.</item>
///   <item>Recorded absolute server times (<c>AnimActionTime</c>, <c>OrbExpire</c>, <c>NadeDarknessTime</c>,
///   status-effect expiries, hit/kill times) are rebased from the recording's clock to the replay world's.</item>
///   <item>Event packets have their entity ids remapped like the snapshot (<see cref="DemoEventIndex"/>).</item>
///   <item>All public members are serialized by one lock. NetGame keeps replay hosts single-threaded (see
///   <c>NetGame.StartListenServer</c>), so the lock is uncontended; it is there so a future threaded or relay
///   host cannot tear the entity set mid-copy ("Collection was modified").</item>
///   <item>It is an <see cref="IReplayTimeline"/>: every jump (seek, backward step, start and end of a smooth
///   rewind) is a numbered <see cref="ReplayDiscontinuity"/>, raised as an event for host-side consumers and
///   queued into the event stream as a <see cref="ReplayDiscontinuityWire"/> marker for viewers, carrying the
///   notification packets of the rebuild window (<see cref="RebuildWindowSeconds"/>) so a viewer's kill feed and
///   centerprints come back as they were on first playback (spec §7).</item>
/// </list>
///
/// Pure C# — no Godot types; the Godot host opens the stream and drives <see cref="Advance"/> per frame.
/// </summary>
public sealed class DemoPlayback : IReplayEntitySource, IReplayStateSource, IReplayTimeline, IReplayMatchEvents, IDisposable
{
    /// <summary>The supported speed magnitude range (0.25×/0.5×/1×/2×/4× per T63; the clamp admits anything
    /// between). Negative = smooth rewind (§3): the playhead decreases and each frame's state is re-derived
    /// from the keyframe at-or-before it, so clients interpolate smooth reverse motion — no teleport snap.</summary>
    public const float MinSpeed = 0.25f;
    public const float MaxSpeed = 4f;

    /// <summary>Two consecutive recorded frames further apart than this are never blended (the client's own
    /// <c>InterpolationBuffer.TeleportDistance</c>): a jump that big is a teleport the recorder missed.</summary>
    private const float MaxLerpDistance = 1000f;

    private readonly object _sync = new();
    private readonly IDemoFrameSource _reader; // [T80] a file, or the relay's live buffer
    private readonly bool _ownsSource;
    private readonly double _origin;      // recorded server time of the first frame (the playhead's zero)
    private readonly double _epsilon;     // frame-selection slack: float ULP of the recorded clock, not a half tick
    private readonly double _tickPeriod;  // recorded seconds per tick

    // The reconstructed entity set at the last applied entity frame + the sequential read cursor.
    private Dictionary<int, NetEntityState> _current = new();
    private double _currentTime;          // recorded server time of the frame _current reflects
    private long _cursor;
    private bool _primed;                 // the first frame (a keyframe) has been applied

    // Look-ahead for sub-tick interpolation: the entities the NEXT entity frame changes, decoded against _current.
    private readonly Dictionary<int, NetEntityState> _nextChanged = new();
    private readonly HashSet<int> _nextRemoved = new();
    private double _nextTime;
    private bool _nextValid;
    private long _nextComputedFor = -1;   // the cursor _next was decoded at (-1 = stale)

    // Discontinuity fold: ids that teleported/spawned/despawned in recorded frames applied since the last copy.
    private readonly HashSet<int> _fold = new();
    private readonly Dictionary<int, NetEntityState> _scratch = new();
    private readonly HashSet<int> _keyScratch = new();
    private bool _copiedSinceApply;       // the current frame's own Teleported stamp was already delivered once
    private bool _teleportNextCopy;       // set on seek: flag everything Teleported on the next inject
    private bool _rebuiltSinceCopy;       // a seek/rewind step happened since the last copy (holds edge times)

    private readonly List<DemoEventPacket> _pendingEvents = new();
    private readonly HashSet<byte> _unknownEventLogged = new();
    private double _playhead;             // seconds since the demo's first frame
    private float _speed = 1f;
    private volatile bool _paused;

    // Discontinuities ([T76] spec §7): numbered, raised after the lock is released, and mirrored into the event
    // stream as markers. _rewinding spans RewindStart → RewindSettle.
    private int _generation;
    private bool _rewinding;
    private readonly List<ReplayDiscontinuity> _toRaise = new();
    private readonly List<ReplayRebuildRecord> _rebuildScratch = new();

    // [T76] Marker coalescing. The newest undrained marker is held unencoded behind a placeholder packet in
    // _pendingEvents (found by reference), so a later discontinuity before the drain can fold into it instead of
    // queueing a second reliable packet of up to MaxRecordBytes. Encoded (rebuild window and all) only at the
    // drain, for the final target. See QueueMarker.
    private static readonly byte[] DeferredMarkerSlot = { ReplayDiscontinuityWire.ControlReplayDiscontinuity };
    private ReplayDiscontinuity _deferredMarker;
    private bool _deferredWindowed;       // the deferred marker carries a rebuild window
    private bool _hasDeferredMarker;

    // Recording clock → replay clock rebase (see RebaseTimes).
    private double _timeOffset;
    private bool _haveTimeOffset;
    private readonly Dictionary<int, EdgeTimes> _edgeTimes = new();
    private readonly Dictionary<int, (byte[] Source, double Offset, byte[] Rebased)> _statusBlobs = new();

    // [T78] v3 recorded state at the current entity frame: sticky blocks (with change versions — see ApplyState) and
    // the per-player view angles (recorded ids), plus the next tick's angles for sub-tick interpolation.
    // [T78 recorder gaps] Keyed by (channel, key): key 0 for the one-per-channel blocks, the RECORDED player id for the
    // per-player PlayerView channel (DemoLiveState.KeyOf).
    private Dictionary<(DemoStateChannel Channel, int Key), (byte[] Block, int Version)> _states = new();
    private Dictionary<(DemoStateChannel Channel, int Key), (byte[] Block, int Version)> _statesBefore = new();
    // Decode replacement anchors off to the side. Files retain one decoded anchor and a bounded set
    // of validated, remapped sticky blocks. Never cache relay offsets (the DVR's oldest frame can move).
    private long _anchorOffset = -1;
    private Dictionary<int, NetEntityState> _anchorEntities = new();
    private readonly Dictionary<long, (DemoStateChannel Channel, byte[] Block)> _cachedStates = new();
    private int _cachedStateBytes;
    private int _stateVersion;
    private readonly Dictionary<int, Vector3> _viewAngles = new();
    private readonly Dictionary<int, Vector3> _nextViewAngles = new();
    private bool _nextViewValid;
    private readonly HashSet<DemoStateChannel> _malformedStateLogged = new();
    private readonly List<DemoLoopInterval> _loopScratch = new();
    private readonly List<SoundWire> _soundScratch = new();

    private struct EdgeTimes
    {
        public float RecHit, RecTypeHit, RecKill;   // last recorded value seen
        public float OutHit, OutTypeHit, OutKill;   // value last handed to the snapshot
    }

    public DemoPlayback(Stream stream, bool leaveOpen = false)
        : this(new DemoFormat.Reader(stream, leaveOpen), ownsSource: true)
    {
    }

    /// <summary>
    /// [T80] Play any frame source: a file reader, or the relay's live ring buffer (where many playbacks share one
    /// source, so <paramref name="ownsSource"/> is false and disposing a playback leaves the buffer alone). A live
    /// source must already hold a keyframe; the playhead's zero is the source's <see cref="IDemoFrameSource.FirstServerTime"/>,
    /// so every playback on one source agrees on what a time means.
    /// </summary>
    public DemoPlayback(IDemoFrameSource source, bool ownsSource = false)
    {
        _reader = source ?? throw new ArgumentNullException(nameof(source));
        _ownsSource = ownsSource;
        float tickRate = _reader.Header.TickRate > 0f ? _reader.Header.TickRate : 72f;
        _tickPeriod = 1.0 / tickRate;
        _origin = _reader.FirstServerTime;
        // The recorded clock is float32: two frames one tick apart can be off from origin + n/72 by up to an ULP
        // of their magnitude. Slack below a quarter tick keeps neighbouring frames distinct; the 18 h float
        // precision limit (plan §3.9) is the format's, not this class's.
        float magnitude = Math.Max(Math.Abs(_reader.FirstServerTime), Math.Abs(_reader.LastServerTime));
        double ulp = MathF.BitIncrement(magnitude) - magnitude;
        _epsilon = Math.Min(Math.Max(1e-4, 2.0 * ulp), _tickPeriod * 0.25);
        _cursor = _reader.FirstFrameOffset;
        _matchEvents = LoadMatchEvents();
        // Prime the state at time 0 so the first snapshot already carries the recorded world.
        ApplyForwardTo(_origin, emitEvents: false, track: null);
    }

    /// <summary>Open a demo file for playback. Unlike a menu header peek, this requires a playable
    /// clock and a complete starting keyframe, or throws <see cref="InvalidDataException"/>.</summary>
    public static DemoPlayback OpenFile(string path)
    {
        FileStream? stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var reader = new DemoFormat.Reader(stream);
            if (!float.IsFinite(reader.Header.TickRate) || reader.Header.TickRate is <= 0 or > 1000
                || !float.IsFinite(reader.DurationSeconds) || reader.DurationSeconds < 0)
                throw new InvalidDataException("demo has an invalid playback clock");
            if (reader.Keyframes.Count == 0 || reader.Keyframes[0].Offset != reader.FirstFrameOffset)
                throw new InvalidDataException("demo has no starting keyframe");
            var playback = new DemoPlayback(reader, ownsSource: true);
            if (!playback._primed)
                throw new InvalidDataException("demo starting keyframe is incomplete");
            stream = null; // the playback now owns it
            return playback;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    // ---- [match events] ------------------------------------------------------------------------------------------

    private readonly IReadOnlyList<ReplayMatchEvent> _matchEvents;

    /// <summary>[match events] Every match event of a file replay, in timeline seconds (the trailer's index, or one scan
    /// of the frames for a file cut short before its trailer). Empty for a recording that has none (older ones) and
    /// for a relay's live buffer, whose viewers get theirs from the relay's timeline message.</summary>
    public IReadOnlyList<ReplayMatchEvent> MatchEvents => _matchEvents;

    /// <summary>A file's list never changes.</summary>
    public int MatchEventsVersion => 1;

    private IReadOnlyList<ReplayMatchEvent> LoadMatchEvents()
    {
        if (_reader is not DemoFormat.Reader file)
            return Array.Empty<ReplayMatchEvent>();
        IReadOnlyList<DemoMatchEvent> recorded = file.MatchEvents ?? file.ScanMatchEvents();
        if (recorded.Count == 0)
            return Array.Empty<ReplayMatchEvent>();
        var list = new ReplayMatchEvent[recorded.Count];
        double duration = Math.Max(0.0, DurationSeconds);
        for (int i = 0; i < list.Length; i++)
        {
            double at = Math.Clamp(recorded[i].Tick * _tickPeriod - _origin, 0.0, duration);
            list[i] = ReplayMatchEvent.FromDemo(recorded[i], at);
        }
        return list;
    }

    /// <summary>Recorded server time of the first frame: timeline second 0.</summary>
    public double OriginServerTime => _origin;

    /// <summary>The demo header (map/gametype/parity/roster) — the replay host boots from this.</summary>
    public DemoHeaderInfo Header => _reader.Header;

    /// <summary>Demo length in seconds.</summary>
    public float DurationSeconds => _reader.DurationSeconds;

    /// <summary>The playhead position in seconds from the start of the recording (float view for UI).</summary>
    public float PlayheadSeconds => (float)_playhead;

    /// <summary>The exact playhead. Timeline consumers that compare times (triggers, capture) read this one.</summary>
    public double Playhead => _playhead;

    /// <summary>Optional diagnostics sink (the host wires its logger). Used once per unknown event type.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Blend positions between recorded ticks by the playhead's sub-tick fraction (default on). Off
    /// reproduces the recorded ticks exactly, stair-stepping in slow motion.</summary>
    public bool Interpolate { get; set; } = true;

    /// <summary>[T76] How far back a discontinuity's rebuild reaches (the host sets it from
    /// <c>demo_seek_rebuild_window</c>): notification packets recorded in (target − window, target] ride the marker
    /// so the viewer can re-apply them silently. 0 disables the rebuild (the marker still clears transients).</summary>
    public double RebuildWindowSeconds
    {
        get => _rebuildWindow;
        set => _rebuildWindow = double.IsFinite(value) ? Math.Clamp(value, 0.0, 120.0) : _rebuildWindow;
    }
    /// <summary>The default kill-feed lifetime: ten seconds on screen plus three seconds of fade.</summary>
    public const double DefaultRebuildWindow = 13.0;
    private double _rebuildWindow = DefaultRebuildWindow;

    /// <summary>[T78] How far back a seek's rebuild reaches for recorded CHAT (the host sets it from
    /// <c>con_chattime</c>, 30 s by default): a chat line stays on screen that long, so the notification window is too
    /// short for the "same picture after seek" rule. 0 (con_chattime's "forever") is capped at
    /// <see cref="MaxChatRebuildSeconds"/>, which bounds the file scan a seek does. Independent of notification
    /// lifetime, except that a disabled rebuild window (0) disables this too.</summary>
    public double ChatRebuildSeconds
    {
        get => _chatRebuildWindow;
        set => _chatRebuildWindow = !double.IsFinite(value) ? _chatRebuildWindow
            : value <= 0.0 ? MaxChatRebuildSeconds
            : Math.Min(value, MaxChatRebuildSeconds);
    }
    private double _chatRebuildWindow = 30.0;

    /// <summary>[T78] The longest chat rebuild (and so the longest stretch a seek reads back through the file).</summary>
    public const double MaxChatRebuildSeconds = 120.0;

    /// <summary>[T76] Queue a <see cref="ReplayDiscontinuityWire"/> marker into <see cref="DrainEvents"/> on every
    /// discontinuity (default on: that is how a viewer learns to clear and rebuild). Off for hosts with no viewers.</summary>
    public bool DiscontinuityMarkers { get; set; } = true;

    /// <summary>[T78] Restart the looping sounds active at the new playhead as part of each rebuilding discontinuity
    /// (spec §7): one SoundBundle of loop records rides the marker's rebuild list. Default on.</summary>
    public bool RebuildLoops { get; set; } = true;

    /// <summary>[T78] The demo's timeline markers (kills, flag events, round edges, user bookmarks). Empty for v2.</summary>
    public IReadOnlyList<DemoMarker> Markers => _reader.Markers;

    /// <summary>[T78] The asset manifest trailer, or null (v2 / crash-truncated).</summary>
    public DemoAssetManifest? Assets => _reader.Assets;

    /// <summary>[T78] The demo-seconds position of a marker (its tick on the playhead's clock).</summary>
    public double MarkerSeconds(in DemoMarker marker)
        => marker.DemoSeconds(_reader.Header.TickRate, _origin, DurationSeconds);

    /// <inheritdoc />
    public event Action<ReplayDiscontinuity>? Discontinuity;

    /// <inheritdoc />
    public int DiscontinuityGeneration => Volatile.Read(ref _generation);

    /// <inheritdoc />
    public double Time => _playhead;

    /// <inheritdoc />
    public double Duration => DurationSeconds;

    /// <inheritdoc />
    public double TickSeconds => _tickPeriod;

    /// <inheritdoc />
    float IReplayTimeline.Speed => _speed;

    /// <summary>Playhead frozen (recorded entities hold still; the live snapshot stream keeps flowing). Pausing
    /// during a smooth rewind settles it ([T76]: a <see cref="ReplayDiscontinuityKind.RewindSettle"/>).</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            lock (_sync)
            {
                _paused = value;
                if (value)
                    SettleRewind();
            }
            RaisePending();
        }
    }

    /// <summary>Playhead rate multiplier: magnitude clamped to [<see cref="MinSpeed"/>, <see cref="MaxSpeed"/>];
    /// negative = smooth rewind. Use <see cref="Paused"/> to stop, not 0. NaN is ignored. Going from negative to
    /// positive settles a rewind in progress ([T76]). Does not touch <see cref="Paused"/>; <see cref="SetSpeed"/>
    /// is the "play at this rate" verb.</summary>
    public float Speed
    {
        get => _speed;
        set
        {
            if (float.IsNaN(value))
                return; // a typo'd `demo_speed nan` must not poison the playhead (Math.Sign throws on NaN)
            lock (_sync)
            {
                _speed = value < 0f ? -Math.Clamp(-value, MinSpeed, MaxSpeed) : Math.Clamp(value, MinSpeed, MaxSpeed);
                if (_speed > 0f)
                    SettleRewind();
            }
            RaisePending();
        }
    }

    /// <summary>[T76] <see cref="IReplayTimeline.SetSpeed"/>: 0 pauses (keeping the rate), any other finite value sets
    /// the rate AND unpauses — <c>demo_speed 1</c> means "play at 1×" whether or not playback was paused, which is
    /// what a key bound to <c>demo_speed -1</c> (rewind) needs to do from a paused frame.</summary>
    public void SetSpeed(float speed)
    {
        if (float.IsNaN(speed))
            return;
        if (speed == 0f)
        {
            Paused = true;
            return;
        }
        lock (_sync)
        {
            _speed = speed < 0f ? -Math.Clamp(-speed, MinSpeed, MaxSpeed) : Math.Clamp(speed, MinSpeed, MaxSpeed);
            if (_speed > 0f)
                SettleRewind();
            _paused = false;
        }
        RaisePending();
    }

    /// <summary>The playhead reached the end of the recording (it holds on the final state; seek back to resume).</summary>
    public bool EndReached { get; private set; }

    /// <summary>
    /// [T76] The rate the CLIENT's visual clocks (particles, gibs, casings, animators — <c>ClientRenderTime.Scale</c>)
    /// should run at so they follow the playhead: 0 while paused or held at the end, the speed in forward play,
    /// and 0 during rewind. Rewind freezes rather than reverses: particles and decals cannot run backwards, and
    /// legs cycling forward while the body slides backward (the "moonwalk") is the more surprising picture.
    /// </summary>
    public float VisualTimeScale
    {
        get
        {
            if (_paused || _speed < 0f || EndReached)
                return 0f;
            return _speed;
        }
    }

    /// <summary>
    /// [T78] The rate a viewer's looping-sound keepalive clocks (ClientWorld's 0.5 s auto-stop) should age at. A loop
    /// stays alive only while its recorded keepalives keep arriving, and those arrive at the playhead's pace: none while
    /// paused, twice as often at 2×. Aging the keepalive on real time instead would stop every loop a seek's rebuild
    /// just restarted half a second into a pause. So: 0 while paused or rewinding (the loops a pause or seek left
    /// playing hold; a rewind's own markers clear and rebuild them), the speed in forward play, and 1 at the end of the
    /// recording, where no keepalive will ever come again and the loops should lapse as they would live.
    /// </summary>
    public float LoopKeepaliveScale
    {
        get
        {
            if (EndReached)
                return 1f;
            if (_paused || _speed < 0f)
                return 0f;
            return _speed;
        }
    }

    /// <summary>Recorded event packets whose timestamps the playhead crossed since the last drain (test/diagnostic
    /// view; the server uses <see cref="DrainEvents"/>). Cleared by <see cref="ClearPendingEvents"/>.</summary>
    public IReadOnlyList<DemoEventPacket> PendingEvents
    {
        get
        {
            lock (_sync)
            {
                EncodeDeferredMarker();
                return _pendingEvents;
            }
        }
    }

    public void ClearPendingEvents()
    {
        lock (_sync)
        {
            _pendingEvents.Clear();
            _hasDeferredMarker = false;
        }
    }

    /// <inheritdoc />
    public void DrainEvents(List<DemoEventPacket> into)
    {
        lock (_sync)
        {
            EncodeDeferredMarker();
            into.AddRange(_pendingEvents);
            _pendingEvents.Clear();
        }
    }

    /// <summary>
    /// Advance the playhead by <paramref name="realDelta"/> × <see cref="Speed"/> (no-op while paused, or for a
    /// non-positive / non-finite delta), applying every recorded frame the playhead crossed: entity frames update
    /// the current set, event frames queue for re-broadcast. Call once per host frame BEFORE the replay server's
    /// tick so the injected set is fresh.
    /// </summary>
    public void Advance(double realDelta)
    {
        lock (_sync)
            AdvanceLocked(realDelta);
        RaisePending();
    }

    /// <summary>
    /// [T65] Play FORWARD to the absolute playhead <paramref name="seconds"/> (clamped to the length), exactly as
    /// <see cref="Advance"/> would at speed 1: crossed entity frames apply, crossed events queue. The video capture
    /// steps the playhead by exact frames (<c>CaptureDrivePlan</c>), and <c>Advance(target − Time)</c> can miss the
    /// target by an ulp (<c>a + (b − a) ≠ b</c> in floating point); this lands on it. No-op while paused, during a
    /// rewind, at the end, or for a target at or before the playhead (it never moves backward: that is a seek).
    /// </summary>
    public void AdvanceTo(double seconds) => AdvanceForwardTo(seconds, live: false);

    /// <summary>Only for the shared relay playhead: another poll may have appended state or events at
    /// the current stamp, even at the end. Drain from the cursor without seeking or repeating events.</summary>
    internal void AdvanceLiveTo(double seconds) => AdvanceForwardTo(seconds, live: true);

    private void AdvanceForwardTo(double seconds, bool live)
    {
        lock (_sync)
        {
            RefreshEndReached();
            if (_paused || _speed < 0f || !double.IsFinite(seconds) || seconds < _playhead
                || (!live && (EndReached || seconds == _playhead)))
                return;
            _playhead = Math.Min(seconds, DurationSeconds);
            ApplyForwardTo(_origin + _playhead + _epsilon, emitEvents: true, track: _fold);
            if (_playhead >= DurationSeconds)
                EndReached = true;
        }
        RaisePending();
    }

    private void AdvanceLocked(double realDelta)
    {
        if (_paused || !double.IsFinite(realDelta) || realDelta <= 0.0)
            return;

        // Smooth rewind (§3): a decreasing playhead can't be reached by the forward-only cursor, so each step
        // re-derives the state seek-style (keyframe at-or-before the target, deltas re-applied forward) — but
        // WITHOUT the blanket Teleported stamp: successive rewound frames are small per-tick deltas the client
        // should interpolate backward through. What the step crossed IS folded (a respawn in the crossed span
        // still snaps). Crossed events are skipped (they belong to forward time).
        if (_speed < 0f)
        {
            if (_playhead <= MinPlayhead)
            {
                HoldAtStart();
                return;
            }
            double from = _currentTime;
            double fromSeconds = _playhead;
            if (RebuildAt(Math.Max(MinPlayhead, _playhead + realDelta * _speed), teleport: false))
            {
                FoldCrossedSpan(from);
                if (!_rewinding)
                {
                    // [T76] Clear "future" transients once, when the reverse motion begins (queued AFTER the
                    // rebuild so its event-queue reset cannot drop it).
                    _rewinding = true;
                    Emit(ReplayDiscontinuityKind.RewindStart, fromSeconds);
                }
                if (_playhead <= MinPlayhead)
                    HoldAtStart();
            }
            return;
        }

        RefreshEndReached();
        if (EndReached)
            return;
        _playhead = Math.Min(_playhead + realDelta * _speed, DurationSeconds);
        ApplyForwardTo(_origin + _playhead + _epsilon, emitEvents: true, track: _fold);
        if (_playhead >= DurationSeconds)
            EndReached = true;
    }

    /// <summary>[T76] Rewind reached the start: hold there PAUSED with the rate flipped to forward, and settle. The
    /// old behaviour left the speed negative, so the bar kept showing "◀1×" over a frozen frame and it took two
    /// presses of pause (pause, then resume-forward) to play again; now one resume plays forward.</summary>
    private void HoldAtStart()
    {
        _paused = true;
        if (_speed < 0f)
            _speed = -_speed;
        SettleRewind();
    }

    /// <summary>End a smooth rewind in progress: the playhead has come to rest, so rebuild presentation for it.</summary>
    private void SettleRewind()
    {
        if (!_rewinding)
            return;
        _rewinding = false;
        Emit(ReplayDiscontinuityKind.RewindSettle, _playhead);
    }

    /// <summary>
    /// Instant seek (T63 acceptance): clamp to [0, duration], jump to the nearest keyframe AT OR BEFORE the
    /// target and re-apply the delta frames forward to the target timestamp. Crossed events are NOT re-fired
    /// (they belong to the skipped-over time), and the next injected set is flagged Teleported so every client
    /// snaps across the discontinuity instead of interpolating. Returns false (playhead untouched) for a
    /// non-finite target or a missing or incomplete anchor keyframe.
    /// </summary>
    public bool Seek(double seconds)
    {
        if (!double.IsFinite(seconds))
            return false; // `demo_seek nan` used to freeze the playhead at NaN for good
        bool ok;
        lock (_sync)
        {
            double from = _playhead;
            ok = RebuildAt(seconds, teleport: true);
            if (ok)
            {
                _rewinding = false; // a seek supersedes a rewind in progress (its own marker rebuilds)
                Emit(ReplayDiscontinuityKind.Seek, from);
            }
        }
        RaisePending();
        return ok;
    }

    /// <summary>
    /// [T76] <see cref="IReplayTimeline.Step"/>: pause, then move <paramref name="ticks"/> recorded ticks from the
    /// nearest tick boundary, so repeated steps land exactly on recorded frames whatever sub-tick phase playback
    /// stopped at. A forward step plays through like forward play (crossed events fire, discontinuities fold);
    /// a backward step is a rebuild like a seek (everything snaps, the camera cuts, presentation is rebuilt).
    /// </summary>
    public bool Step(int ticks)
    {
        bool moved = false;
        lock (_sync)
        {
            _paused = true;
            SettleRewind();
            if (ticks != 0 && _primed)
            {
                // The recorded stamp is exact. Ordinary playback's float tolerance can cover an
                // entire following tick after a rate change, including its keyframe and events.
                float stamp = StepTarget(ticks);
                double target = stamp == _reader.LastServerTime ? DurationSeconds : Math.Min(stamp - _origin, DurationSeconds);
                double from = _playhead;
                double fromFrame = _currentTime;
                if (ticks > 0 && target > from)
                {
                    _playhead = target;
                    ApplyForwardTo(stamp, emitEvents: true, track: _fold);
                    EndReached = _playhead >= DurationSeconds;
                    moved = true;
                }
                else if (ticks < 0 && target < from && RebuildAt(target, teleport: true, exactStamp: stamp))
                {
                    FoldCrossedSpan(fromFrame);
                    Emit(ReplayDiscontinuityKind.Step, from);
                    moved = true;
                }
            }
        }
        RaisePending();
        return moved;
    }

    // The header's tick rate does not describe hitches, dropped relay frames, or older demos recorded
    // at a different rate. Count actual entity frames, starting at the nearer of the two around the head.
    private float StepTarget(int ticks)
    {
        float current = (float)_currentTime;
        long cursor = _cursor;
        bool haveNext = NextSnapshot(ref cursor, out float next);
        bool nearerNext = haveNext && next - (_origin + _playhead) < _origin + _playhead - current;
        if (ticks > 0)
        {
            long remaining = (long)ticks + (nearerNext ? 1 : 0);
            while (haveNext)
            {
                current = next;
                if (--remaining == 0)
                    break;
                haveNext = NextSnapshot(ref cursor, out next);
            }
            return current;
        }

        // Frames have no back pointers. Count backwards a keyframe interval at a time, then walk
        // just the target interval forward again. No per-tick table or allocation proportional to ticks.
        long back = -(long)ticks - (nearerNext ? 1 : 0);
        while (back > 0)
        {
            if (!_reader.TryFindKeyframeAtOrBefore(MathF.BitDecrement(current), out var key)
                || key.ServerTime >= current)
                return _reader.EarliestServerTime;
            cursor = key.Offset;
            long count = 0;
            while (NextSnapshot(ref cursor, out float time) && time < current)
                count++;
            if (count >= back)
            {
                cursor = key.Offset;
                for (long i = 0; i <= count - back; i++)
                    if (!NextSnapshot(ref cursor, out current))
                        return _reader.EarliestServerTime;
                break;
            }
            back -= count;
            current = key.ServerTime;
        }
        return current;
    }

    private bool NextSnapshot(ref long cursor, out float time)
    {
        while (_reader.TryPeekFrameHead(cursor, out DemoFrameType type, out _, out time, out long next))
        {
            cursor = next;
            if (type is DemoFrameType.Keyframe or DemoFrameType.Snapshot)
                return true;
        }
        return false;
    }

    /// <summary>Reposition the playhead to an arbitrary time by rebuilding the state from the keyframe
    /// at-or-before it — the shared engine under <see cref="Seek"/> (teleport: clients snap) and smooth
    /// rewind (no teleport: clients interpolate the backward motion). Commit only after decoding the
    /// replacement anchor, so a corrupt keyframe leaves the old state, cursor and event queue intact.</summary>
    private bool RebuildAt(double seconds, bool teleport, float? exactStamp = null)
    {
        double clamped = Math.Clamp(seconds, MinPlayhead, Math.Max(MinPlayhead, DurationSeconds));
        double through = exactStamp ?? (_origin + clamped + _epsilon);
        if (!_reader.TryFindKeyframeAtOrBefore((float)through, out DemoFormat.KeyframeIndexEntry key)
            || !TryApplyAnchor(key.Offset))
            return false;

        _playhead = clamped;
        // [T78] The keyframe re-emits every sticky block and a full view-angle set right behind it, so both rebuild
        // from here. Remember the old blocks so an unchanged one keeps its version (no needless scoreboard resend).
        BeginKeyframe();
        _viewAngles.Clear();
        // Recorded events queued before the jump belong to skipped time; discontinuity markers are kept — a viewer
        // that has not drained the RewindStart marker yet must still get it on the next rewind step.
        _pendingEvents.RemoveAll(static e => !IsMarker(e));
        ApplyForwardTo(through, emitEvents: false, track: null);
        _teleportNextCopy |= teleport;
        _rebuiltSinceCopy = true;
        _nextComputedFor = -1;
        EndReached = _playhead >= DurationSeconds;
        return true;
    }

    // A keyframe is a complete sticky-state set, including after an uplink interruption. A player
    // may have left without a tombstone: only the keys re-emitted behind this anchor still exist.
    // Keep the former set just for version comparison, as on a seek.
    private void BeginKeyframe()
    {
        (_statesBefore, _states) = (_states, _statesBefore);
        _states.Clear();
    }

    // File payloads borrow the reader's scratch buffer until the next read. The live buffer already
    // supplies immutable arrays. Neither may be patched in place or retained as an outgoing packet.
    private bool TryReadPayload(long offset, long next, out ReadOnlySpan<byte> payload)
    {
        if (_reader is DemoFormat.Reader file)
            return file.TryReadPayload(offset, next, out payload);
        bool ok = _reader.ReadFrameAt(ref offset, out DemoFrame frame);
        payload = frame.Payload;
        return ok;
    }

    private bool TryApplyAnchor(long offset)
    {
        if (!_reader.TryPeekFrameHead(offset, out DemoFrameType type, out _, out float time, out long next)
            || type != DemoFrameType.Keyframe)
            return false;

        bool cache = _reader is DemoFormat.Reader;
        if (!cache || offset != _anchorOffset)
        {
            _anchorOffset = -1;
            if (!TryReadPayload(offset, next, out var payload)
                || !DemoFormat.TryDecodeKeyframe(payload, _anchorEntities))
                return false;
        }
        if (cache)
        {
            _anchorOffset = offset;
            _current.Clear();
            foreach (var kv in _anchorEntities)
                _current[kv.Key] = kv.Value;
        }
        else
        {
            // A live source cannot reuse an anchor by offset. Take the decoded set directly.
            (_current, _anchorEntities) = (_anchorEntities, _current);
        }
        _primed = true;
        _cursor = next;
        _currentTime = time;
        _copiedSinceApply = false;
        return true;
    }

    /// <summary>Apply frames through the inclusive recorded-time cutoff, folding discontinuities
    /// into <paramref name="track"/> when given. Only ordinary playback adds clock tolerance.</summary>
    private void ApplyForwardTo(double through, bool emitEvents, ISet<int>? track)
    {
        if (!_primed && !TryApplyAnchor(_cursor))
            return;
        while (_reader.TryPeekFrameHead(_cursor, out DemoFrameType type, out _, out float frameTime, out long next)
            && frameTime <= through)
        {
            switch (type)
            {
                case DemoFrameType.Keyframe:
                case DemoFrameType.Snapshot:
                    if (!TryReadPayload(_cursor, next, out var entities))
                        return;
                    if (type == DemoFrameType.Keyframe)
                        BeginKeyframe();
                    ApplyEntityFrame(type, entities, _current, track);
                    _currentTime = frameTime;
                    _copiedSinceApply = false;
                    break;
                case DemoFrameType.Event when emitEvents:
                    if (!TryReadPayload(_cursor, next, out var packet))
                        return;
                    QueueEvent(packet);
                    break;
                case DemoFrameType.State:
                    if (_cachedStates.TryGetValue(_cursor, out var cached))
                        SetState(cached.Channel, cached.Block);
                    else if (TryReadPayload(_cursor, next, out var state))
                        ApplyState(state, cache: !emitEvents && _reader is DemoFormat.Reader);
                    else
                        return;
                    break;
                case DemoFrameType.ViewAngles:
                    if (!TryReadPayload(_cursor, next, out var angles))
                        return;
                    DemoFormat.ApplyViewAngles(angles, _viewAngles);
                    break;
            }
            _cursor = next;
        }
        _statesBefore.Clear();
    }

    /// <summary>[T78] Take one recorded state block. The scoreboard's player ids are remapped here, once, into the
    /// replay id space. A block whose bytes did not change keeps its version, including across a rebuild (the
    /// pre-rebuild blocks sit in <see cref="_statesBefore"/> until the rebuild finishes).</summary>
    private void ApplyState(ReadOnlySpan<byte> payload, bool cache)
    {
        if (payload.IsEmpty || payload[0] == 0)
            return;
        var channel = (DemoStateChannel)payload[0];
        // [T78 recorder gaps] A channel this build does not know comes from a newer recorder: skip it (the format's
        // additive rule), and say so once rather than calling the file malformed.
        if (channel > DemoStateChannel.OnslaughtDestruction)
        {
            if (_malformedStateLogged.Add(channel))
                Log?.Invoke($"[DemoPlayback] skipping recorded state channel {(byte)channel} (a newer build's; this one does not show it)");
            return;
        }
        // An untrusted file's block goes to every viewer (spliced into snapshots, or sent as a packet): drop anything
        // that is not exactly its channel's structure, and the previous block stands.
        if (!DemoStateIndex.IsWellFormed(channel, payload[1..]))
        {
            if (_malformedStateLogged.Add(channel))
                Log?.Invoke($"[DemoPlayback] dropping a malformed recorded {channel} block ({payload.Length - 1} bytes)");
            return;
        }
        byte[] block = payload[1..].ToArray();
        if (channel == DemoStateChannel.Scoreboard)
            DemoStateIndex.RemapScoreboardIds(block, RemapEventEntityId);
        else if (channel == DemoStateChannel.GametypeStatus)
            DemoLiveState.RemapGametypeStatusIds(block, RemapEventEntityId);
        const int MaxCachedBytes = 1024 * 1024;
        if (cache && block.Length <= MaxCachedBytes)
        {
            if (_cachedStates.Count >= 4096 || _cachedStateBytes + block.Length > MaxCachedBytes)
            {
                _cachedStates.Clear();
                _cachedStateBytes = 0;
            }
            _cachedStates[_cursor] = (channel, block);
            _cachedStateBytes += block.Length;
        }
        SetState(channel, block);
    }

    private void SetState(DemoStateChannel channel, byte[] block)
    {
        var key = (channel, DemoLiveState.KeyOf(channel, block));
        if (DemoLiveState.IsTombstone(channel, block))
        {
            _states.Remove(key); // that player left; their HUD goes with them
            return;
        }
        if (_states.TryGetValue(key, out (byte[] Block, int Version) have) && have.Block.AsSpan().SequenceEqual(block))
            return;
        if (_statesBefore.TryGetValue(key, out (byte[] Block, int Version) before) && before.Block.AsSpan().SequenceEqual(block))
        {
            _states[key] = before;
            return;
        }
        _states[key] = (block, ++_stateVersion);
    }

    /// <inheritdoc />
    public bool TryGetState(DemoStateChannel channel, out byte[] block, out int version)
        => TryGetKeyed(channel, 0, out block, out version);

    /// <inheritdoc />
    public bool TryGetPlayerState(DemoStateChannel channel, int replayId, out byte[] block, out int version)
    {
        int recorded = replayId - DemoFormat.ReplayPlayerIdOffset;
        if (!DemoLiveState.IsKeyed(channel) || recorded <= 0 || replayId >= DemoFormat.LiveEntityIdBase)
        {
            block = Array.Empty<byte>();
            version = 0;
            return false;
        }
        return TryGetKeyed(channel, recorded, out block, out version);
    }

    /// <inheritdoc />
    public void CollectPlayerStateIds(DemoStateChannel channel, List<int> into)
    {
        lock (_sync)
            foreach (KeyValuePair<(DemoStateChannel Channel, int Key), (byte[] Block, int Version)> kv in _states)
                if (kv.Key.Channel == channel && kv.Key.Key != 0)
                    into.Add(RemapId(kv.Key.Key));
        into.Sort();
    }

    /// <inheritdoc />
    public double ReplayClockOffset
    {
        get
        {
            lock (_sync)
                return _haveTimeOffset ? _timeOffset : 0.0;
        }
    }

    private bool TryGetKeyed(DemoStateChannel channel, int key, out byte[] block, out int version)
    {
        lock (_sync)
        {
            if (_states.TryGetValue((channel, key), out (byte[] Block, int Version) s))
            {
                block = s.Block;
                version = s.Version;
                return true;
            }
        }
        block = Array.Empty<byte>();
        version = 0;
        return false;
    }

    /// <inheritdoc />
    public byte[]? RebasedMatchState()
    {
        lock (_sync)
        {
            if (!_states.TryGetValue((DemoStateChannel.MatchState, 0), out (byte[] Block, int Version) s))
                return null;
            // The sticky entity offset can lag by a tick, enough to show a different whole
            // second after a seek. Use the exact instant sampled for this snapshot instead.
            ClockSample sample = _clockHistoryCount == 0 ? default : ClockHistoryAt(_clockHistoryCount - 1);
            double offset = _clockHistoryCount == 0 ? 0.0 : sample.Stamp - (_origin + sample.Seconds);
            return DemoStateIndex.RebaseMatchState(s.Block, offset);
        }
    }

    /// <inheritdoc />
    public bool MatchClockFrozen => VisualTimeScale == 0f;

    /// <summary>
    /// [T78] The recorded VIEW angles (pitch, yaw) of the player the replay shows as <paramref name="replayId"/>, at
    /// the playhead, blended toward the next tick like the entity origins. False for non-players and for v2 demos
    /// (which never recorded them). Exposed to the camera core as <c>EntityPose.ViewAngles</c>.
    /// </summary>
    public bool TryGetViewAngles(int replayId, out Vector3 angles)
    {
        angles = default;
        int recorded = replayId - DemoFormat.ReplayPlayerIdOffset;
        if (recorded <= 0 || replayId >= DemoFormat.LiveEntityIdBase)
            return false;
        lock (_sync)
        {
            if (!_viewAngles.TryGetValue(recorded, out angles))
                return false;
            double target = _origin + _playhead;
            if (!Interpolate || target <= _currentTime + _epsilon)
                return true;
            EnsureNext();
            if (!_nextValid || !_nextViewValid || _nextTime <= _currentTime
                || !_nextViewAngles.TryGetValue(recorded, out Vector3 next))
                return true;
            float f = (float)Math.Clamp((target - _currentTime) / (_nextTime - _currentTime), 0.0, 1.0);
            angles = new Vector3(LerpAngle(angles.X, next.X, f), LerpAngle(angles.Y, next.Y, f), 0f);
            return true;
        }
    }

    /// <summary>
    /// [T78] The recorded view angles of <paramref name="replayId"/> at <paramref name="replayTime"/> on the REPLAY
    /// WORLD's clock — the snapshot clock the client interpolates the drawn bodies on (<c>ClientNet.RemoteRenderTime</c>).
    /// The camera core samples a subject's body pose and its view angles at one time (IInterpolatedEntitySource), and
    /// the body the client draws runs about one snapshot behind the playhead (further at 4×, and still on the old
    /// instant for a snapshot after a seek), so the playhead's angles would lead it. Every <see cref="CopyEntities"/>
    /// keeps the angles it sampled under the snapshot's own stamp; this reads that history the way the client reads its
    /// snapshot buffer: blended between the two stamps around <paramref name="replayTime"/>, held across a seek or
    /// teleport (a cut sample is snapped to, never blended toward), clamped at both ends. With no history yet (no
    /// snapshot built, e.g. a tool or a test driving the playback directly) it answers at the playhead.
    /// </summary>
    public bool TryGetViewAngles(int replayId, float replayTime, out Vector3 angles)
    {
        angles = default;
        int recorded = replayId - DemoFormat.ReplayPlayerIdOffset;
        if (recorded <= 0 || replayId >= DemoFormat.LiveEntityIdBase)
            return false;
        lock (_sync)
        {
            if (_viewHistoryCount == 0 || !float.IsFinite(replayTime))
                return TryGetViewAngles(replayId, out angles);
            // Newest first: the render clock sits a snapshot or two behind the newest stamp.
            int newer = -1;
            for (int n = _viewHistoryCount - 1; n >= 0; n--)
            {
                ViewSample s = ViewHistoryAt(n);
                if (s.Time <= replayTime)
                {
                    bool have = s.Angles.TryGetValue(recorded, out angles);
                    if (newer < 0)
                        return have;
                    ViewSample next = ViewHistoryAt(newer);
                    if (next.Cut || !next.Angles.TryGetValue(recorded, out Vector3 b) || next.Time <= s.Time)
                        return have;
                    if (!have)
                        return false;
                    float f = Math.Clamp((replayTime - s.Time) / (next.Time - s.Time), 0f, 1f);
                    angles = new Vector3(LerpAngle(angles.X, b.X, f), LerpAngle(angles.Y, b.Y, f), 0f);
                    return true;
                }
                newer = n;
            }
            return ViewHistoryAt(0).Angles.TryGetValue(recorded, out angles); // older than the history: its oldest
        }
    }

    /// <summary>
    /// [T75] The demo time (seconds from the first frame, the playhead's clock) of what a viewer draws at
    /// <paramref name="replayTime"/> on the REPLAY WORLD's clock (<c>ClientNet.RemoteRenderTime</c>, the camera host's
    /// clock). Every <see cref="CopyEntities"/> keeps the instant it sampled under its snapshot stamp, and this reads
    /// that history like <see cref="TryGetViewAngles(int, float, out Vector3)"/> does: blended between the two stamps
    /// around the time, held across a seek (never blended into a cut), clamped at both ends. A camera path is
    /// authored in demo time, and the bodies on screen trail the playhead by a snapshot (more at 4×, and the old
    /// instant for a snapshot after a seek), so evaluating a path at the playhead would lead its subjects; this is
    /// the instant they are actually drawn at. Paused, every stamp maps to the same instant, so the camera holds
    /// still. With no history yet it answers the playhead.
    /// </summary>
    public double DemoSecondsAtReplayTime(float replayTime)
    {
        lock (_sync)
        {
            if (_clockHistoryCount == 0 || !float.IsFinite(replayTime))
                return _playhead;
            int newer = -1;
            for (int n = _clockHistoryCount - 1; n >= 0; n--)
            {
                ClockSample s = ClockHistoryAt(n);
                if (s.Stamp <= replayTime)
                {
                    if (newer < 0)
                        return s.Seconds;
                    ClockSample next = ClockHistoryAt(newer);
                    if (next.Cut || next.Stamp <= s.Stamp)
                        return s.Seconds;
                    double f = Math.Clamp((replayTime - s.Stamp) / (double)(next.Stamp - s.Stamp), 0.0, 1.0);
                    return s.Seconds + f * (next.Seconds - s.Seconds);
                }
                newer = n;
            }
            return ClockHistoryAt(0).Seconds;
        }
    }

    /// <summary>[T75] One snapshot's stamp on the replay world's clock and the demo time it was sampled at.</summary>
    private readonly record struct ClockSample(float Stamp, double Seconds, bool Cut);

    private const int ClockHistoryCapacity = 128;
    private readonly ClockSample[] _clockHistory = new ClockSample[ClockHistoryCapacity];
    private int _clockHistoryStart, _clockHistoryCount;

    private ClockSample ClockHistoryAt(int n) => _clockHistory[(_clockHistoryStart + n) % ClockHistoryCapacity];

    /// <summary>[T75] Keep this snapshot's sampled demo time (lock held, from <see cref="CopyEntities"/>).</summary>
    private void RecordClockSample(float replayTime, double seconds, bool cut)
    {
        if (_clockHistoryCount > 0)
        {
            float lastStamp = ClockHistoryAt(_clockHistoryCount - 1).Stamp;
            if (lastStamp > replayTime)
                _clockHistoryCount = 0;          // the replay world's clock went back (a new world): start over
            else if (lastStamp == replayTime)
                _clockHistoryCount--;            // the same stamp built twice: the newer copy wins
        }
        if (_clockHistoryCount == ClockHistoryCapacity)
        {
            _clockHistoryStart = (_clockHistoryStart + 1) % ClockHistoryCapacity;
            _clockHistoryCount--;
        }
        _clockHistory[(_clockHistoryStart + _clockHistoryCount) % ClockHistoryCapacity] = new ClockSample(replayTime, seconds, cut);
        _clockHistoryCount++;
    }

    /// <summary>[T78] One snapshot's view angles under its replay-clock stamp (recorded ids), and whether the snapshot
    /// was a cut (the first after a seek or a teleporting copy).</summary>
    private sealed class ViewSample
    {
        public float Time;
        public bool Cut;
        public readonly Dictionary<int, Vector3> Angles = new();
    }

    // About 1.8 s of 72 Hz snapshots: the render clock trails the newest stamp by one interpolation interval.
    private const int ViewHistoryCapacity = 128;
    private readonly ViewSample[] _viewHistory = new ViewSample[ViewHistoryCapacity];
    private int _viewHistoryStart, _viewHistoryCount;

    private ViewSample ViewHistoryAt(int n) => _viewHistory[(_viewHistoryStart + n) % ViewHistoryCapacity];

    /// <summary>[T78] Keep this snapshot's view angles (lock held, from <see cref="CopyEntities"/>): the angles at the
    /// sampled instant, blended by the same sub-tick <paramref name="fraction"/> the entity origins were.</summary>
    private void RecordViewSample(float replayTime, float fraction, bool cut)
    {
        if (_viewAngles.Count == 0)
        {
            _viewHistoryCount = 0; // v2, or no player yet: no history (and no stale one after a seek)
            return;
        }
        ViewSample sample;
        if (_viewHistoryCount > 0 && ViewHistoryAt(_viewHistoryCount - 1).Time >= replayTime)
        {
            if (ViewHistoryAt(_viewHistoryCount - 1).Time > replayTime)
                _viewHistoryCount = 0;           // the replay world's clock went back (a new world): start over
            else
                _viewHistoryCount--;             // the same stamp built twice: the newer copy wins
        }
        if (_viewHistoryCount == ViewHistoryCapacity)
        {
            _viewHistoryStart = (_viewHistoryStart + 1) % ViewHistoryCapacity;
            _viewHistoryCount--;
        }
        int slot = (_viewHistoryStart + _viewHistoryCount) % ViewHistoryCapacity;
        sample = _viewHistory[slot] ??= new ViewSample();
        _viewHistoryCount++;
        sample.Time = replayTime;
        sample.Cut = cut;
        sample.Angles.Clear();
        bool blend = fraction > 0f && _nextViewValid;
        foreach (KeyValuePair<int, Vector3> kv in _viewAngles)
        {
            Vector3 a = kv.Value;
            if (blend && _nextViewAngles.TryGetValue(kv.Key, out Vector3 next))
                a = new Vector3(LerpAngle(a.X, next.X, fraction), LerpAngle(a.Y, next.Y, fraction), 0f);
            sample.Angles[kv.Key] = a;
        }
    }

    /// <summary>Apply one entity frame onto <paramref name="set"/>, reporting discontinuous ids to
    /// <paramref name="track"/>. A keyframe replaces the whole set, so its discontinuities are the key-set diff.</summary>
    private void ApplyEntityFrame(DemoFrameType type, ReadOnlySpan<byte> payload, Dictionary<int, NetEntityState> set, ISet<int>? track)
    {
        if (type == DemoFrameType.Snapshot)
        {
            DemoFormat.ApplySnapshotDelta(payload, set, track);
            return;
        }
        if (track is null)
        {
            DemoFormat.DecodeKeyframe(payload, set);
            return;
        }
        _keyScratch.Clear();
        foreach (int id in set.Keys)
            _keyScratch.Add(id);
        DemoFormat.DecodeKeyframe(payload, set);
        foreach (int id in _keyScratch)
            if (!set.ContainsKey(id))
                track.Add(id);
        foreach (KeyValuePair<int, NetEntityState> kv in set)
            if (!_keyScratch.Contains(kv.Key) || (kv.Value.Flags & NetEntityFlags.Teleported) != 0)
                track.Add(kv.Key);
    }

    /// <summary>Rewind step: decode the span (new playhead, <paramref name="fromTime"/>] the step jumped back
    /// over on a scratch copy and fold its discontinuities, so rewinding across a respawn snaps instead of
    /// lerping the body across the map. The real cursor is untouched (forward play resumes from the new
    /// playhead).</summary>
    private void FoldCrossedSpan(double fromTime)
    {
        _scratch.Clear();
        foreach (KeyValuePair<int, NetEntityState> kv in _current)
            _scratch[kv.Key] = kv.Value;
        long c = _cursor;
        while (_reader.TryPeekFrameHead(c, out DemoFrameType type, out _, out float t, out long next)
               && t <= fromTime)
        {
            if (type is DemoFrameType.Keyframe or DemoFrameType.Snapshot)
            {
                if (!TryReadPayload(c, next, out var payload))
                    break;
                ApplyEntityFrame(type, payload, _scratch, _fold);
            }
            c = next;
        }
    }

    private static bool IsMarker(in DemoEventPacket e)
        => e.Data.Length > 0 && e.Data[0] == ReplayDiscontinuityWire.ControlReplayDiscontinuity;

    /// <summary>Number a discontinuity, queue its marker (with the rebuild window when the kind rebuilds), and
    /// schedule the <see cref="Discontinuity"/> event for after the lock. Call with the lock held, AFTER the rebuild
    /// that moved the playhead.</summary>
    private void Emit(ReplayDiscontinuityKind kind, double fromSeconds)
    {
        int generation = Interlocked.Increment(ref _generation);
        var d = new ReplayDiscontinuity(kind, generation, fromSeconds, _playhead);
        if (DiscontinuityMarkers)
            QueueMarker(d);
        _toRaise.Add(d);
    }

    /// <summary>
    /// [T76] Queue the viewer marker for <paramref name="d"/>, coalescing with the previous one while it is still
    /// undrained and nothing has been queued after it. A scrub-bar drag seeks every render frame but the server
    /// drains once per tick; without this each seek queued its own reliable marker with a full rebuild window
    /// (up to <see cref="ReplayDiscontinuityWire.MaxRecordBytes"/>), dozens per drag.
    ///
    /// Folding is exact for the viewer: every kind clears transients, so the earlier marker's rebuild would be
    /// wiped by the later one's clear anyway. What the merged marker keeps: the latest generation and target, the
    /// earliest "from", a rebuild window only when the LATEST kind rebuilds (computed at the drain for the final
    /// target), and a camera cut if either one cut. The one pair no single kind expresses, a seek/step followed by
    /// a rewind start, goes out as a Seek with an empty window: it clears and cuts, and rebuilds nothing.
    /// Host-side <see cref="Discontinuity"/> events are never coalesced.
    /// </summary>
    private void QueueMarker(in ReplayDiscontinuity d)
    {
        ReplayDiscontinuityKind kind = d.Kind;
        double from = d.FromSeconds;
        int last = _pendingEvents.Count - 1;
        if (_hasDeferredMarker && last >= 0 && ReferenceEquals(_pendingEvents[last].Data, DeferredMarkerSlot))
        {
            if (ReplayDiscontinuityPolicy.CutsCamera(_deferredMarker.Kind) && !ReplayDiscontinuityPolicy.CutsCamera(kind))
                kind = ReplayDiscontinuityKind.Seek;
            from = _deferredMarker.FromSeconds;
            _pendingEvents.RemoveAt(last);
        }
        else
        {
            EncodeDeferredMarker(); // recorded events follow it: it must go out on its own, in place
        }
        _deferredMarker = new ReplayDiscontinuity(kind, d.Generation, from, d.ToSeconds);
        _deferredWindowed = ReplayDiscontinuityPolicy.RebuildsPresentation(d.Kind);
        _hasDeferredMarker = true;
        _pendingEvents.Add(new DemoEventPacket(DeferredMarkerSlot, reliable: true));
    }

    /// <summary>Encode the deferred marker into its placeholder slot (lock held). The rebuild window is collected
    /// here, once, for the marker's final target.</summary>
    private void EncodeDeferredMarker()
    {
        if (!_hasDeferredMarker)
            return;
        _hasDeferredMarker = false;
        int slot = _pendingEvents.FindLastIndex(static e => ReferenceEquals(e.Data, DeferredMarkerSlot));
        if (slot < 0)
            return;
        _rebuildScratch.Clear();
        if (_deferredWindowed)
            CollectRebuild(_origin + _deferredMarker.ToSeconds, exact: _deferredMarker.Kind == ReplayDiscontinuityKind.Step);
        _pendingEvents[slot] = new DemoEventPacket(ReplayDiscontinuityWire.Encode(_deferredMarker, _rebuildScratch), reliable: true);
        _rebuildScratch.Clear();
    }

    private void CollectRebuild(double targetTime, bool exact)
    {
        double through = exact ? targetTime : targetTime + _epsilon;
        CollectRebuildWindow(targetTime, through, _rebuildScratch);
        // [T78] Then the loops active at the target, newest-last so the marker's size cap never drops them.
        if (RebuildLoops && CollectLoopRebuild(targetTime, through) is { } loops)
            _rebuildScratch.Add(new ReplayRebuildRecord(0f, loops));
    }

    /// <summary>
    /// The notification packets (ReliableBundle: kill feed, centerprints, announcements) recorded in
    /// (target − <see cref="RebuildWindowSeconds"/>, target], and the recorded chat in
    /// (target − <see cref="ChatRebuildSeconds"/>, target] (a chat line outlives a kill-feed line on screen), oldest
    /// first, each with its age at the target — exactly
    /// the notifications linear playback would have delivered over that span. Effect and sound bundles are left out:
    /// they are the transients a seek clears, and re-firing them is what §7 forbids. Reads the file directly from the
    /// keyframe before the window; the live cursor and entity state are untouched.
    /// </summary>
    private void CollectRebuildWindow(double targetTime, double through, List<ReplayRebuildRecord> into)
    {
        if (_rebuildWindow <= 0.0)
            return;
        // Never reach back to the priming frame: playback applies the first frame with events suppressed (it is
        // the state the replay boots into, before any viewer is connected), so linear play never delivers events
        // stamped on it and a rebuild must not invent them.
        double windowStart = Math.Max(targetTime - _rebuildWindow, _origin);
        double chatStart = Math.Max(targetTime - _chatRebuildWindow, _origin);
        double scanStart = Math.Min(windowStart, chatStart);
        long c = _reader.TryFindKeyframeAtOrBefore((float)scanStart, out DemoFormat.KeyframeIndexEntry key)
            ? key.Offset
            : _reader.FirstFrameOffset;
        while (true)
        {
            if (_reader is DemoFormat.Reader file)
                c = file.SkipToRebuildEvent(c, through);
            if (!_reader.TryPeekFrameHead(c, out DemoFrameType type, out _, out float t, out long next)
                || t > through)
                break;
            long offset = c;
            c = next;
            if (type != DemoFrameType.Event || t <= scanStart)
                continue;
            if (!TryReadPayload(offset, next, out var payload))
                break;
            if (payload.Length < 2)
                continue;
            DemoEventKind kind = DemoEventIndex.Classify(payload[1..]);
            // [T78] Chat rides the rebuild beside the notifications, over its own longer window: a line said 20 s
            // before the target is on screen 20 s into its con_chattime after the seek, as on first playback.
            if (kind == DemoEventKind.ChatPrint ? t <= chatStart
                : kind != DemoEventKind.ReliableBundle || t <= windowStart)
                continue;
            byte[] packet = payload[1..].ToArray();
            DemoEventIndex.RemapEntityIds(packet, RemapEventEntityId); // none today; keeps future types honest
            DemoEventIndex.RetagChat(packet);
            into.Add(new ReplayRebuildRecord((float)Math.Max(0.0, targetTime - t), packet));
        }
    }

    /// <summary>
    /// [T78] The loops active at recorded time <paramref name="targetTime"/> as one SoundBundle of loop records in the
    /// replay id space, or null. From the v3 loop-sound index when the file has one; otherwise (v2, crash-truncated)
    /// by folding the sound records of the keepalive window, which gives the same set (see <see cref="DemoLoopIndex"/>).
    /// </summary>
    private byte[]? CollectLoopRebuild(double targetTime, double through)
    {
        _loopScratch.Clear();
        if (_reader.LoopIndex is { } index)
            index.ActiveAt(targetTime, _loopScratch);
        else
            DemoLoopIndex.Fold(LoopWindow(targetTime, through), targetTime, _loopScratch);
        byte[]? packet = DemoEventIndex.EncodeLoopBundle(_loopScratch, RemapEventEntityId);
        _loopScratch.Clear();
        return packet;
    }

    /// <summary>The sound records of <c>(T − lapse, T]</c>, oldest first, read straight from the file (the live cursor
    /// is untouched). Never reaches back past the priming frame, like <see cref="CollectRebuildWindow"/>.</summary>
    private IEnumerable<(float, SoundWire)> LoopWindow(double targetTime, double through)
    {
        double windowStart = Math.Max(targetTime - DemoLoopIndex.KeepaliveLapseSeconds, _origin);
        var found = new List<(float, SoundWire)>();
        long c = _reader.TryFindKeyframeAtOrBefore((float)windowStart, out DemoFormat.KeyframeIndexEntry key)
            ? key.Offset
            : _reader.FirstFrameOffset;
        while (_reader.TryPeekFrameHead(c, out DemoFrameType type, out _, out float t, out long next))
        {
            if (t > through)
                break;
            if (type != DemoFrameType.Event || t <= windowStart)
            {
                c = next;
                continue;
            }
            if (!TryReadPayload(c, next, out var payload))
                break;
            c = next;
            _soundScratch.Clear();
            if (payload.Length > 1 && DemoEventIndex.ReadSounds(payload[1..], _soundScratch))
                foreach (SoundWire s in _soundScratch)
                    found.Add((t, s));
        }
        return found;
    }

    /// <summary>Raise the discontinuities queued under the lock, outside it (a handler may call back in).</summary>
    private void RaisePending()
    {
        ReplayDiscontinuity[] batch;
        lock (_sync)
        {
            if (_toRaise.Count == 0)
                return;
            batch = _toRaise.ToArray();
            _toRaise.Clear();
        }
        Action<ReplayDiscontinuity>? handler = Discontinuity;
        if (handler is null)
            return;
        foreach (ReplayDiscontinuity d in batch)
            handler(d);
    }

    private void QueueEvent(ReadOnlySpan<byte> payload)
    {
        (byte[] packet, bool reliable) = DemoFormat.DecodeEventFrame(payload);
        if (packet.Length == 0)
            return;
        // DecodeEventFrame hands back a fresh array, so the remap may patch it in place.
        if (DemoEventIndex.RemapEntityIds(packet, RemapEventEntityId) == DemoEventKind.Unknown
            && _unknownEventLogged.Add(packet[0]))
            Log?.Invoke($"[DemoPlayback] event packet type {packet[0]} has no decoder; replaying it with recorded entity ids");
        // [T78] Recorded chat goes out tagged as recorded, so the viewer can keep it apart from the replay session's
        // own prints (a seek clears and rebuilds the first, never the second).
        DemoEventIndex.RetagChat(packet);
        // [T78 recorder gaps] An attached-damage hit's snapshot stamp onto the replay clock (the offset of the last
        // copy: at most a tick behind the snapshot that carries this event, well inside the hit's own window).
        if (_haveTimeOffset)
            DemoEventIndex.RebaseEventTimes(packet, _timeOffset);
        _pendingEvents.Add(new DemoEventPacket(packet, reliable));
    }

    private static readonly Func<int, int> RemapEventEntityId = RemapId;

    /// <inheritdoc />
    public void CopyEntities(Dictionary<int, NetEntityState> into, float replayServerTime)
    {
        lock (_sync)
        {
            double target = _origin + _playhead;
            double fraction = 0.0;
            if (Interpolate && target > _currentTime + _epsilon)
            {
                EnsureNext();
                if (_nextValid && _nextTime > _currentTime)
                    fraction = Math.Clamp((target - _currentTime) / (_nextTime - _currentTime), 0.0, 1.0);
            }
            bool lerp = fraction > 0.0;
            double sampledAt = lerp ? _currentTime + fraction * (_nextTime - _currentTime) : _currentTime;
            UpdateTimeOffset(replayServerTime - sampledAt);
            RecordViewSample(replayServerTime, lerp ? (float)fraction : 0f, cut: _teleportNextCopy || _rebuiltSinceCopy);
            RecordClockSample(replayServerTime, sampledAt - _origin, cut: _teleportNextCopy || _rebuiltSinceCopy);

            foreach (KeyValuePair<int, NetEntityState> kv in _current)
            {
                NetEntityState s = kv.Value;
                if (lerp && _nextChanged.TryGetValue(kv.Key, out NetEntityState n) && !_nextRemoved.Contains(kv.Key)
                    && CanBlend(s, n))
                    s = Blend(s, n, (float)fraction);

                // A recorded one-tick Teleported is delivered once, not on every repeat of the same frame (slow
                // motion repeats it), or the client would snap through what should be a smooth interpolation.
                bool teleported = _teleportNextCopy || _fold.Contains(kv.Key)
                    || (!_copiedSinceApply && (s.Flags & NetEntityFlags.Teleported) != 0);
                s.Flags = teleported ? s.Flags | NetEntityFlags.Teleported : s.Flags & ~NetEntityFlags.Teleported;

                RebaseTimes(kv.Key, ref s);

                int id = RemapId(kv.Key);
                s.EntNum = id;
                if (s.Owner > 0)
                    s.Owner = RemapId(s.Owner); // owner references live in the same recorded id space
                into[id] = s;
            }
            _teleportNextCopy = false;
            _fold.Clear();
            _copiedSinceApply = true;
            _rebuiltSinceCopy = false;
        }
    }

    /// <summary>Decode the next entity frame after the cursor against <see cref="_current"/> (changed entities
    /// only). Cached per cursor position; a rebuild invalidates it.</summary>
    private void EnsureNext()
    {
        if (_nextComputedFor == _cursor)
            return;
        _nextComputedFor = _cursor;
        _nextValid = false;
        long c = _cursor;
        while (_reader.TryPeekFrameHead(c, out DemoFrameType type, out _, out float t, out long next))
        {
            if (type is DemoFrameType.Keyframe or DemoFrameType.Snapshot)
            {
                if (!TryReadPayload(c, next, out var payload))
                    return;
                if (type == DemoFrameType.Snapshot)
                {
                    DemoFormat.ReadSnapshotDelta(payload, _current, _nextChanged, _nextRemoved);
                }
                else
                {
                    DemoFormat.DecodeKeyframe(payload, _nextChanged);
                    _nextRemoved.Clear();
                }
                _nextTime = t;
                _nextValid = true;
                PeekNextViewAngles(next, t);
                return;
            }
            c = next;
        }
    }

    /// <summary>[T78] The view angles of the tick at <paramref name="tickTime"/>: its ViewAngles frame follows its
    /// entity frame (spec §5 per-tick order), so peek the frames of that tick only. A partial frame lists the players
    /// whose angles changed; the rest hold, so start from the current table.</summary>
    private void PeekNextViewAngles(long offset, float tickTime)
    {
        _nextViewValid = false;
        if (_viewAngles.Count == 0)
            return;
        while (_reader.TryPeekFrameHead(offset, out DemoFrameType type, out _, out float t, out long next) && t == tickTime)
        {
            if (type is DemoFrameType.Keyframe or DemoFrameType.Snapshot)
                return;
            if (type == DemoFrameType.ViewAngles)
            {
                if (!TryReadPayload(offset, next, out var payload))
                    return;
                _nextViewAngles.Clear();
                foreach (KeyValuePair<int, Vector3> kv in _viewAngles)
                    _nextViewAngles[kv.Key] = kv.Value;
                _nextViewValid = DemoFormat.ApplyViewAngles(payload, _nextViewAngles);
                return;
            }
            offset = next;
        }
    }

    private static bool CanBlend(in NetEntityState a, in NetEntityState b)
        => (b.Flags & NetEntityFlags.Teleported) == 0
           && a.Kind == b.Kind
           && ((a.Flags ^ b.Flags) & NetEntityFlags.SpawnParity) == 0   // a respawn between the two ticks
           && Vector3.DistanceSquared(a.Origin, b.Origin) < MaxLerpDistance * MaxLerpDistance;

    /// <summary>Blend the continuous motion fields; everything discrete (frame, model, flags, health) stays at the
    /// earlier tick until the playhead reaches the later one, exactly as forward play would show it.</summary>
    private static NetEntityState Blend(NetEntityState a, in NetEntityState b, float f)
    {
        a.Origin = Vector3.Lerp(a.Origin, b.Origin, f);
        a.Velocity = Vector3.Lerp(a.Velocity, b.Velocity, f);
        a.Angles = new Vector3(LerpAngle(a.Angles.X, b.Angles.X, f), LerpAngle(a.Angles.Y, b.Angles.Y, f),
            LerpAngle(a.Angles.Z, b.Angles.Z, f));
        return a;
    }

    /// <summary>Shortest-arc degree lerp (so 350° → 10° turns 20°, not 340°).</summary>
    public static float LerpAngle(float a, float b, float f)
    {
        float d = ((b - a) % 360f + 540f) % 360f - 180f;
        return a + d * f;
    }

    // =====================================================================================
    //  Recording clock → replay clock ([T76], plan §3.5)
    // =====================================================================================

    /// <summary>
    /// The offset from recorded server time to replay-world time is <c>replayNow − recordedNow</c>. It is
    /// "sticky": updated only when it drifts by about a tick. At 1× the playhead and the replay sim clock advance
    /// together and the offset only jitters by the sub-tick phase between them; re-deriving it every snapshot
    /// would change every rebased field (and the status-effect blob bytes) every tick for no visible gain. While
    /// paused or slowed the offset grows each tick and IS re-derived, which is what freezes or slows the phases.
    /// </summary>
    private void UpdateTimeOffset(double candidate)
    {
        if (!_haveTimeOffset || Math.Abs(candidate - _timeOffset) >= _tickPeriod * 0.99)
        {
            _timeOffset = candidate;
            _haveTimeOffset = true;
        }
    }

    /// <summary>0 means "none" in every time field (no action, no orb, never hit), so it stays 0.</summary>
    private float RebasePhase(float recorded) => recorded == 0f ? 0f : (float)(recorded + _timeOffset);

    /// <summary>
    /// Two classes of absolute-time field, rebased differently:
    /// <list type="bullet">
    ///   <item>Phase/countdown fields the client compares against its clock (<c>now − AnimActionTime</c>,
    ///   <c>OrbExpire − now</c>, <c>NadeDarknessTime − now</c>, status-effect expiries) follow the live offset,
    ///   so the phase the client computes equals the recorded phase at the playhead (frozen while paused).</item>
    ///   <item>Edge-triggered fields (<c>HitTime</c>, <c>TypeHitTime</c>, <c>KillTime</c>) are compared only for
    ///   CHANGE by <c>HitSoundLogic</c>. A moving offset would make them change every tick (a hit sound per
    ///   frame), so their output is latched: it moves only when the recorded value changes during forward play,
    ///   and holds across seeks and rewind steps (events fire forward only, spec §7 — a rewind across a frag does
    ///   not play the kill sound backwards).</item>
    /// </list>
    /// </summary>
    private void RebaseTimes(int recordedId, ref NetEntityState s)
    {
        s.AnimActionTime = RebasePhase(s.AnimActionTime);
        s.OrbExpire = RebasePhase(s.OrbExpire);
        s.NadeDarknessTime = RebasePhase(s.NadeDarknessTime);
        if (s.StatusEffects is { Length: > 0 } blob)
            s.StatusEffects = RebaseStatusBlob(recordedId, blob);

        if (s.HitTime == 0f && s.TypeHitTime == 0f && s.KillTime == 0f && !_edgeTimes.ContainsKey(recordedId))
            return;
        ref EdgeTimes e = ref CollectionsMarshal.GetValueRefOrAddDefault(_edgeTimes, recordedId, out bool existed);
        if (!existed)
        {
            e.RecHit = s.HitTime; e.OutHit = RebasePhase(s.HitTime);
            e.RecTypeHit = s.TypeHitTime; e.OutTypeHit = RebasePhase(s.TypeHitTime);
            e.RecKill = s.KillTime; e.OutKill = RebasePhase(s.KillTime);
        }
        else
        {
            LatchEdge(ref e.RecHit, ref e.OutHit, s.HitTime);
            LatchEdge(ref e.RecTypeHit, ref e.OutTypeHit, s.TypeHitTime);
            LatchEdge(ref e.RecKill, ref e.OutKill, s.KillTime);
        }
        s.HitTime = e.OutHit;
        s.TypeHitTime = e.OutTypeHit;
        s.KillTime = e.OutKill;
    }

    private void LatchEdge(ref float rec, ref float output, float recorded)
    {
        if (recorded == rec)
            return;
        rec = recorded;
        if (!_rebuiltSinceCopy)
            output = RebasePhase(recorded);
    }

    private byte[] RebaseStatusBlob(int recordedId, byte[] blob)
    {
        if (_statusBlobs.TryGetValue(recordedId, out (byte[] Source, double Offset, byte[] Rebased) cached)
            && ReferenceEquals(cached.Source, blob) && cached.Offset == _timeOffset)
            return cached.Rebased;
        byte[] rebased = RebaseStatusEffectTimes(blob, _timeOffset);
        _statusBlobs[recordedId] = (blob, _timeOffset, rebased);
        return rebased;
    }

    /// <summary>
    /// Shift every positive expiry time in a <c>StatusEffectsCatalog.Write</c> blob by <paramref name="offset"/>
    /// (≤ 0 is the port's "permanent" convention and stays). Walks the same major/minor bitmap layout as
    /// <c>StatusEffectsCatalog.Read</c>; a truncated blob is shifted as far as it decodes. Returns a copy.
    /// </summary>
    public static byte[] RebaseStatusEffectTimes(byte[] blob, double offset)
    {
        byte[] result = (byte[])blob.Clone();
        if (result.Length == 0)
            return result;
        int p = 0;
        int majorBits = result[p++];
        for (int i = 0; i < StatusEffectsCatalog.GroupsMajor; i++)
        {
            if ((majorBits & (1 << i)) == 0) continue;
            if (p >= result.Length) break;
            int minorBits = result[p++];
            for (int j = 0; j < StatusEffectsCatalog.GroupsMinor; j++)
            {
                if ((minorBits & (1 << j)) == 0) continue;
                if (p + 5 > result.Length) return result;
                float t = BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(p, 4));
                if (t > 0f)
                    BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(p, 4), (float)(t + offset));
                p += 5; // float time + byte flags
            }
        }
        return result;
    }

    /// <summary>Recorded → replay id: recorded player ids (below the non-player entity base) are offset into
    /// [8192, 16384) so they can never collide with the replay host's own live viewer ids (§5 "ID namespacing").</summary>
    public static int RemapId(int recordedId)
        => recordedId < DemoFormat.LiveEntityIdBase ? recordedId + DemoFormat.ReplayPlayerIdOffset : recordedId;

    /// <summary>[T75] The inverse of <see cref="RemapId"/> for a recorded player: the recorded id a replay entity
    /// id stands for, or 0 when it is not a remapped recorded player (the camera-path editor names the followed
    /// player by the id a script stores).</summary>
    public static int RecordedPlayerId(int replayId)
        => replayId >= DemoFormat.ReplayPlayerIdOffset && replayId < DemoFormat.ReplayPlayerIdOffset + DemoFormat.ReplayPlayerIdOffset
           && replayId - DemoFormat.ReplayPlayerIdOffset < DemoFormat.LiveEntityIdBase
            ? replayId - DemoFormat.ReplayPlayerIdOffset
            : 0;

    public void Dispose()
    {
        lock (_sync)
            if (_ownsSource)
                _reader.Dispose();
    }

    // =====================================================================================
    //  [T80] Live sources (the relay's ring buffer)
    // =====================================================================================

    /// <summary>[T80] The earliest playhead a seek or rewind can land on: 0 for a file, later once a live buffer has
    /// forgotten its beginning.</summary>
    public double MinPlayhead => Math.Max(0.0, _reader.EarliestServerTime - _origin);

    /// <summary>[T80] A live source grows: the playhead held at the end resumes once newer frames exist. A file's
    /// length never changes, so this never clears it there.</summary>
    private void RefreshEndReached()
    {
        if (EndReached && _playhead < DurationSeconds)
            EndReached = false;
    }

    /// <summary>
    /// [T80] Put the playhead at <paramref name="seconds"/> WITHOUT a discontinuity: no marker, no Teleported stamp,
    /// no event. For a relay viewer leaving the shared live timeline (pause, rewind, seek): the new per-viewer
    /// playback starts on exactly the instant the viewer was already watching, so nothing on screen jumped and a
    /// marker would only wipe their particles and kill feed for no reason. Returns false when no keyframe is reachable.
    /// </summary>
    public bool AlignTo(double seconds)
    {
        if (!double.IsFinite(seconds))
            return false;
        lock (_sync)
        {
            if (!RebuildAt(seconds, teleport: false))
                return false;
            _pendingEvents.Clear();
            _hasDeferredMarker = false;
            return true;
        }
    }

    /// <summary>
    /// [T80] Never number a discontinuity at or below <paramref name="generation"/>. A relay viewer's markers come from
    /// several playbacks over one connection (the shared live one, then a DVR playback per detach), and the viewer drops
    /// any marker whose generation is not newer than the last it applied (<see cref="ReplayPresentationReset"/>), so a
    /// fresh playback must continue that viewer's count instead of restarting at 1.
    /// </summary>
    public void RaiseGenerationFloor(int generation)
    {
        int seen;
        while ((seen = Volatile.Read(ref _generation)) < generation)
            if (Interlocked.CompareExchange(ref _generation, generation, seen) == seen)
                return;
    }

    /// <summary>
    /// [T80] Encode a <see cref="ReplayDiscontinuityKind.Seek"/> marker for the CURRENT playhead, with its rebuild
    /// window, without queuing it into this playback's own event stream. A relay viewer re-joining the shared live
    /// timeline jumps from their DVR instant to the live one; the live playback did not jump, so it must not emit
    /// the marker to everyone, and this hands the relay the one packet for that viewer alone.
    /// </summary>
    public byte[] EncodeJumpMarker(int generation, double fromSeconds)
    {
        lock (_sync)
        {
            var d = new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, generation, fromSeconds, _playhead);
            _rebuildScratch.Clear();
            CollectRebuild(_origin + _playhead, exact: false);
            byte[] packet = ReplayDiscontinuityWire.Encode(d, _rebuildScratch);
            _rebuildScratch.Clear();
            return packet;
        }
    }
}
