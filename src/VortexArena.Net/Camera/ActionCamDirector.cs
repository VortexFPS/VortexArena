// Action camera (T79) — a third-person camera that sets up in the followed player's room, frames the player and
// what they are looking at, and cuts to the next room when they move on.
//
// Design note (planning/specs/demo-replay-and-spectator.md §8 "Action camera (T79)"). The camera is a sequence
// of SHOTS. A shot is a fixed ANCHOR (a camera position, never moved inside the shot) chosen in the player's
// room; within it only the view turns, tracking a look point between the player's eye and what they aim at
// with a critically-damped spring (no roll, ever). A new shot starts — a cut — when:
//   - the player has been in another room for cl_actioncam_room_dwell and the shot is older than
//     cl_actioncam_min_shot (room change with hysteresis; a doorway the player hovers in does not flicker);
//   - the anchor has lost its line of sight to the player for cl_actioncam_occlusion (at any shot age);
//   - the player jumped (teleporter, respawn) or left the [min, max] distance band for the dwell time;
//   - the shot is older than cl_actioncam_max_shot AND a clearly better anchor exists.
// A re-pick that finds the current anchor still best keeps it: no cut. That continuity bonus is also the
// doorway rule — a camera that still sees the player well through a wide opening stays until it does not.
//
// Anchors. Candidates are generated around the player — a ring (8 bearings relative to where they look, 2
// radii, 3 heights) and room-geometry points found by traces (8 rays from just under the ceiling, stopped 40 qu
// short of the walls they hit: high points and, in a boxy room, its corners) — then PLACED by sweeping the
// camera's box from the player's eye (or from the ceiling point) toward them, so an anchor is always somewhere a
// box can reach from the player without crossing a wall: never inside a wall, never in the next room through
// one. Each is scored on room (same room, or seen through wide open space — one room in all but name, a hall split
// into clusters — else, at a discount, through a doorway into a PVS-visible neighbour), framing (the angle
// between the player and the aim point as seen from the anchor must fit the view), distance, height, wall
// clearance, line of sight to the aim point, and continuity (the current anchor, the current side of the
// player's line of action). ActionCamRooms says what a room is (PVS cluster, or a trace flood on .vmap).
//
// Time. Decisions happen on a fixed global tick (TickSeconds = 0.1 s of demo time in a replay, otherwise the
// entity render clock). Time-addressable samplers supply the exact sample at each tick. Between ticks the
// pose is the last tick's state with the spring advanced analytically to the exact time, toward a fresh sample:
// continuous, frame-rate independent, and equal to the next tick's state when the time reaches it.
//
// Two variants, one simulation:
//   - Interactive (IsTimePure false; the registered "action" director in a replay, on a live server, on a relay
//     and over a legacy .dem): runs the simulation forward from where it was entered, one tick at a time as the
//     clock advances. Under a smooth rewind it steps backward the same way and the shot HOLDS: no room-change,
//     range or max-shot re-pick; only losing sight of the player (occlusion) or a jump re-places it. A seek
//     (OnTimelineDiscontinuity) or a jump of more than MaxCatchUpTicks starts it again from a cold pick — a cut.
//     Live, a tick is decided on the first frame at or after its time, so its sample is at most one frame old:
//     inside the interpolation table's two-snapshot window at any normal frame rate.
//     Native replay snapshots carry a separate, always-increasing stamp. Decisions step on the demo time of
//     the drawn snapshot, but the interpolation table must be sampled at that snapshot's actual stamp.
//   - Time-pure (CreateShotSource; camera paths T75 and capture): every trajectory is the simulation run from a
//     COLD START at a block boundary (blocks of BlockTicks = 20 s on the global tick grid). In block m two are
//     candidates: the OLDER, cold at the start of block m−2, and the NEWER, cold at the start of block m−1. The
//     older one is shown from the block's start until the first tick at which the two agree on the anchor, or the
//     older one cuts anyway; from then on the newer one. So a trajectory hands over to its successor without a
//     cut of its own whenever they converge or a real cut happens within the block; they converge for good at a
//     respawn or a teleporter (a pick after a jump depends on that tick's sample alone). An extra cut remains only
//     when both hold different anchors, uncut, for a whole block — at most one per 20 s of an unbroken hold. That choice is a function of t, the sampler and the world, so
//     the pose can be evaluated in any order at any time (with a time-addressable sampler). Trajectories (three
//     blocks at most) and the hand-over scan are memoized, which changes cost, never results. The interactive
//     variant entered at a trajectory's cold start reproduces that trajectory's poses (ActionCamTests pins it).
//
// Warpzones. The action camera stays on the player's side of any warpzone: a placement sweep or a sight line
// that crosses one is rejected, and the aim point of a player looking through one is taken a short way along
// their view instead of on the far side. It never frames a player through a portal (ChasePlacement does that for
// Follow); documented in the spec.
//
// Subject. ctx.FollowedId, the host's shared follow target: the live spectatee, the replay's F pick, the legacy
// recorded player. With AutoSubject (replay, legacy, capture) and nobody followed, the lowest-id living player is
// framed; live, nobody followed means no opinion and the game's own camera keeps the view.
using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Net.Camera;

/// <summary>
/// [T79] The action camera director (see the file note). Pure C#; evaluated by every camera host. Not thread-safe.
/// </summary>
public sealed class ActionCamDirector : ICameraDirector
{
    /// <summary>The <c>cl_camera_director</c> / <c>camera_director</c> name, and the camera-path shot source name.</summary>
    public const string DirectorName = "action";

    /// <summary>Profiler scope of one evaluation, nested under the host's line (<c>camhost</c> natively).</summary>
    public const string ProfScope = "actioncam";

    /// <summary>Decision tick length, seconds of demo time in a replay or the render clock live.</summary>
    public const double TickSeconds = 0.1;

    /// <summary>Time-pure block length in ticks (20 s): a trajectory is cold-started one to three blocks before the time
    /// asked. Longer blocks mean rarer forced hand-overs in an unbroken hold, and a dearer cold seek (up to three
    /// blocks of decision ticks simulated).</summary>
    public const int BlockTicks = 200;

    /// <summary>A gap in the interactive variant's clock longer than this (ticks, 1 s) restarts it cold: it bounds the
    /// ticks one frame simulates (fast forward, a hitch) — each may be a full re-pick.</summary>
    public const int MaxCatchUpTicks = 10;

    /// <summary>New room floods (maps without PVS) one interactive evaluation may start; see ActionCamRooms "Cost".</summary>
    public const int InteractiveFloodBudget = 2;

    /// <summary>Xonotic PL_VIEW_OFS z, as FollowDirector: the eye above the sampled origin.</summary>
    public const float EyeHeight = 35f;

    /// <summary>How far along the player's view the aim point is searched for.</summary>
    public const float AimRange = 2048f;

    /// <summary>The look point never leads the eye by more than this (a player staring down a long corridor).</summary>
    public const float MaxLookLead = 320f;

    /// <summary>A move of the eye between two ticks beyond this is a jump (teleporter, respawn): a cut.</summary>
    public const float TeleportDistance = 384f;

    /// <summary>The camera's own box: the ChasePlacement box (QC <c>cl_eventchase_mins/maxs</c>).</summary>
    public static readonly Vector3 BoxMins = ChasePlacement.BoxMins, BoxMaxs = ChasePlacement.BoxMaxs;

    /// <summary>The roomier box an anchor earns a clearance bonus for (not pressed into a wall or a corner).</summary>
    public static readonly Vector3 ClearMins = new(-24f, -24f, -16f), ClearMaxs = new(24f, 24f, 16f);

    /// <summary>A switch of anchor on a re-score (not a forced re-pick) needs the new one to beat the current by this.</summary>
    public const float SwitchMargin = 0.25f;

    /// <summary>Framing: the largest angle between the player and the aim point, seen from the anchor, that still
    /// frames both (degrees). About the vertical extent of a 90° 4:3 view, so it holds on any aspect.</summary>
    public const float MaxFramingAngle = 50f;

    private readonly ActionCamSimulation _sim = new();
    private readonly List<CameraEntity> _entities = new();

    // Interactive variant.
    private bool _has;
    private ActionCamState _state;
    private bool _timelineJumped;

    // Time-pure variant: trajectories by cold-start tick, and what they were computed for.
    private readonly Dictionary<long, List<ActionCamState>> _trajectories = new();
    // Per block start: the last tick scanned for the old-to-new switch, and the switch tick (MaxValue: not yet).
    private readonly Dictionary<long, (long Scanned, long Switch)> _switchScan = new();
    private (int Subject, ActionCamSettings? Settings, IEntitySampler? Sampler, IWorldQuery? World) _memoKey;

    // Presentation-only bookkeeping for WantsCut (never feeds the pose).
    private bool _hasPresented;
    private Vector3 _presentedAnchor;
    private int _presentedSubject;

    /// <param name="timePure">True for the time-pure variant (see the file note); false for the interactive one.</param>
    public ActionCamDirector(bool timePure = false) => IsTimePure = timePure;

    /// <summary>
    /// [T79] A time-pure action camera for camera paths (T75's "Director"/"action" shot source) and deterministic
    /// capture. Evaluate it with <see cref="CameraContext.FollowedId"/> set to the subject and a time-addressable
    /// sampler (<see cref="CameraDirectorCore.CanEvaluateDeterministically"/>).
    /// <para>Pass the SAME sampler and world instances (and the same settings instance, or equal values) on every
    /// evaluation. The memo of trajectories and samples is keyed by those references, because a different sampler
    /// may be different data: a new wrapper per frame throws the memo away every frame, and each evaluation then
    /// re-simulates up to three blocks (300 decision ticks) from cold — correct, but a per-frame hitch.</para>
    /// </summary>
    public static ActionCamDirector CreateShotSource(Func<ActionCamSettings>? settings = null)
        => new(timePure: true) { Settings = settings ?? (static () => ActionCamSettings.Default) };

    /// <summary>Shot sources by name, for T75's registry: <c>"action"</c> → <see cref="CreateShotSource"/>. Returns
    /// false for any other name.</summary>
    public static bool TryCreateShotSource(string name, Func<ActionCamSettings>? settings, out ICameraDirector director)
    {
        if (string.Equals(name?.Trim(), DirectorName, StringComparison.OrdinalIgnoreCase))
        {
            director = CreateShotSource(settings);
            return true;
        }
        director = null!;
        return false;
    }

    /// <summary>The tunables, read once per evaluation (the game wires the <c>cl_actioncam_*</c> cvars).</summary>
    public Func<ActionCamSettings> Settings { get; set; } = static () => ActionCamSettings.Default;

    /// <summary>
    /// With nobody followed, frame the lowest-id living player instead of having no opinion. The replay, legacy and
    /// capture hosts set it (they have no other camera); live leaves it off, so a free observer keeps their own
    /// view. Ignored by the time-pure variant (its subject is always the context's).
    /// </summary>
    public bool AutoSubject { get; set; }

    /// <summary>Native interactive replay only: map a render stamp to the demo time of the drawn snapshot.
    /// Other hosts and time-pure shots already supply the decision clock in <see cref="CameraContext.Time"/>.</summary>
    public Func<double, double>? DemoTimeOf { get; init; }

    public string Name => DirectorName;
    public bool IsTimePure { get; }
    public bool IsFirstPerson => false;
    public bool WantsCut { get; private set; }

    /// <summary>The state behind the last pose (a test and debug aid).</summary>
    public ActionCamState LastState { get; private set; }

    /// <summary>The room resolver (exposed for tests and the map-change hook).</summary>
    public ActionCamRooms Rooms => _sim.Rooms;

    /// <summary>The map changed: forget flooded rooms and memoized trajectories (they describe the old level).</summary>
    public void InvalidateWorld()
    {
        _sim.Reset();
        _trajectories.Clear();
        _switchScan.Clear();
        _has = false;
    }

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        _has = false;
        _timelineJumped = false;
        _hasPresented = false;
    }

    public void Exit() { }

    /// <summary>The interactive variant restarts from a cold pick on its next evaluation (a seek must not be smoothed
    /// or held across). The time-pure variant has nothing to reset.</summary>
    public void OnTimelineDiscontinuity()
    {
        if (!IsTimePure)
            _timelineJumped = true;
    }

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        using var _prof = Prof.Sample(ProfScope);
        WantsCut = false;
        ActionCamSettings settings = CurrentSettings();
        int subject = ResolveSubject(ctx);
        double time = !IsTimePure && DemoTimeOf is { } map ? map(ctx.Time) : ctx.Time;
        if (subject == 0 || !double.IsFinite(time) || !double.IsFinite(ctx.Time))
        {
            _has = false;
            _hasPresented = false;
            return null;
        }

        // A frame floods at most a couple of new rooms live; the time-pure answer must not depend on frame timing.
        _sim.Rooms.FloodBudget = IsTimePure ? int.MaxValue : InteractiveFloodBudget;
        long k = ActionCamSimulation.FloorTick(time);
        ActionCamState state = IsTimePure
            ? PureStateAt(ctx, subject, settings, k)
            : InteractiveStateAt(ctx, subject, settings, k);
        LastState = state;
        if (!state.HasAnchor)
            return null;

        ViewPose pose = _sim.PoseAt(state, ctx, settings, time);

        // Presentation: a new anchor is a cut, except when the subject changed — the host glides that itself.
        bool subjectChanged = _hasPresented && subject != _presentedSubject;
        WantsCut = _hasPresented && !subjectChanged && state.Anchor != _presentedAnchor;
        _hasPresented = true;
        _presentedAnchor = state.Anchor;
        _presentedSubject = subject;
        return pose;
    }

    // Sanitize once per distinct settings instance, not every frame (the game's cache hands back one instance).
    private ActionCamSettings? _rawSettings;
    private ActionCamSettings _settings = ActionCamSettings.Default;

    private ActionCamSettings CurrentSettings()
    {
        ActionCamSettings raw = Settings?.Invoke() ?? ActionCamSettings.Default;
        if (!ReferenceEquals(raw, _rawSettings))
        {
            ActionCamSettings clean = raw.Sanitized();
            _settings = clean == _settings ? _settings : clean; // equal values keep the memo's instance
            _rawSettings = raw;
        }
        return _settings;
    }

    // The player AutoSubject picked; kept while it is still listed (dead included), so a death does not cut away.
    private int _autoSubject;

    private int ResolveSubject(in CameraContext ctx)
    {
        if (ctx.FollowedId != 0 || IsTimePure || !AutoSubject)
        {
            _autoSubject = 0;
            return ctx.FollowedId;
        }
        ctx.Sampler.GetEntities(_entities);
        int first = 0;
        foreach (CameraEntity e in _entities)
        {
            if (e.Kind != CameraEntityKind.Player)
                continue;
            if (e.Id == _autoSubject)
                return _autoSubject;
            if (first == 0 && !e.IsDead && ctx.Sampler.TrySample(e.Id, ctx.Time, out _))
                first = e.Id;
        }
        _autoSubject = first;
        return first;
    }

    private ActionCamState InteractiveStateAt(in CameraContext ctx, int subject, ActionCamSettings settings, long k)
    {
        bool cold = !_has || subject != _state.Subject || _timelineJumped
                    || Math.Abs(k - _state.Tick) > MaxCatchUpTicks;
        _timelineJumped = false;
        double? renderTime = DemoTimeOf is null ? null : ctx.Time;
        if (cold)
        {
            _state = _sim.Step(ActionCamState.Cold(subject, k), ctx.Sampler, ctx.World, settings, k, renderTime);
            // Don't latch a miss: stepping a paused replay across a spawn can supply a new render sample
            // without advancing the decision tick. Once acquired, the shot still holds between ticks.
            _has = _state.HasAnchor;
            return _state;
        }
        // Forward one tick at a time; under a smooth rewind, backward the same way: the shot HOLDS (no room-change,
        // range or max-shot re-pick), and only losing sight of the player or a jump re-places it (Step, backward).
        while (_state.Tick < k)
            _state = _sim.Step(_state, ctx.Sampler, ctx.World, settings, _state.Tick + 1, renderTime);
        while (_state.Tick > k)
            _state = _sim.Step(_state, ctx.Sampler, ctx.World, settings, _state.Tick - 1, renderTime, backward: true);
        return _state;
    }

    private ActionCamState PureStateAt(in CameraContext ctx, int subject, ActionCamSettings settings, long k)
    {
        if (subject != _memoKey.Subject || !Equals(settings, _memoKey.Settings)
            || !ReferenceEquals(ctx.Sampler, _memoKey.Sampler) || !ReferenceEquals(ctx.World, _memoKey.World))
        {
            _trajectories.Clear();
            _switchScan.Clear();
            _sim.ClearSamples();
            _memoKey = (subject, settings, ctx.Sampler, ctx.World);
        }

        // Block m (k in [S, S + BlockTicks)): the OLD trajectory (cold at S − 2 blocks) is shown until the first tick
        // j in the block at which the NEW one (cold at S − 1 block) agrees with it on the anchor, or at which the old
        // one cuts anyway; from j on, the new one. Both are functions of t, so the choice is too.
        long blockStart = FloorDiv(k, BlockTicks) * BlockTicks;
        List<ActionCamState> older = Trajectory(ctx, subject, settings, blockStart - 2 * BlockTicks, k);
        List<ActionCamState> newer = Trajectory(ctx, subject, settings, blockStart - BlockTicks, k);
        long oldStart = blockStart - 2 * BlockTicks, newStart = blockStart - BlockTicks;

        if (!_switchScan.TryGetValue(blockStart, out (long Scanned, long Switch) scan))
            scan = (blockStart - 1, long.MaxValue);
        while (scan.Switch == long.MaxValue && scan.Scanned < k)
        {
            long j = scan.Scanned + 1;
            ActionCamState o = older[(int)(j - oldStart)], n = newer[(int)(j - newStart)];
            ActionCamState oPrev = older[(int)(j - 1 - oldStart)];
            if (SameShot(o, n) || !SameShot(o, oPrev))
                scan.Switch = j;
            scan.Scanned = j;
        }
        if (_switchScan.Count >= 64)
            _switchScan.Clear(); // a memo: rescanning gives the same answer
        _switchScan[blockStart] = scan;
        return k >= scan.Switch ? newer[(int)(k - newStart)] : older[(int)(k - oldStart)];
    }

    // The same anchor (or both without one): showing one instead of the other is not a cut.
    private static bool SameShot(in ActionCamState a, in ActionCamState b)
        => a.HasAnchor == b.HasAnchor && (!a.HasAnchor || a.Anchor == b.Anchor);

    /// <summary>The trajectory cold-started at <paramref name="start"/>, run at least to tick <paramref name="k"/>.</summary>
    private List<ActionCamState> Trajectory(in CameraContext ctx, int subject, ActionCamSettings settings, long start, long k)
    {
        if (!_trajectories.TryGetValue(start, out List<ActionCamState>? trajectory))
        {
            if (_trajectories.Count >= 4)
                EvictFarthest(start);
            trajectory = new List<ActionCamState>(3 * BlockTicks)
            {
                _sim.Step(ActionCamState.Cold(subject, start), ctx.Sampler, ctx.World, settings, start),
            };
            _trajectories[start] = trajectory;
        }
        while (start + trajectory.Count - 1 < k)
        {
            ActionCamState last = trajectory[^1];
            trajectory.Add(_sim.Step(last, ctx.Sampler, ctx.World, settings, last.Tick + 1));
        }
        return trajectory;
    }

    /// <summary>The decision tick at or before <paramref name="time"/> (tick j is at j·<see cref="TickSeconds"/>).</summary>
    public static long FloorTick(double time) => ActionCamSimulation.FloorTick(time);

    /// <summary>Clear sight from <paramref name="from"/> to <paramref name="to"/> on this side of any warpzone — the
    /// test every anchor must pass against the player's eye.</summary>
    public static bool HasSight(IWorldQuery world, Vector3 from, Vector3 to) => ActionCamSimulation.Visible(world, from, to);

    /// <summary>The time-pure cold-start tick of the NEWER trajectory for decision tick <paramref name="k"/>: the start
    /// of the block before k's block (floor division, so negative times work too). The older one starts a block
    /// earlier; which of the two is shown at k is decided in the file note.</summary>
    public static long ColdStartTick(long k) => (FloorDiv(k, BlockTicks) - 1) * BlockTicks;

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private void EvictFarthest(long near)
    {
        long worst = 0;
        long worstDistance = -1;
        foreach (long key in _trajectories.Keys)
        {
            long d = Math.Abs(key - near);
            if (d > worstDistance)
            {
                worst = key;
                worstDistance = d;
            }
        }
        _trajectories.Remove(worst);
    }
}

/// <summary>[T79] The action camera's state after one decision tick. A value: the time-pure variant keeps a list
/// of them per trajectory.</summary>
public readonly record struct ActionCamState
{
    public int Subject { get; init; }
    public long Tick { get; init; }
    public bool HasAnchor { get; init; }
    public Vector3 Anchor { get; init; }
    /// <summary>The room the shot belongs to (<see cref="ActionCamRooms"/> ID).</summary>
    public long Room { get; init; }
    /// <summary>A different room the player has been seen in for <see cref="PendingRun"/> consecutive ticks.</summary>
    public long PendingRoom { get; init; }
    public int PendingRun { get; init; }
    public int OccludedRun { get; init; }
    public int RangeRun { get; init; }
    /// <summary>Ticks since the shot started (counts every step, forward or backward).</summary>
    public int ShotTicks { get; init; }
    /// <summary>Shots started (cuts) since the cold start — a test aid.</summary>
    public int Cuts { get; init; }
    public bool HasEye { get; init; }
    public Vector3 Eye { get; init; }
    public bool HasLook { get; init; }
    public Vector3 LookPos { get; init; }
    public Vector3 LookVel { get; init; }

    public static ActionCamState Cold(int subject, long tick)
        => new() { Subject = subject, Tick = tick, Room = ActionCamRooms.Unknown, PendingRoom = ActionCamRooms.Unknown };
}

/// <summary>[T79] One tick's look at the subject.</summary>
internal readonly record struct ActionCamSample(bool Valid, Vector3 Eye, Vector3 Forward, Vector3 Aim, Vector3 Look, long Room);

/// <summary>[T79] The action camera's decisions: sampling, the per-tick step, anchor picking and the pose.</summary>
internal sealed class ActionCamSimulation
{
    private const int SampleCacheCap = 4096;

    private readonly Dictionary<long, ActionCamSample> _samples = new();
    private readonly List<Vector3> _candidates = new(64);
    private readonly List<Vector3> _froms = new(64);

    public ActionCamRooms Rooms { get; } = new();

    public void Reset()
    {
        Rooms.Reset();
        _samples.Clear();
    }

    public void ClearSamples() => _samples.Clear();

    public static long FloorTick(double time) => (long)Math.Floor(time / ActionCamDirector.TickSeconds + 1e-9);

    public static double TickTime(long tick) => tick * ActionCamDirector.TickSeconds;

    private static int Ticks(float seconds) => (int)Math.Ceiling(seconds / ActionCamDirector.TickSeconds - 1e-6);

    /// <summary>The subject at an exact time (not cached: used between ticks). <paramref name="withRoom"/> false skips
    /// the room (the pose between ticks needs only the look: no flood is ever started for it).</summary>
    public ActionCamSample Sample(IEntitySampler sampler, IWorldQuery world, int subject, ActionCamSettings s, double time,
        bool withRoom = true)
    {
        if (!sampler.TrySample(subject, time, out EntityPose pose) || !Finite(pose.Origin))
            return default;
        Vector3 eye = pose.Origin + new Vector3(0f, 0f, ActionCamDirector.EyeHeight);
        // What they look at: the recorded/live view angles when known (v3 demos, the live spectatee, the legacy
        // recorded player), else the body yaw, level.
        Vector3 angles = pose.ViewAngles is { } va && Finite(va) ? va : new Vector3(0f, pose.Angles.Y, 0f);
        if (!Finite(angles))
            angles = Vector3.Zero;
        Vector3 forward = new ViewPose(Vector3.Zero, angles).Forward;
        CameraTraceResult tr = world.TraceLine(eye, eye + forward * ActionCamDirector.AimRange);
        // Through a warpzone the end position is on the far side; take a point a short way along the view instead.
        Vector3 aim = tr.ZonesCrossed > 0 ? eye + forward * 256f : tr.EndPos;
        Vector3 lead = (aim - eye) * s.AimBias;
        float leadLength = lead.Length();
        if (leadLength > ActionCamDirector.MaxLookLead)
            lead *= ActionCamDirector.MaxLookLead / leadLength;
        return new ActionCamSample(true, eye, forward, aim, eye + lead, withRoom ? Rooms.RoomAt(world, eye) : ActionCamRooms.Unknown);
    }

    private ActionCamSample SampleTick(IEntitySampler sampler, IWorldQuery world, int subject, ActionCamSettings s, long tick)
    {
        if (!sampler.IsTimeAddressable)
            return Sample(sampler, world, subject, s, TickTime(tick)); // "now" moves on: never reuse a live sample
        if (_samples.TryGetValue(tick, out ActionCamSample cached))
            return cached;
        if (_samples.Count >= SampleCacheCap)
            _samples.Clear();
        ActionCamSample sample = Sample(sampler, world, subject, s, TickTime(tick));
        if (!Rooms.LastDeferred) // a room deferred by the flood budget is not this tick's answer
            _samples[tick] = sample;
        return sample;
    }

    /// <summary>
    /// Advance <paramref name="state"/> to decision tick <paramref name="tick"/> (one step, either way).
    /// <paramref name="backward"/> (a smooth rewind): the shot holds — no room-change, range or max-shot re-pick —
    /// and only losing sight of the player or a jump re-places the camera (it must never stare at a wall).
    /// </summary>
    public ActionCamState Step(ActionCamState state, IEntitySampler sampler, IWorldQuery world, ActionCamSettings s, long tick,
        double? renderTime = null, bool backward = false)
    {
        ActionCamSample sample = renderTime is { } stamp
            ? Sample(sampler, world, state.Subject, s, stamp)
            : SampleTick(sampler, world, state.Subject, s, tick);
        state = state with { Tick = tick, ShotTicks = state.ShotTicks + 1 };
        float dt = (float)ActionCamDirector.TickSeconds;
        if (!sample.Valid)
        {
            // Not here this tick (a seek before a spawn, a PVS edge, dead and gibbed): hold the shot, let the look
            // settle on where it was going.
            if (state.HasLook)
            {
                Spring.Advance(state.LookPos, state.LookVel, state.LookPos, s.LookRate, dt, out Vector3 p, out Vector3 v);
                state = state with { LookPos = p, LookVel = v };
            }
            return state;
        }

        bool jumped = state.HasEye && Vector3.Distance(state.Eye, sample.Eye) > ActionCamDirector.TeleportDistance;
        state = state with { HasEye = true, Eye = sample.Eye };
        if (!state.HasAnchor || jumped)
            return Cut(state, sample, world, s, forced: true, fresh: true);

        // Room hysteresis: count consecutive ticks in a room other than the shot's (not while rewinding: it holds).
        if (backward || !ActionCamRooms.Known(sample.Room) || sample.Room == state.Room)
            state = state with { PendingRoom = ActionCamRooms.Unknown, PendingRun = 0 };
        else if (sample.Room == state.PendingRoom)
            state = state with { PendingRun = state.PendingRun + 1 };
        else
            state = state with { PendingRoom = sample.Room, PendingRun = 1 };

        bool seen = Visible(world, state.Anchor, sample.Eye);
        state = state with { OccludedRun = seen ? 0 : state.OccludedRun + 1 };
        float distance = Vector3.Distance(state.Anchor, sample.Eye);
        bool inBand = distance >= s.MinDistance * 0.5f && distance <= s.MaxDistance;
        state = state with { RangeRun = inBand || backward ? 0 : state.RangeRun + 1 };

        int dwell = Math.Max(1, Ticks(s.RoomDwellSeconds));
        bool matured = !backward && state.ShotTicks >= Ticks(s.MinShotSeconds);
        if (state.OccludedRun >= Math.Max(1, Ticks(s.OcclusionSeconds)))
            return Cut(state, sample, world, s, forced: true);
        // A "room change" the anchor sees across wide-open space is no room change: a hall the map compiler split
        // into clusters, a block line on open ground. The shot simply adopts the new room ID — no re-pick, no cut.
        if (state.PendingRun >= dwell && seen && ActionCamRooms.WideSight(world, state.Anchor, sample.Eye))
            state = state with { Room = sample.Room, PendingRoom = ActionCamRooms.Unknown, PendingRun = 0 };
        if (matured && (state.PendingRun >= dwell || state.RangeRun >= dwell))
            return Cut(state, sample, world, s, forced: false);
        if (matured && s.MaxShotSeconds > 0f && state.ShotTicks >= Ticks(s.MaxShotSeconds))
            return Cut(state, sample, world, s, forced: false);

        Spring.Advance(state.LookPos, state.LookVel, sample.Look, s.LookRate, dt, out Vector3 lp, out Vector3 lv);
        return state with { LookPos = lp, LookVel = lv };
    }

    /// <summary>
    /// Re-pick the anchor. <paramref name="forced"/>: the current anchor is unusable (occluded, never placed, the
    /// subject jumped), so it gets no continuity and any valid anchor beats it. Otherwise the current anchor is kept
    /// unless another beats it by <see cref="ActionCamDirector.SwitchMargin"/> — then nothing visible happens, the
    /// shot just starts its clock again in the player's current room.
    /// </summary>
    private ActionCamState Cut(ActionCamState state, in ActionCamSample sample, IWorldQuery world, ActionCamSettings s, bool forced,
        bool fresh = false)
    {
        // fresh (no anchor yet, or the subject jumped): nothing on screen to stay continuous with, so the pick is a
        // function of this tick's sample alone. That is also what lets two time-pure trajectories with different
        // pasts converge at a respawn or a teleporter (ActionCamDirector, "Two variants").
        Vector3? current = state.HasAnchor && !forced ? state.Anchor : null;
        Vector3 anchor = PickAnchor(world, sample, s, current, state.HasAnchor && !fresh ? state.Anchor : null);
        bool moved = !state.HasAnchor || anchor != state.Anchor;
        state = state with
        {
            HasAnchor = true,
            Anchor = anchor,
            Room = sample.Room,
            PendingRoom = ActionCamRooms.Unknown,
            PendingRun = 0,
            OccludedRun = 0,
            RangeRun = 0,
            ShotTicks = 0,
            Cuts = state.Cuts + (moved ? 1 : 0),
        };
        if (moved || !state.HasLook)
            return state with { HasLook = true, LookPos = sample.Look, LookVel = Vector3.Zero };
        Spring.Advance(state.LookPos, state.LookVel, sample.Look, s.LookRate, (float)ActionCamDirector.TickSeconds,
            out Vector3 lp, out Vector3 lv);
        return state with { LookPos = lp, LookVel = lv };
    }

    /// <summary>
    /// The best anchor for <paramref name="sample"/>. <paramref name="keep"/> is the current anchor when it may be
    /// kept (continuity); <paramref name="side"/> the previous anchor, whose side of the line of action is preferred.
    /// Falls back to a traced pull-back behind the player when no candidate is valid (a cupboard of a room).
    /// </summary>
    public Vector3 PickAnchor(IWorldQuery world, in ActionCamSample sample, ActionCamSettings s, Vector3? keep, Vector3? side)
    {
        GenerateCandidates(world, sample, s);
        float best = float.NegativeInfinity;
        Vector3 bestAnchor = default;
        bool found = false;
        if (keep is { } k && Score(world, sample, s, k, side, out float ks))
        {
            best = ks + ActionCamDirector.SwitchMargin;
            bestAnchor = k;
            found = true;
        }
        for (int i = 0; i < _candidates.Count; i++)
        {
            if (!Place(world, _froms[i], _candidates[i], s, sample.Eye, out Vector3 at))
                continue;
            if (!Score(world, sample, s, at, side, out float score))
                continue;
            if (score > best)
            {
                best = score;
                bestAnchor = at;
                found = true;
            }
        }
        if (found)
            return bestAnchor;
        // Nothing frames the player from their room: the Follow chase position, traced. Always valid.
        Vector3 flat = new(sample.Forward.X, sample.Forward.Y, 0f);
        flat = flat.LengthSquared() > 1e-6f ? Vector3.Normalize(flat) : Vector3.UnitX;
        Vector3 desired = sample.Eye - flat * s.PreferredDistance + new Vector3(0f, 0f, s.PreferredHeight * 0.5f);
        if (ChasePlacement.PullBack(world, sample.Eye, desired, flat) is { ZonesCrossed: 0, StartSolid: false } tr)
            return tr.EndPos;
        // The pull-back went through a warpzone (a cupboard beside a portal): rise above the head instead, then try
        // the sides — anything on this side of the portal beats a camera inside the player's head.
        Vector3 across = new(-flat.Y, flat.X, 0f);
        ReadOnlySpan<Vector3> outs = stackalloc Vector3[] { Vector3.UnitZ, across, -across, flat };
        foreach (Vector3 dir in outs)
        {
            CameraTraceResult up = world.TraceBox(sample.Eye, ActionCamDirector.BoxMins, ActionCamDirector.BoxMaxs,
                sample.Eye + dir * Math.Max(s.MinDistance, 64f));
            if (!up.StartSolid && up.ZonesCrossed == 0 && Vector3.DistanceSquared(up.EndPos, sample.Eye) >= 16f * 16f)
                return up.EndPos;
        }
        return sample.Eye;
    }

    private void GenerateCandidates(IWorldQuery world, in ActionCamSample sample, ActionCamSettings s)
    {
        _candidates.Clear();
        _froms.Clear();
        Vector3 eye = sample.Eye;
        float yaw = MathF.Atan2(sample.Forward.Y, sample.Forward.X);
        if (!float.IsFinite(yaw))
            yaw = 0f;

        // The ring: behind first (ties go to the over-the-shoulder side), then around.
        ReadOnlySpan<float> bearings = stackalloc float[] { 180f, 135f, 225f, 90f, 270f, 45f, 315f, 0f };
        ReadOnlySpan<float> radii = stackalloc float[] { 1f, 1.6f };
        ReadOnlySpan<float> heights = stackalloc float[] { 0.4f, 1.2f, 2.4f };
        foreach (float h in heights)
        foreach (float r in radii)
        foreach (float b in bearings)
        {
            float a = yaw + b * (MathF.PI / 180f);
            float radius = Math.Min(s.PreferredDistance * r, s.MaxDistance);
            _candidates.Add(eye + new Vector3(MathF.Cos(a) * radius, MathF.Sin(a) * radius, s.PreferredHeight * h));
            _froms.Add(eye);
        }

        // Room geometry: from just under the ceiling (capped), eight level rays in world directions; a point 40 qu
        // short of each wall hit — the room's high points, and its corners in a boxy room.
        float lift = Math.Max(s.PreferredHeight * 3f, 96f);
        CameraTraceResult up = world.TraceBox(eye, ActionCamDirector.BoxMins, ActionCamDirector.BoxMaxs, eye + new Vector3(0f, 0f, lift));
        if (up.StartSolid || up.ZonesCrossed > 0)
            return;
        Vector3 top = up.Hit ? up.EndPos - new Vector3(0f, 0f, 16f) : up.EndPos;
        if (top.Z < eye.Z + 16f)
            return;
        for (int i = 0; i < 8; i++)
        {
            float a = i * (MathF.PI / 4f);
            var dir = new Vector3(MathF.Cos(a), MathF.Sin(a), 0f);
            CameraTraceResult wall = world.TraceLine(top, top + dir * s.MaxDistance);
            if (wall.StartSolid || wall.ZonesCrossed > 0)
                continue;
            float reach = wall.Fraction * s.MaxDistance - 40f;
            if (reach < s.MinDistance * 0.5f)
                continue;
            _candidates.Add(top + dir * reach);
            _froms.Add(top);
        }
    }

    /// <summary>Sweep the camera box from <paramref name="from"/> toward <paramref name="desired"/>; the end is the
    /// anchor (a box can sit there: never inside a wall). Rejected when the sweep starts in solid, crosses a
    /// warpzone, or ends too close to the eye.</summary>
    private static bool Place(IWorldQuery world, Vector3 from, Vector3 desired, ActionCamSettings s, Vector3 eye, out Vector3 at)
    {
        CameraTraceResult tr = world.TraceBox(from, ActionCamDirector.BoxMins, ActionCamDirector.BoxMaxs, desired);
        at = tr.EndPos;
        if (tr.StartSolid || tr.AllSolid || tr.ZonesCrossed > 0 || !Finite(at))
            return false;
        return Vector3.Distance(at, eye) >= s.MinDistance;
    }

    /// <summary>Score an anchor; false when it is not usable at all (no sight of the eye, in solid, out of range).</summary>
    private bool Score(IWorldQuery world, in ActionCamSample sample, ActionCamSettings s, Vector3 at, Vector3? side, out float score)
    {
        score = 0f;
        Vector3 eye = sample.Eye;
        float distance = Vector3.Distance(at, eye);
        if (distance < s.MinDistance * 0.5f || distance > s.MaxDistance + 1f)
            return false;
        if ((world.PointContents(at) & ActionCamRooms.ContentsSolid) != 0)
            return false;
        if (world.TraceBox(at, ActionCamDirector.BoxMins, ActionCamDirector.BoxMaxs, at).StartSolid)
            return false;
        if (!Visible(world, at, eye))
            return false;

        // Room. Sight of the eye is already required. In the player's room: full marks. Else, seen through WIDE open
        // space (ActionCamRooms.WideSight — the flood's own width rule): also full marks, because that is the same
        // room by any useful definition — a hall the map compiler split into clusters, an open area the flood cut
        // into blocks — and a kept anchor across such a line must not lose to a fresh one by more than the switch
        // margin (it would cut every time the player crossed one). Seen only through a narrow opening (a doorway):
        // the relaxed tier, 0.6. On a PVS map a cluster the PVS calls invisible is out. Without PVS the candidate's
        // room is never flooded (cost): wide or narrow sight is all that is asked.
        float roomScore;
        if (world.HasPvs)
        {
            int cluster = world.ClusterAt(at);
            if (cluster >= 0 && cluster == sample.Room)
                roomScore = 1f;
            else if (!world.ClustersVisible(cluster, world.ClusterAt(eye)))
                return false;
            else
                roomScore = ActionCamRooms.WideSight(world, at, eye) ? 1f : 0.6f;
        }
        else
            roomScore = ActionCamRooms.WideSight(world, at, eye) ? 1f : 0.6f;

        // Framing: the player and the aim point both in view — the angle between them as seen from here.
        Vector3 toEye = eye - at;
        Vector3 toAim = sample.Aim - at;
        float frame;
        if (Vector3.Distance(sample.Aim, eye) < 48f || toAim.LengthSquared() < 1f)
            frame = 1f;
        else
        {
            float cos = Vector3.Dot(Vector3.Normalize(toEye), Vector3.Normalize(toAim));
            float angle = MathF.Acos(Math.Clamp(cos, -1f, 1f)) * (180f / MathF.PI);
            frame = angle <= ActionCamDirector.MaxFramingAngle
                ? 1f - 0.5f * angle / ActionCamDirector.MaxFramingAngle
                : -0.5f - (angle - ActionCamDirector.MaxFramingAngle) / 180f;
        }
        // The aim point sits ON a surface: test sight of a point 16 qu back toward the eye from it.
        Vector3 back = eye - sample.Aim;
        float backLength = back.Length();
        Vector3 aimProbe = backLength > 16f ? sample.Aim + back * (16f / backLength) : eye;
        bool aimSeen = Visible(world, at, aimProbe);

        float band = Math.Max(1f, s.MaxDistance - s.MinDistance);
        float dist = Math.Clamp(1f - MathF.Abs(distance - s.PreferredDistance) / band, -1f, 1f);
        float horizontal = MathF.Sqrt(toEye.X * toEye.X + toEye.Y * toEye.Y);
        float elevation = MathF.Atan2(at.Z - eye.Z, horizontal) * (180f / MathF.PI); // camera above = positive
        float height = Math.Clamp(1f - MathF.Abs(elevation - 20f) / 60f, -1f, 1f);
        float clear = world.TraceBox(at, ActionCamDirector.ClearMins, ActionCamDirector.ClearMaxs, at).StartSolid ? 0f : 1f;

        // Continuity of screen direction: stay on the side of the player's line of action the last shot was on.
        float sideScore = 0f;
        if (side is { } prev)
        {
            float a = Cross2(sample.Forward, prev - eye), b = Cross2(sample.Forward, at - eye);
            sideScore = MathF.Sign(a) == MathF.Sign(b) ? 0.15f : 0f;
        }

        score = 1.0f * roomScore + 1.2f * frame + 0.6f * dist + 0.3f * height + 0.2f * clear
                + (aimSeen ? 0.2f : 0f) + sideScore;
        return true;
    }

    /// <summary>Clear sight from <paramref name="from"/> to <paramref name="to"/> on this side of any warpzone.</summary>
    public static bool Visible(IWorldQuery world, Vector3 from, Vector3 to)
    {
        CameraTraceResult tr = world.TraceLine(from, to);
        if (tr.StartSolid || tr.ZonesCrossed > 0)
            return false;
        return !tr.Hit || Vector3.DistanceSquared(tr.EndPos, to) < 4f * 4f;
    }

    /// <summary>The pose at <paramref name="time"/> from the state at its tick: the anchor, looking at the spring
    /// advanced from the tick to the exact time toward a fresh sample (continuous between ticks).</summary>
    public ViewPose PoseAt(in ActionCamState state, in CameraContext ctx, ActionCamSettings s, double time)
    {
        Vector3 look = state.LookPos;
        float tau = (float)Math.Clamp(time - TickTime(state.Tick), 0.0, ActionCamDirector.TickSeconds);
        if (state.HasLook && tau > 0f)
        {
            ActionCamSample now = Sample(ctx.Sampler, ctx.World, state.Subject, s, ctx.Time, withRoom: false);
            Vector3 target = now.Valid && Vector3.Distance(now.Eye, state.Eye) <= ActionCamDirector.TeleportDistance
                ? now.Look
                : state.LookPos;
            Spring.Advance(state.LookPos, state.LookVel, target, s.LookRate, tau, out look, out _);
        }
        else if (!state.HasLook)
            look = state.HasEye ? state.Eye : state.Anchor + Vector3.UnitX;
        ViewPose pose = Vector3.DistanceSquared(look, state.Anchor) > 1e-4f
            ? ViewPose.LookAt(state.Anchor, look, s.Fov)
            : new ViewPose(state.Anchor, Vector3.Zero, s.Fov);
        Vector3 a = pose.Angles;
        return new ViewPose(state.Anchor, new Vector3(Math.Clamp(a.X, -89f, 89f), a.Y, 0f), s.Fov);
    }

    private static float Cross2(Vector3 a, Vector3 b) => a.X * b.Y - a.Y * b.X;

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>[T79] The critically-damped spring, solved exactly for a target held over the step (so a step of
/// τ₁ then τ₂ toward one target equals one step of τ₁+τ₂ — frame-rate independent).</summary>
public static class Spring
{
    /// <summary>x(τ) = target + (c₁ + c₂τ)e^(−ωτ), c₁ = x₀ − target, c₂ = v₀ + ωc₁.</summary>
    public static void Advance(Vector3 pos, Vector3 vel, Vector3 target, float omega, float tau, out Vector3 newPos, out Vector3 newVel)
    {
        if (!(tau > 0f) || !(omega > 0f))
        {
            newPos = pos;
            newVel = vel;
            return;
        }
        Vector3 c1 = pos - target;
        Vector3 c2 = vel + omega * c1;
        float e = MathF.Exp(-omega * tau);
        newPos = target + (c1 + c2 * tau) * e;
        newVel = (c2 - omega * (c1 + c2 * tau)) * e;
    }
}
