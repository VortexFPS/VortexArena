// Camera core (T77) — the contracts every camera director is written against.
//
// Design note. A director is a function from "what the world looks like at time t" to a ViewPose. It reads the
// world through two narrow, Godot-free seams:
//
//   IEntitySampler — who exists and where they are at a time on the ENTITY RENDER clock (the clock the renderer
//                    draws remote models at — ClientNet.RemoteRenderTime — so a camera never leads or lags the
//                    models). Whether ANY time can be asked for, or only "now", is IsTimeAddressable: the live
//                    interpolation adapter keeps two snapshots and answers only around the newest.
//   IWorldQuery    — traces, point contents and (when the map has it) PVS leaf/cluster visibility.
//
// The same seams are implemented over a replay host, a live connection, a relay viewer, the legacy .dem
// session (T81) and test fakes, which is what lets one director (the action camera, T79) run everywhere the
// owner asked for: replay, relay viewing and live spectating.
//
// Purity. The cinematic spec (planning/specs/cinematic-playback-scripts.md §4) requires a scripted camera's
// EvaluateAt(t_demo, IEntitySampler) to be pure so video capture is deterministic. A director that honours
// that reports IsTimePure = true: its Evaluate depends only on ctx.Time, the sampler and the world, never on
// ctx.Dt, input, or state carried from the previous frame — so it is seek-safe and can be evaluated at any
// time in any order, PROVIDED the sampler can answer for any time (IEntitySampler.IsTimeAddressable;
// CameraDirectorCore.CanEvaluateDeterministically checks both). Over the live interpolation sampler a time-pure
// director is still only right at "now": a time outside the current two-snapshot window comes back clamped to
// the nearest snapshot, not refused. T75's capture path therefore needs a demo-time-addressable sampler (one
// that seeks the replay's recorded frames), not the live adapter. Interactive directors (free fly, the damped follow chase) carry state across frames and
// say so; the host and the capture path can then refuse to use them where determinism is required.
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net.Camera;

/// <summary>[T77] What a sampled entity is, coarsely — enough for a director to pick subjects.</summary>
public enum CameraEntityKind : byte
{
    Other = 0,
    Player = 1,
    Projectile = 2,
    Item = 3,
}

/// <summary>[T77] One entity a director may consider, as listed by <see cref="IEntitySampler.GetEntities"/>.</summary>
public readonly record struct CameraEntity(int Id, CameraEntityKind Kind, int Team, bool IsDead);

/// <summary>
/// [T77] An entity's pose at one instant. <see cref="Origin"/> is the entity origin (feet for a player — add the
/// eye height yourself). <see cref="ViewAngles"/> is set only when the source really knows where that entity
/// is LOOKING (the live spectatee today; every recorded player once demo format v3 records view angles, spec
/// §15) — body <see cref="Angles"/> are a poor substitute for a first-person view, so it is kept separate.
/// </summary>
public readonly record struct EntityPose(Vector3 Origin, Vector3 Angles, Vector3? ViewAngles = null);

/// <summary>
/// [T77] The entity half of the world a director sees. Implemented over the client's interpolated entity
/// stream (<see cref="InterpolatedEntitySampler"/>), the legacy session, and test fakes.
/// </summary>
public interface IEntitySampler
{
    /// <summary>Clear <paramref name="into"/> and fill it with every entity the source currently knows, in
    /// ascending id order (a stable order, so cycling and tie-breaks are reproducible).</summary>
    void GetEntities(List<CameraEntity> into);

    /// <summary>
    /// Sample entity <paramref name="id"/> at <paramref name="time"/> on the entity render clock. Returns false
    /// when the entity is unknown or has no sample — a director must treat that as "not here right now" (it may
    /// come back: a seek to before a spawn, a PVS-culled player), never as "gone for good".
    /// <para>The range of times a sampler answers CORRECTLY is <see cref="IsTimeAddressable"/>'s business: a
    /// non-addressable sampler still returns true for a time outside its window, with the pose clamped to the
    /// nearest sample it holds.</para>
    /// </summary>
    bool TrySample(int id, double time, out EntityPose pose);

    /// <summary>
    /// True when <see cref="TrySample"/> answers correctly for ANY time (a sampler over recorded demo frames, a
    /// scripted test fake): what a deterministic capture needs. False when it only answers for "now" — the live
    /// <see cref="InterpolatedEntitySampler"/> holds the previous and current snapshot per entity, so a time
    /// before the previous one returns the previous pose and a time past the current one the (slightly
    /// extrapolated) current pose. Interactive directors that only ever ask for ctx.Time do not care.
    /// </summary>
    bool IsTimeAddressable { get; }
}

/// <summary>
/// [T77] A camera trace result. <see cref="EndPos"/> is in the frame the trace ENDED in: when the trace crossed
/// warpzones (<see cref="ZonesCrossed"/> &gt; 0) that is the far side, and <see cref="Transform"/> carries
/// directions from the start frame into it (QC <c>WarpZone_trace_transform</c>).
/// </summary>
public readonly record struct CameraTraceResult(
    float Fraction,
    Vector3 EndPos,
    Vector3 PlaneNormal,
    bool StartSolid,
    bool AllSolid,
    int ZonesCrossed,
    WarpzoneTransformChain Transform)
{
    /// <summary>A trace that hit nothing and crossed nothing — also what a world with no collision answers.</summary>
    public static CameraTraceResult Miss(Vector3 end)
        => new(1f, end, Vector3.Zero, false, false, 0, WarpzoneTransformChain.Identity);

    public bool Hit => Fraction < 1f;
}

/// <summary>
/// [T77] The static-world half of what a director sees: world-only traces (they never hit players — a camera is
/// not a projectile), point contents, and PVS. PVS is optional: <c>.vmap</c> maps and unvised BSPs have none,
/// and every PVS query then degrades to "visible" / "unknown" rather than failing, so a director written for
/// rooms (T79) falls back to traces on those maps.
/// </summary>
public interface IWorldQuery
{
    /// <summary>World-only line trace. Warpzone-aware when the world has warpzones.</summary>
    CameraTraceResult TraceLine(Vector3 start, Vector3 end);

    /// <summary>World-only box sweep. Warpzone-aware when the world has warpzones.</summary>
    CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end);

    /// <summary>QC <c>pointcontents</c> (SUPERCONTENTS bits); 0 (empty) when the world has no collision.</summary>
    int PointContents(Vector3 point);

    /// <summary>True when the map carries real PVS data. False on <c>.vmap</c> and unvised maps.</summary>
    bool HasPvs { get; }

    /// <summary>The BSP leaf containing the point, or −1 when there is no BSP tree (e.g. a <c>.vmap</c>).</summary>
    int LeafAt(Vector3 point);

    /// <summary>The PVS cluster containing the point, or −1 (no PVS, or the point is in solid).</summary>
    int ClusterAt(Vector3 point);

    /// <summary>Whether cluster <paramref name="to"/> is potentially visible from <paramref name="from"/>.
    /// True when there is no PVS or either cluster is −1 (conservative: never a false "hidden").</summary>
    bool ClustersVisible(int from, int to);

    /// <summary>Whether <paramref name="b"/> is potentially visible from <paramref name="a"/> (QC
    /// <c>checkpvs</c>). True when there is no PVS.</summary>
    bool PointsPotentiallyVisible(Vector3 a, Vector3 b);
}

/// <summary>
/// [T77] The user's camera input for one frame, already scaled to Quake degrees / normalised axes by the input
/// source. Interactive directors read it; time-pure directors must ignore it. The look deltas are zero unless the
/// mouse is captured; <see cref="Active"/> gates MOVEMENT only (false while the console is open or the game is
/// paused), matching the old spectator camera, which kept mouse look live in those states.
/// </summary>
public readonly record struct CameraInput(
    float LookPitchDelta,
    float LookYawDelta,
    float MoveForward,
    float MoveSide,
    float MoveUp,
    bool Fast,
    bool Active)
{
    public static CameraInput None => default;
}

/// <summary>
/// [T77] Everything a director may read for one evaluation. <see cref="Time"/> is the entity render clock (the
/// time the renderer draws remote models at and the sampler interpolates at — on a native replay this stamp
/// advances even when the demo pauses or rewinds); <see cref="Dt"/> is the real frame
/// delta for interactive smoothing. <see cref="FollowedId"/> is the host's shared "who are we watching" (0 = no
/// one): the live spectatee on a normal server, the F-cycled player in a replay.
/// </summary>
public readonly struct CameraContext
{
    public readonly double Time;
    public readonly float Dt;
    public readonly IEntitySampler Sampler;
    public readonly IWorldQuery World;
    public readonly int FollowedId;
    public readonly CameraInput Input;

    public CameraContext(double time, float dt, IEntitySampler sampler, IWorldQuery world, int followedId = 0,
        CameraInput input = default)
    {
        Time = time;
        Dt = dt;
        Sampler = sampler;
        World = world;
        FollowedId = followedId;
        Input = input;
    }

    public CameraContext WithFollowedId(int id) => new(Time, Dt, Sampler, World, id, Input);
}

/// <summary>
/// [T77] A camera director: something that decides where the camera is. The host (CameraDirectorCore /
/// game CameraDirectorHost) owns exactly one active director, calls <see cref="Enter"/> when it takes over,
/// <see cref="Evaluate"/> once per frame, and <see cref="Exit"/> when it is replaced.
/// </summary>
public interface ICameraDirector
{
    /// <summary>Stable lower-case name — the <c>cl_camera_director</c> value that selects it.</summary>
    string Name { get; }

    /// <summary>True when <see cref="Evaluate"/> is a pure function of (ctx.Time, sampler, world) — see the
    /// purity note at the top of this file. Required of anything a deterministic capture drives.</summary>
    bool IsTimePure { get; }

    /// <summary>
    /// The director takes over. <paramref name="from"/> is the pose on screen at that moment (null on the very
    /// first frame) so an interactive director can continue from it — free fly starts where the camera was.
    /// </summary>
    void Enter(in CameraContext ctx, ViewPose? from);

    /// <summary>The director is being replaced or the host is shutting down.</summary>
    void Exit();

    /// <summary>
    /// The pose for this frame, or null for "no opinion" (the host then holds the last pose). After the call,
    /// <see cref="WantsCut"/> says whether this pose is a hard cut (a jump the viewer should not see blended).
    /// </summary>
    ViewPose? Evaluate(in CameraContext ctx);

    /// <summary>Set by the last <see cref="Evaluate"/>: the pose it returned is discontinuous on purpose (a new
    /// shot, a target re-acquired after its grace, a teleport). The host drops any blend in progress and raises
    /// its <see cref="CameraDirectorCore.Cut"/> event — a PRESENTATION signal only (see the boundary note on that
    /// event): a camera cut never clears replay transients.</summary>
    bool WantsCut { get; }

    /// <summary>
    /// True when the poses this director produces sit AT the followed entity's own eye (a first-person follow, a
    /// demo's recorded view), so everything that belongs to that eye — the weapon viewmodel, the zoom reticle, the
    /// hook rope's gun origin — stays attached and the subject's own body stays hidden. False for every camera
    /// that looks at the scene from elsewhere (free fly, chase, action camera, camera paths). Declared explicitly
    /// by each director rather than assumed: the live seam keys <c>NetGame.CameraDetachedFromEye</c> on it
    /// (<see cref="CameraDirectorCore.DetachedFromEye"/>).
    /// </summary>
    bool IsFirstPerson { get; }

    /// <summary>
    /// The REPLAY TIMELINE jumped (a seek, a backward step — demo-replay spec §7; raised by the replay core through
    /// <see cref="CameraDirectorCore.NotifyTimelineDiscontinuity"/>). The world the sampler reports is no longer a
    /// continuation of the last frame, so a director that carries state across frames must not smooth or grace
    /// across it: Follow cuts on its next sample instead of gliding or treating the gap as a packet drop.
    /// Time-pure directors have nothing to reset and implement it as a no-op. This is the INBOUND half of the
    /// replay/camera boundary; the outbound half (a camera cut) never reaches the replay core.
    /// </summary>
    void OnTimelineDiscontinuity();
}

/// <summary>[T77] A sampler with no entities — what a host uses before a client exists, and a test default.</summary>
public sealed class EmptyEntitySampler : IEntitySampler
{
    public static readonly EmptyEntitySampler Instance = new();

    public void GetEntities(List<CameraEntity> into) => into.Clear();

    /// <summary>Nothing at every time is a correct answer for every time.</summary>
    public bool IsTimeAddressable => true;

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        pose = default;
        return false;
    }
}
