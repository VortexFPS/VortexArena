// Camera core (T77) — the replay spectator's two interactive modes, as directors.
//
// Design note. These are the FreeFly and Follow modes that used to live inline in game/client/SpectatorCamera.cs
// ([T65], demo-replay spec §8), moved behind ICameraDirector so the host can swap them for camera paths (T75), the
// action camera (T79) or a mod camera without the spectator code knowing. Their behaviour is unchanged — same
// speeds, same chase offsets, same critically-damped glide (rate 12/s) — except for the four fixes T77 asked for:
//
//   1. Follow samples its target at ctx.Time, the entity render clock the host passes — the same clock the
//      renderer draws remote models at (ClientNet.RemoteRenderTime) — so pivot and model come from one lerp and
//      the camera neither leads nor trails its subject. (Today that clock equals LatestServerTime, which is what
//      the old inline follow hard-coded; the director no longer hard-codes any clock.)
//   2. Follow places the camera with ChasePlacement (the traced pull-back the live event-chase uses), warpzone-
//      aware through the IWorldQuery, instead of floating through walls.
//   3. A follow target that disappears (seek to before its spawn, PVS cull, death gib) is HELD, not dropped: the
//      camera waits at the last known spot and re-acquires the same id when it returns. The old code fell back
//      to free fly permanently, so a backward seek silently lost the player you were watching. A SHORT gap (a
//      frame or two at a PVS edge, a lost packet) is not a cut: within FollowDirector.ReacquireGrace
//      (cl_camera_follow_grace, 0.5 s) the same id re-attaches with the ordinary damped glide; only a gap past
//      the grace, a timeline discontinuity (OnTimelineDiscontinuity) or a far jump re-acquires with a cut.
//   4. A target that jumps (a seek, a teleporter, a respawn, the late re-acquire above) is a cut, not a glide —
//      the old glide dragged the camera through the level for a quarter second after every seek (bug list #8).
//
// Both are interactive (they integrate input and carry smoothing state), so IsTimePure is false; a scripted
// capture uses a time-pure director instead (cinematic spec §6).
using System;
using System.Numerics;

namespace VortexArena.Net.Camera;

/// <summary>The yaw/pitch the user steers with the mouse, shared in shape by both spectator directors.</summary>
internal struct SpectatorLook
{
    public float Pitch; // Quake view pitch, positive = down, clamped to ±89
    public float Yaw;

    public void Seed(Vector3 angles)
    {
        Pitch = Math.Clamp(ViewPose.Wrap180(angles.X), -89f, 89f);
        Yaw = ViewPose.Wrap180(angles.Y);
    }

    public void Apply(in CameraInput input)
    {
        Yaw = ViewPose.Wrap180(Yaw + input.LookYawDelta);
        Pitch = Math.Clamp(Pitch + input.LookPitchDelta, -89f, 89f);
    }

    public readonly Vector3 Angles => new(Pitch, Yaw, 0f);
}

/// <summary>
/// [T77] Free flight: fly along the view with the movement binds (Shift = fast rung, jump/crouch = up/down),
/// mouse look; the eye glides critically damped toward the integrated goal.
/// </summary>
public sealed class FreeFlyDirector : ICameraDirector
{
    public const string DirectorName = "freefly";

    /// <summary>Base speed in Quake units/second (the observer free-flight ballpark).</summary>
    public float MoveSpeed { get; set; } = 500f;

    /// <summary>Speed multiplier while Fast is held.</summary>
    public float FastMultiplier { get; set; } = 3f;

    /// <summary>Per-second exponential smoothing rate for the eye position (higher = tighter).</summary>
    public float SmoothingRate { get; set; } = 12f;

    private SpectatorLook _look;
    private Vector3 _goal;
    private Vector3 _pos;
    private bool _seeded;

    public string Name => DirectorName;
    public bool IsTimePure => false;
    public bool WantsCut => false;
    public bool IsFirstPerson => false;

    /// <summary>The viewer flies where they like; a timeline jump moves the world, not this camera.</summary>
    public void OnTimelineDiscontinuity() { }

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        if (from is { } p)
        {
            _goal = _pos = p.Origin;
            _look.Seed(p.Angles);
            _seeded = true;
        }
    }

    public void Exit() { }

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        float dt = Math.Max(0f, ctx.Dt);
        CameraInput input = ctx.Input;
        _look.Apply(input); // look deltas are already zero unless the mouse is captured
        if (input.Active)
        {
            var aim = new ViewPose(Vector3.Zero, _look.Angles);
            aim.GetAxes(out Vector3 forward, out Vector3 right, out _);
            Vector3 wish = forward * Math.Clamp(input.MoveForward, -1f, 1f)
                         + right * Math.Clamp(input.MoveSide, -1f, 1f)
                         + Vector3.UnitZ * Math.Clamp(input.MoveUp, -1f, 1f);
            if (wish.LengthSquared() > 1f)
                wish = Vector3.Normalize(wish);
            float speed = MoveSpeed * (input.Fast ? FastMultiplier : 1f);
            _goal += wish * speed * dt;
        }

        if (!_seeded)
        {
            _pos = _goal;
            _seeded = true;
        }
        else
        {
            // Critically-damped glide toward the goal (frame-rate independent) — the "no jarring cuts" contract.
            float blend = 1f - MathF.Exp(-SmoothingRate * dt);
            _pos = Vector3.Lerp(_pos, _goal, blend);
        }
        return new ViewPose(_pos, _look.Angles);
    }
}

/// <summary>
/// [T77] Chase-follow the host's <see cref="CameraContext.FollowedId"/>: sit <see cref="ChaseDistance"/> behind the
/// view direction from the target's head and <see cref="ChaseHeight"/> above it, mouse look orbits, traced so it
/// stops short of walls.
/// </summary>
public sealed class FollowDirector : ICameraDirector
{
    public const string DirectorName = "follow";

    /// <summary>Quake units behind the followed player.</summary>
    public float ChaseDistance { get; set; } = 160f;

    /// <summary>Lift above the target's eye while orbiting.</summary>
    public float ChaseHeight { get; set; } = 24f;

    /// <summary>Xonotic PL_VIEW_OFS z — aim at the head, not the feet.</summary>
    public float EyeHeight { get; set; } = 35f;

    /// <summary>Per-second exponential smoothing rate for the (untraced) chase goal.</summary>
    public float SmoothingRate { get; set; } = 12f;

    /// <summary>
    /// A frame-to-frame pivot move beyond <c>TeleportDistance + TeleportSpeed·dt</c> is a jump (seek, teleporter,
    /// respawn) and cuts instead of gliding. 256 qu + 3000 qu/s clears the fastest bunny-hop at any frame rate.
    /// </summary>
    public float TeleportDistance { get; set; } = 256f;
    public float TeleportSpeed { get; set; } = 3000f;

    /// <summary>The <c>cl_camera_follow_grace</c> default, seconds.</summary>
    public const float DefaultReacquireGraceSeconds = 0.5f;

    /// <summary>
    /// How long (seconds of real frame time) a lost target may stay away and still re-attach WITHOUT a cut — a
    /// player blinking out for a frame or two at a PVS edge or across a packet gap. Within it the camera holds
    /// the last pose and, when the same id returns, glides back onto it with the ordinary damping (still subject
    /// to the teleport test, its allowance widened by the gap). Past it the return is a cut, as is any return
    /// after <see cref="OnTimelineDiscontinuity"/>. Read every frame (the game wires <c>cl_camera_follow_grace</c>);
    /// negative or NaN reads as 0 (every re-acquire cuts).
    /// </summary>
    public Func<float> ReacquireGrace { get; set; } = static () => DefaultReacquireGraceSeconds;

    /// <summary>
    /// [T76] How long after <see cref="OnTimelineDiscontinuity"/> the camera sits exactly on its goal instead of
    /// gliding (seconds of frame time). The replay's discontinuity marker and the teleported entity poses are in
    /// flight together, so the marker can land a snapshot or two before the target's post-seek pose: the first
    /// sample after the seek may still be the old spot, and the real jump arrives a frame later. Without the hold
    /// a jump shorter than the teleport test would glide there through walls. Short enough that it never reads as
    /// the camera locking up. (This was SpectatorCamera.CutHoldSeconds before the camera core.)
    /// </summary>
    public const float CutHoldSeconds = 0.25f;

    private SpectatorLook _look;
    private int _targetId;
    private bool _hasPivot;
    private Vector3 _pivot;          // last known eye of the target (held while it is lost)
    private Vector3 _smoothedGoal;   // the damped, UNTRACED chase goal
    private bool _wantsCut;
    private float _lostFor;          // real seconds the current target has been without a sample
    private bool _timelineJumped;    // a replay seek since the last sample: the next sample cuts
    private float _cutHoldLeft;      // seconds left of the post-seek snap hold (CutHoldSeconds)

    public string Name => DirectorName;
    public bool IsTimePure => false;
    public bool WantsCut => _wantsCut;

    /// <summary>The view the viewer asked for: true = the target's own eye, along the view angles they had; false
    /// (the default) = the orbiting chase camera. Read every frame, so a key can switch while following.</summary>
    public Func<bool> FirstPerson { get; set; } = static () => false;

    /// <summary>Whether a player is a corpse. First person steps out to the orbit then, as the game's death camera
    /// does: a dead player's eye shows the floor.</summary>
    public Func<int, bool> IsDead { get; set; } = static _ => false;

    /// <summary>Whether a player is crouching (their eye is lower).</summary>
    public Func<int, bool> IsCrouched { get; set; } = static _ => false;

    /// <summary>The viewer's fov for the first-person view (0 = the host's own).</summary>
    public Func<float> FirstPersonFov { get; set; } = static () => 0f;

    /// <summary>Xonotic PL_CROUCH_VIEW_OFS z.</summary>
    public float CrouchEyeHeight { get; set; } = 20f;

    private bool _atEye;             // the last pose was the target's own eye
    private float _eyeHeight;        // first person: the eased standing/crouched eye height
    private ViewPose _lastEyePose;   // first person: held while the target is lost

    /// <summary>True while the pose is the target's own eye (<see cref="FirstPerson"/>, and they are alive).</summary>
    public bool IsFirstPerson => _atEye;

    /// <summary>A replay seek moved the world: the next sample of the target is a cut, whatever the grace says —
    /// a target that vanished because of the seek did not blink out at a PVS edge.</summary>
    public void OnTimelineDiscontinuity()
    {
        _timelineJumped = true;
        _cutHoldLeft = CutHoldSeconds;
    }

    /// <summary>True while the post-seek snap hold (<see cref="CutHoldSeconds"/>) is running.</summary>
    public bool HoldingCut => _cutHoldLeft > 0f;

    /// <summary>True while the followed id has no sample (held at its last known spot, waiting for it to return).</summary>
    public bool TargetLost { get; private set; }

    /// <summary>Real seconds the target has been lost (0 while it is seen).</summary>
    public float LostSeconds => TargetLost ? _lostFor : 0f;

    /// <summary>The id this director is currently tracking (0 = none).</summary>
    public int TargetId => _targetId;

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        if (from is { } p)
            _look.Seed(p.Angles);
        // A fresh take-over snaps onto the target; the host presents the move as its own blend or cut.
        _targetId = 0;
        _hasPivot = false;
        _atEye = false;
        TargetLost = false;
        _lostFor = 0f;
        _timelineJumped = false;
        _cutHoldLeft = 0f;
    }

    public void Exit() { }

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        _wantsCut = false;
        float dt = Math.Max(0f, ctx.Dt);
        _look.Apply(ctx.Input);
        bool holding = _cutHoldLeft > 0f;
        if (holding)
            _cutHoldLeft = Math.Max(0f, _cutHoldLeft - dt);

        int id = ctx.FollowedId;
        if (id == 0)
        {
            _targetId = 0;
            _hasPivot = false;
            _atEye = false;
            TargetLost = false;
            return null;
        }

        bool newTarget = id != _targetId;
        if (newTarget)
        {
            // A different player: snap onto them. Not a WantsCut on purpose — FollowedId only changes through the
            // host (F in a replay, the server's spectatee live), and the host presents that change as its own
            // blend from the frozen pose; a WantsCut here would cancel that glide.
            _targetId = id;
            _hasPivot = false;
            TargetLost = false;
            _lostFor = 0f;
        }

        bool snap = !_hasPivot;
        bool wasAtEye = _atEye;
        bool wantEye = FirstPerson() && !IsDead(id);
        if (ctx.Sampler.TrySample(id, ctx.Time, out EntityPose pose))
        {
            Vector3 eye = pose.Origin + new Vector3(0f, 0f, EyeHeight);
            if (_hasPivot)
            {
                // How long the target was away (this frame included) — 0 + dt when it never left.
                float gap = (TargetLost ? _lostFor : 0f) + dt;
                float grace = ReacquireGrace();
                bool lateReturn = TargetLost && !(gap <= grace); // NaN grace → late
                float limit = TeleportDistance + TeleportSpeed * gap;
                bool jumped = Vector3.DistanceSquared(eye, _pivot) > limit * limit;
                if (_timelineJumped || lateReturn || jumped)
                {
                    // A seek, an absence past the grace (it is almost certainly somewhere else now), or a jump
                    // (teleporter, respawn): cut straight to it. A return within the grace and within reach
                    // re-attaches with the glide below instead — a PVS-edge blink must not cut.
                    snap = true;
                    _wantsCut = true;
                }
                else if (holding)
                {
                    // Inside the post-seek hold: sit on the goal, no glide. A far move here is the seek's real jump
                    // arriving a snapshot after the marker, so present it as a cut too.
                    snap = true;
                    if (Vector3.DistanceSquared(eye, _pivot) > TeleportDistance * TeleportDistance)
                        _wantsCut = true;
                }
            }
            else if (_timelineJumped)
            {
                // A seek landed before this target's first sample (e.g. F then HOME in the same frame): the host is
                // still blending from the pre-seek pose, and that glide would drag the view through the level.
                _wantsCut = true;
            }
            _timelineJumped = false;
            TargetLost = false;
            _lostFor = 0f;
            _pivot = eye;
            _hasPivot = true;
            if (wantEye)
                return AtEye(id, pose, dt, cut: !wasAtEye || newTarget || snap);
        }
        else
        {
            if (!_hasPivot)
                return null; // never seen: nothing to look at yet; the host holds the current pose
            // Hold at the last known eye and keep orbiting with the mouse; count the absence toward the grace.
            _lostFor = TargetLost ? _lostFor + dt : dt;
            TargetLost = true;
            if (wantEye && wasAtEye)
                return _lastEyePose;
        }
        if (wasAtEye)
        {
            // Out of the eye (the viewer's key, or the player died): straight behind them, looking where they looked.
            _atEye = false;
            snap = true;
            _wantsCut = true;
        }

        Vector3 angles = _look.Angles;
        var aim = new ViewPose(Vector3.Zero, angles);
        Vector3 forward = aim.Forward;

        Vector3 desired = _pivot - forward * ChaseDistance + new Vector3(0f, 0f, ChaseHeight);
        if (snap)
            _smoothedGoal = desired;
        else
        {
            float blend = 1f - MathF.Exp(-SmoothingRate * dt);
            _smoothedGoal = Vector3.Lerp(_smoothedGoal, desired, blend);
        }

        // Trace from the head to the damped goal so the camera never rests inside a wall, whatever the glide does.
        return ChasePlacement.Place(ctx.World, _pivot, _smoothedGoal, angles);
    }

    /// <summary>The target's own view: their eye, along their recorded view angles (the body's yaw when there are
    /// none: a v2 demo). The orbit's look follows along, so leaving first person starts behind them.</summary>
    private ViewPose AtEye(int id, in EntityPose pose, float dt, bool cut)
    {
        if (cut)
            _wantsCut = true;
        float height = IsCrouched(id) ? CrouchEyeHeight : EyeHeight;
        _eyeHeight = cut || _wantsCut ? height : height + (_eyeHeight - height) * MathF.Exp(-EyeHeightRate * dt);
        Vector3 view = pose.ViewAngles is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y)
            ? v : new Vector3(0f, pose.Angles.Y, 0f);
        _look.Seed(view);
        _atEye = true;
        return _lastEyePose = new ViewPose(pose.Origin + new Vector3(0f, 0f, _eyeHeight), _look.Angles, FirstPersonFov());
    }

    private const float EyeHeightRate = 20f; // per second: a crouch eases over about a tenth of a second
}
