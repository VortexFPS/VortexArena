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
//      to free fly permanently, so a backward seek silently lost the player you were watching.
//   4. A target that jumps (a seek, a teleporter, a respawn, the re-acquire above) is a cut, not a glide — the
//      old glide dragged the camera through the level for a quarter second after every seek (bug list #8).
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

    private SpectatorLook _look;
    private int _targetId;
    private bool _hasPivot;
    private Vector3 _pivot;          // last known eye of the target (held while it is lost)
    private Vector3 _smoothedGoal;   // the damped, UNTRACED chase goal
    private bool _wantsCut;

    public string Name => DirectorName;
    public bool IsTimePure => false;
    public bool WantsCut => _wantsCut;

    /// <summary>A chase camera: it looks at the target from behind, never through its eye.</summary>
    public bool IsFirstPerson => false;

    /// <summary>True while the followed id has no sample (held at its last known spot, waiting for it to return).</summary>
    public bool TargetLost { get; private set; }

    /// <summary>The id this director is currently tracking (0 = none).</summary>
    public int TargetId => _targetId;

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        if (from is { } p)
            _look.Seed(p.Angles);
        // A fresh take-over snaps onto the target; the host presents the move as its own blend or cut.
        _targetId = 0;
        _hasPivot = false;
        TargetLost = false;
    }

    public void Exit() { }

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        _wantsCut = false;
        float dt = Math.Max(0f, ctx.Dt);
        _look.Apply(ctx.Input);

        int id = ctx.FollowedId;
        if (id == 0)
        {
            _targetId = 0;
            _hasPivot = false;
            TargetLost = false;
            return null;
        }

        bool newTarget = id != _targetId;
        if (newTarget)
        {
            // A different player: snap onto them (the host blends a target switch it initiated).
            _targetId = id;
            _hasPivot = false;
            TargetLost = false;
        }

        Vector3 angles = _look.Angles;
        var aim = new ViewPose(Vector3.Zero, angles);
        Vector3 forward = aim.Forward;

        bool snap = !_hasPivot;
        if (ctx.Sampler.TrySample(id, ctx.Time, out EntityPose pose))
        {
            Vector3 eye = pose.Origin + new Vector3(0f, 0f, EyeHeight);
            if (TargetLost)
            {
                // Re-acquired after an absence: it is almost certainly somewhere else now — cut to it.
                snap = true;
                _wantsCut = true;
                TargetLost = false;
            }
            else if (_hasPivot)
            {
                float limit = TeleportDistance + TeleportSpeed * dt;
                if (Vector3.DistanceSquared(eye, _pivot) > limit * limit)
                {
                    snap = true;
                    _wantsCut = true;
                }
            }
            _pivot = eye;
            _hasPivot = true;
        }
        else
        {
            if (!_hasPivot)
                return null; // never seen: nothing to look at yet; the host holds the current pose
            TargetLost = true;   // hold at the last known eye and keep orbiting with the mouse
        }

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
}
