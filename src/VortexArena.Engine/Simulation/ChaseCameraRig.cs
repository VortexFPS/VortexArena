using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Engine.Simulation;

/// <summary>What a camera collision trace struck (the part of a trace result the camera needs).</summary>
public readonly record struct CameraHit(Vector3 EndPos, float Fraction, bool StartSolid, Vector3 PlaneNormal);

/// <summary>Moves the box <paramref name="mins"/>..<paramref name="maxs"/> from start to end against the level.</summary>
public delegate CameraHit CameraSweep(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end);

/// <summary>The player's third-person camera settings, one field per <c>chase_*</c> cvar.</summary>
public record struct ChaseCameraSettings
{
    public const float DefaultBack = 48f, DefaultUp = 24f, DefaultRight = 18f, DefaultTransitionSpeed = 10f;

    /// <summary><c>chase_back</c>, <c>chase_up</c>, <c>chase_right</c>: how far the camera sits from the eye.</summary>
    public float Back, Up, Right;

    /// <summary><c>chase_shoulder</c>: which side <see cref="Right"/> is measured to; negative is left.</summary>
    public float Shoulder;

    /// <summary><c>chase_smooth</c>: ease back out after a wall, and soften small jolts of the player's path.</summary>
    public bool Smooth;

    /// <summary><c>chase_transition_speed</c>: how fast the view glides between eye and camera; 0 cuts.</summary>
    public float TransitionSpeed;

    /// <summary><c>chase_dynamic_fov</c>: pull back and widen the view a little at high speed.</summary>
    public bool Dynamic;

    /// <summary><c>chase_zoom_pullin</c>: move closer over the shoulder while zooming.</summary>
    public bool ZoomPullIn;

    public static ChaseCameraSettings Default => new()
    {
        Back = DefaultBack, Up = DefaultUp, Right = DefaultRight, Shoulder = 1f,
        Smooth = true, TransitionSpeed = DefaultTransitionSpeed, Dynamic = true, ZoomPullIn = true,
    };
}

/// <summary>What the rig needs to know about this frame. Quake space, angles in degrees.</summary>
public record struct ChaseCameraFrame
{
    public Vector3 Eye;
    public Vector3 Angles;
    public Vector3 Velocity;

    /// <summary>0 unzoomed, 1 fully zoomed.</summary>
    public float ZoomFraction;

    /// <summary>The view should be outside the player (false while gliding back to first person).</summary>
    public bool ThirdPerson;

    public float DeltaTime;
}

/// <summary>Where the camera goes this frame.</summary>
/// <param name="Position">The camera's position, clear of the level.</param>
/// <param name="Blend">0 at the eye, 1 at the third-person position.</param>
/// <param name="FrustumScale">Multiplies the view frustum's width (1 = the player's own field of view).</param>
/// <param name="EyeDistance">How far the camera is from the eye.</param>
/// <param name="FullDistance">How far it would be with nothing in the way.</param>
public readonly record struct ChaseCameraPose(
    Vector3 Position, float Blend, float FrustumScale, float EyeDistance, float FullDistance);

/// <summary>
/// The over-the-shoulder third-person camera: where it wants to be, how it gets there, and what stops it.
/// It has no engine dependency; the level is reached only through a <see cref="CameraSweep"/>.
///
/// <para>The camera is placed by separate box sweeps: eye to (lagging) pivot, up, sideways to the shoulder, then
/// back along the view. A wall beside the player therefore shortens only the sideways leg and a wall behind only
/// the backward one. Each leg shortens at once and lengthens gradually, so the camera is never inside a wall and
/// never jumps outward. The glide between first and third person scales all legs together, which moves the camera
/// on the straight line between the two while every step stays collision-checked.</para>
/// </summary>
public sealed class ChaseCameraRig
{
    /// <summary>Half the camera's collision box: more than the near plane reaches at any field of view.</summary>
    public const float Padding = 8f;

    /// <summary>Seconds a full right-to-left shoulder swap takes.</summary>
    public const float ShoulderSwapTime = 0.16f;

    /// <summary>The blend from which the player's body is drawn and the first-person gun is not.</summary>
    public const float BodyBlend = 0.35f;

    private const float EaseOutRate = 7f;            // per second, after an obstruction clears
    private const float LagRate = 18f;               // per second, the pivot's follow rate
    private const float LagHorizontal = 5f, LagVertical = 8f;
    private const float SpeedRate = 4f;              // per second, the averaged speed's follow rate
    private const float SpeedStart = 450f, SpeedFull = 1300f;
    private const float SpeedPullBack = 0.22f, SpeedWiden = 0.07f;
    private const float ZoomBack = 0.55f, ZoomUp = 0.7f, ZoomRight = 0.85f;
    private const float MinZoomBack = 20f;
    private const float BlendSnap = 0.004f;
    private const float MaxStep = 0.1f;

    private static readonly Vector3 PadMins = new(-Padding), PadMaxs = new(Padding);

    private bool _started;
    private float _shoulder;   // -1 (left) .. 1 (right), moving at a constant rate; ShoulderSide eases it
    private float _upFree = 1f, _rightFree = 1f, _backFree = 1f;
    private Vector3 _pivot;
    private float _speed;

    /// <summary>0 at the eye, 1 at the third-person position.</summary>
    public float Blend { get; private set; }

    /// <summary>The eased shoulder: 1 right, -1 left, between them during a swap.</summary>
    public float ShoulderSide => Ease((_shoulder + 1f) * 0.5f) * 2f - 1f;

    /// <summary>Whether the rig still has a say in the view: third person is wanted, or the glide home is not over.</summary>
    public bool Engaged(bool thirdPerson) => thirdPerson || Blend > 0f;

    /// <summary>Another camera has the view: be at one end already when the rig gets it back.</summary>
    public void Reset(bool thirdPerson)
    {
        Blend = thirdPerson ? 1f : 0f;
        _started = false;
    }

    public ChaseCameraPose Update(in ChaseCameraSettings settings, in ChaseCameraFrame frame, CameraSweep? sweep)
    {
        float dt = float.IsFinite(frame.DeltaTime) ? Math.Clamp(frame.DeltaTime, 0f, MaxStep) : 0f;
        float shoulderTarget = settings.Shoulder < 0f ? -1f : 1f;
        float speed = MathF.Sqrt(frame.Velocity.X * frame.Velocity.X + frame.Velocity.Y * frame.Velocity.Y);
        if (!float.IsFinite(speed)) speed = 0f;

        if (!_started)
        {
            _started = true;
            _shoulder = shoulderTarget;
            _pivot = frame.Eye;
            _speed = speed;
            _upFree = _rightFree = _backFree = 1f;
        }

        Blend = StepBlend(Blend, frame.ThirdPerson, settings.TransitionSpeed, dt);
        _shoulder = MoveToward(_shoulder, shoulderTarget, 2f / ShoulderSwapTime * dt);
        _speed += (speed - _speed) * Approach(SpeedRate, dt);
        float rush = settings.Dynamic ? SpeedFactor(_speed) : 0f;

        (float back, float up, float right) = Offsets(settings, frame.ZoomFraction, rush);
        right *= ShoulderSide;
        float full = MathF.Sqrt(back * back + up * up + right * right);
        if (Blend <= 0f)
        {
            _pivot = frame.Eye;
            _upFree = _rightFree = _backFree = 1f;
            return new ChaseCameraPose(frame.Eye, 0f, 1f, 0f, full);
        }

        QMath.AngleVectors(new Vector3(frame.Angles.X, frame.Angles.Y, 0f),
            out Vector3 forward, out Vector3 rightDir, out _);

        Vector3 position = frame.Eye;
        Vector3 lag = settings.Smooth ? StepPivot(frame.Eye, dt) : SnapPivot(frame.Eye);
        if (lag.LengthSquared() > 1e-4f)
            position = Sweep(sweep, position, position + lag * Blend);

        position = Leg(sweep, position, Vector3.UnitZ * (up * Blend), ref _upFree, settings.Smooth, dt);
        position = Leg(sweep, position, rightDir * (right * Blend), ref _rightFree, settings.Smooth, dt);
        position = Leg(sweep, position, -forward * (back * Blend), ref _backFree, settings.Smooth, dt);

        return new ChaseCameraPose(position, Blend, 1f + SpeedWiden * rush * Blend,
            Vector3.Distance(position, frame.Eye), full);
    }

    /// <summary>The camera's offsets after zoom and speed, before the shoulder's side and any wall.</summary>
    public static (float Back, float Up, float Right) Offsets(
        in ChaseCameraSettings settings, float zoomFraction, float speedFactor)
    {
        float back = Finite(settings.Back, ChaseCameraSettings.DefaultBack);
        float up = Finite(settings.Up, ChaseCameraSettings.DefaultUp);
        float right = Finite(settings.Right, ChaseCameraSettings.DefaultRight);
        back *= 1f + SpeedPullBack * Math.Clamp(Finite(speedFactor, 0f), 0f, 1f);
        if (settings.ZoomPullIn)
        {
            float zoom = Math.Clamp(Finite(zoomFraction, 0f), 0f, 1f);
            // Never closer than the shoulder itself, unless the player already plays closer than that.
            float near = MathF.Min(back, MathF.Max(MinZoomBack, back * ZoomBack));
            back += (near - back) * zoom;
            up *= 1f + (ZoomUp - 1f) * zoom;
            right *= 1f + (ZoomRight - 1f) * zoom;
        }
        return (back, up, right);
    }

    /// <summary>0 at running speed and below, 1 from the speed where the pull-back stops growing.</summary>
    public static float SpeedFactor(float speed)
        => Ease((speed - SpeedStart) / (SpeedFull - SpeedStart));

    /// <summary>One frame of the glide between first person (0) and third person (1).</summary>
    public static float StepBlend(float blend, bool thirdPerson, float speed, float dt)
    {
        float target = thirdPerson ? 1f : 0f;
        if (!(speed > 0f)) return target;
        blend += (target - blend) * Approach(speed, dt);
        return MathF.Abs(target - blend) < BlendSnap ? target : blend;
    }

    /// <summary>
    /// How opaque the viewed player's body should be for the camera's distance from the eye:
    /// 1 at a comfortable distance, <paramref name="closeAlpha"/> when a wall has pushed the camera against it.
    /// </summary>
    public static float ProximityAlpha(in ChaseCameraPose pose, float closeAlpha)
    {
        const float near = 16f, far = 40f;
        closeAlpha = Math.Clamp(closeAlpha, 0f, 1f);
        // A camera the player set this close is not "pushed": fade only below the distance they chose.
        float clear = MathF.Min(far, pose.FullDistance * 0.8f);
        if (pose.EyeDistance >= clear) return 1f;
        float start = MathF.Min(near, clear * 0.5f);
        return closeAlpha + (1f - closeAlpha) * Ease((pose.EyeDistance - start) / MathF.Max(clear - start, 0.01f));
    }

    /// <summary>
    /// Move the camera's box from <paramref name="start"/> towards <paramref name="end"/> and return where it stops.
    /// When the box does not fit at the start (the player is pressed against something), a line is used instead and
    /// the camera stops a box's half-width short of the surface.
    /// </summary>
    public static Vector3 Sweep(CameraSweep? sweep, Vector3 start, Vector3 end)
    {
        if (sweep is null) return end;
        Vector3 delta = end - start;
        float length = delta.Length();
        if (!(length > 1e-4f)) return start;

        CameraHit hit = sweep(start, PadMins, PadMaxs, end);
        if (!hit.StartSolid) return hit.EndPos;

        hit = sweep(start, Vector3.Zero, Vector3.Zero, end);
        if (hit.StartSolid) return start;
        if (hit.Fraction >= 1f) return end;
        Vector3 direction = delta / length;
        // Back off far enough along the way that the camera is Padding away from the surface itself.
        float facing = hit.PlaneNormal == Vector3.Zero ? 1f : MathF.Abs(Vector3.Dot(direction, hit.PlaneNormal));
        float travel = Vector3.Distance(start, hit.EndPos) - Padding / MathF.Max(facing, 0.2f);
        return start + direction * MathF.Max(travel, 0f);
    }

    // One leg of the rig. `free` is the fraction of the leg in use: it drops at once and recovers gradually.
    private static Vector3 Leg(CameraSweep? sweep, Vector3 start, Vector3 offset, ref float free, bool smooth, float dt)
    {
        float length = offset.Length();
        if (!(length > 1e-3f))
        {
            free = 1f;
            return start;
        }
        float open = Math.Clamp(Vector3.Distance(start, Sweep(sweep, start, start + offset)) / length, 0f, 1f);
        if (!smooth || open <= free) free = open;
        else
        {
            free += (open - free) * Approach(EaseOutRate, dt);
            if (open - free < 0.002f) free = open;
        }
        return start + offset * free;
    }

    private Vector3 StepPivot(Vector3 eye, float dt)
    {
        _pivot += (eye - _pivot) * Approach(LagRate, dt);
        Vector3 lag = _pivot - eye;
        // The clamp is what keeps this from feeling loose, and what makes a teleport harmless.
        float flat = MathF.Sqrt(lag.X * lag.X + lag.Y * lag.Y);
        if (flat > LagHorizontal)
        {
            lag.X *= LagHorizontal / flat;
            lag.Y *= LagHorizontal / flat;
        }
        lag.Z = Math.Clamp(lag.Z, -LagVertical, LagVertical);
        _pivot = eye + lag;
        return lag;
    }

    private Vector3 SnapPivot(Vector3 eye)
    {
        _pivot = eye;
        return Vector3.Zero;
    }

    // The part of the remaining way covered in dt: the same path at any frame rate.
    private static float Approach(float rate, float dt) => 1f - MathF.Exp(-rate * dt);

    private static float Ease(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float MoveToward(float value, float target, float step)
        => MathF.Abs(target - value) <= step ? target : value + MathF.Sign(target - value) * step;

    private static float Finite(float value, float fallback) => float.IsFinite(value) ? value : fallback;
}

/// <summary>
/// Aiming from a camera that is not at the player's eye. The mouse turns the camera and nothing else; these
/// functions derive the direction to send from the camera's ray, and nothing they return is ever fed back into the
/// camera, so the view cannot drift or spin.
/// </summary>
public static class ChaseAim
{
    /// <summary>The nearest, measured forward from the eye, that camera and shot may be made to meet.</summary>
    public const float MinConvergeDistance = 96f;

    /// <summary>
    /// Where along the camera's ray to start looking for a target: level with the player's eye, so that nothing
    /// between the camera and the player can be aimed at.
    /// </summary>
    public static Vector3 RayStart(Vector3 camera, Vector3 forward, Vector3 eye)
        => camera + forward * MathF.Max(0f, Vector3.Dot(eye - camera, forward));

    /// <summary>
    /// The point the shot should go through: what the camera's ray hit, or the point
    /// <see cref="MinConvergeDistance"/> ahead of the player on the same ray when the hit is nearer or behind.
    /// </summary>
    public static Vector3 Target(Vector3 camera, Vector3 forward, Vector3 eye, Vector3 hit)
    {
        float eyeDepth = Vector3.Dot(eye - camera, forward);
        float depth = Vector3.Dot(hit - camera, forward);
        if (!float.IsFinite(depth)) depth = 0f;
        return camera + forward * MathF.Max(depth, eyeDepth + MinConvergeDistance);
    }

    /// <summary>View angles that look from <paramref name="eye"/> at <paramref name="target"/>, on the same turn as
    /// <paramref name="cameraAngles"/> (yaw within half a turn of it), keeping its roll.</summary>
    public static Vector3 Angles(Vector3 eye, Vector3 target, Vector3 cameraAngles)
    {
        Vector3 d = target - eye;
        float flat = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
        if (!float.IsFinite(flat) || !float.IsFinite(d.Z) || flat + MathF.Abs(d.Z) < 1e-3f) return cameraAngles;
        float pitch = -MathF.Atan2(d.Z, flat) * (180f / MathF.PI);
        float yaw = cameraAngles.Y;
        if (flat > 0.01f)
            yaw += MathF.IEEERemainder(MathF.Atan2(d.Y, d.X) * (180f / MathF.PI) - yaw, 360f);
        return new Vector3(pitch, yaw, cameraAngles.Z);
    }

    /// <summary>
    /// Movement keys are relative to the angles they are sent with. Turn them so that, sent with
    /// <paramref name="aimYaw"/>, they still move the player relative to the camera.
    /// </summary>
    public static (float Forward, float Side) RotateMove(float forward, float side, float cameraYaw, float aimYaw)
    {
        if (forward == 0f && side == 0f || cameraYaw == aimYaw) return (forward, side);
        // Quake yaw grows to the left; side grows to the right.
        (float sin, float cos) = MathF.SinCos((aimYaw - cameraYaw) * (MathF.PI / 180f));
        return (forward * cos - side * sin, forward * sin + side * cos);
    }

    /// <summary>
    /// Whether the player's own shot stops at a corner the camera sees past.
    /// </summary>
    /// <param name="shotHit">Where the line from the eye to the target meets the level.</param>
    /// <param name="cameraHit">What the crosshair is on (the camera ray's own hit, before the minimum distance).</param>
    public static bool MuzzleBlocked(Vector3 eye, Vector3 forward, Vector3 shotHit, Vector3 cameraHit)
    {
        // Compared by depth along the view, so that a wall seen at a slant is not its own obstruction.
        float shot = Vector3.Dot(shotHit - eye, forward);
        float seen = Vector3.Dot(cameraHit - eye, forward);
        return seen - shot > MathF.Max(24f, seen * 0.1f);
    }

    /// <summary>
    /// Choose the single world-space impact point that moves the primary crosshair in third-person mode,
    /// or <c>null</c> when the primary crosshair should remain centered on screen. In converged shoulder mode,
    /// an obstructed shot moves the primary crosshair to the blocking wall instead of drawing a secondary marker.
    /// </summary>
    public static Vector3? ResolveCrosshairWorldPoint(
        bool converged,
        bool projectClassicChase,
        Vector3? classicImpact,
        Vector3? muzzleBlockedWall)
    {
        if (projectClassicChase && !converged)
            return classicImpact;
        if (converged && muzzleBlockedWall is { } wall)
            return wall;
        return null;
    }

    /// <summary>
    /// Frame-rate-independent exponential smoothing for the primary crosshair's 2D screen offset from viewport
    /// center. Snaps cleanly to <paramref name="target"/> once within <paramref name="snapEpsilon"/> pixels so
    /// settled crosshairs stop dirtied redraws and have zero subpixel jitter.
    /// </summary>
    public static Vector2 SmoothCrosshairOffset(
        Vector2 current,
        Vector2 target,
        float dt,
        float rate = 22f,
        float snapEpsilon = 0.25f)
    {
        if (!float.IsFinite(target.X) || !float.IsFinite(target.Y))
            return Vector2.Zero;
        if (!float.IsFinite(current.X) || !float.IsFinite(current.Y) || dt <= 0f || rate <= 0f)
            return target;

        Vector2 delta = target - current;
        if (delta.LengthSquared() <= snapEpsilon * snapEpsilon)
            return target;

        float alpha = 1f - MathF.Exp(-rate * dt);
        Vector2 next = current + delta * alpha;
        if ((target - next).LengthSquared() <= snapEpsilon * snapEpsilon)
            return target;
        return next;
    }

    /// <summary>
    /// Trace an aim ray from <paramref name="start"/> along <paramref name="forward"/> for up to
    /// <paramref name="range"/> units against world geometry (<paramref name="trace"/>) and
    /// <paramref name="enemies"/>, traversing linked warpzones in <paramref name="warpzones"/> up to
    /// <see cref="WarpzoneTrace.MaxZoneDepth"/>. When the ray crosses one or more portals, the final hit point
    /// (world or enemy hull) is mapped back into the starting frame via the inverse of the accumulated portal
    /// transform chain, so <see cref="Target"/>, <see cref="Angles"/>, and projected chase crosshairs converge
    /// accurately through see-through portals.
    /// </summary>
    public static Vector3 TraceRay(
        Vector3 start,
        Vector3 forward,
        float range,
        ITraceService? trace,
        MoveFilter filter,
        Entity? ignore,
        ReadOnlySpan<AimHull> enemies,
        WarpzoneManager? warpzones)
    {
        float fwdLen = forward.Length();
        if (!(fwdLen > 1e-6f) || !float.IsFinite(fwdLen) || !(range > 0f) || !float.IsFinite(range))
            return start;
        Vector3 dir = forward / fwdLen;

        // Fast path: no warpzones in the world — a single trace + enemy hull check.
        if (warpzones is null || warpzones.Zones.Count == 0)
        {
            Vector3 end = start + dir * range;
            Vector3 worldEnd = trace is not null
                ? trace.Trace(start, Vector3.Zero, Vector3.Zero, end, filter, ignore).EndPos
                : end;
            return AimHulls.Nearest(start, worldEnd, enemies);
        }

        const float exitNudge = 0.03125f;
        WarpzoneTransformChain chain = WarpzoneTransformChain.Identity;
        Vector3 segStart = start;
        Vector3 segDir = dir;
        float remaining = range;
        Warpzone? lastZone = null;

        for (int depth = 0; ; depth++)
        {
            Vector3 segEnd = segStart + segDir * remaining;
            Vector3 worldEnd = trace is not null
                ? trace.Trace(segStart, Vector3.Zero, Vector3.Zero, segEnd, filter, ignore).EndPos
                : segEnd;

            Vector3 crossPoint = worldEnd;
            Warpzone? crossedZone = depth < WarpzoneTrace.MaxZoneDepth
                ? WarpzoneTrace.FindCrossedZone(warpzones, segStart, worldEnd, lastZone, out crossPoint)
                : null;

            Vector3 segmentLimit = crossedZone is not null ? crossPoint : worldEnd;

            // Check enemy hulls along this segment before crossing the portal. On segment 0 a hull around the
            // ray origin is passed over; past a portal (depth > 0), an enemy standing right in the exit doorway
            // (entry == 0) is a valid target.
            if (AimHulls.TryNearest(segStart, segmentLimit, enemies, allowZeroEntry: depth > 0, out Vector3 hullHit))
                return chain.HasTransform ? chain.InverseTransformPoint(hullHit) : hullHit;

            if (crossedZone is null)
                return chain.HasTransform ? chain.InverseTransformPoint(worldEnd) : worldEnd;

            float traveled = Vector3.Distance(segStart, crossPoint);
            remaining -= traveled;
            chain = chain.Append(crossedZone.Transform);
            lastZone = crossedZone;

            Vector3 exitPoint = PortalAperture.Exit(crossedZone, crossPoint, Vector3.Zero, Vector3.Zero);
            segDir = crossedZone.Transform.Rotate(segDir);
            float dirLen = segDir.Length();
            if (!(dirLen > 1e-6f) || remaining <= exitNudge)
                return chain.InverseTransformPoint(exitPoint);
            segDir /= dirLen;

            segStart = exitPoint + segDir * exitNudge;
            remaining -= exitNudge;
        }
    }

    /// <summary>
    /// Trace a line segment from <paramref name="start"/> to <paramref name="end"/> through any linked
    /// warpzones in <paramref name="warpzones"/> and map the stopping point back into the starting frame.
    /// </summary>
    public static Vector3 TraceSegmentInViewerFrame(
        Vector3 start,
        Vector3 end,
        ITraceService? trace,
        MoveFilter filter,
        Entity? ignore,
        WarpzoneManager? warpzones)
    {
        if (trace is null) return end;
        WarpzoneTraceResult wzr = WarpzoneTrace.TraceWarpzone(
            trace, warpzones, start, Vector3.Zero, Vector3.Zero, end, filter, ignore);
        return wzr.Transform.HasTransform
            ? wzr.Transform.InverseTransformPoint(wzr.Trace.EndPos)
            : wzr.Trace.EndPos;
    }
}

/// <summary>The box, in world coordinates, of something the crosshair can be on.</summary>
public readonly record struct AimHull(Vector3 Mins, Vector3 Maxs);

/// <summary>
/// The boxes of the things a client can aim at. A client's own collision world has the level in it but no players,
/// monsters, turrets or vehicles, and the network stream carries their poses without their sizes.
/// </summary>
public static class AimHulls
{
    /// <summary>The collision box of a monster, turret or vehicle, known by its model; false for anything else.</summary>
    public static bool TryModelHull(string? model, out Vector3 mins, out Vector3 maxs)
    {
        (mins, maxs) = model switch
        {
            "models/monsters/zombie.dpm" => Box(18f, -25f, 47f),
            "models/monsters/spider.dpm" => Box(30f, -25f, 30f),
            "models/monsters/golem.dpm" => Box(24f, -20f, 88f),
            "models/monsters/nanomage.dpm" => Box(16f, -24f, 55f),
            "models/monsters/wyvern.dpm" => Box(30f, -48f, 30f),
            "models/turrets/base.md3" => Box(32f, 0f, 64f),
            "models/turrets/ewheel-base2.md3" => Box(32f, 0f, 48f),
            "models/turrets/tesla_base.md3" => Box(60f, 0f, 128f),
            "models/turrets/walker_body.md3" => Box(70f, 0f, 95f),
            "models/vehicles/wakizashi.dpm" => Box(60f, -20f, 20f),
            "models/vehicles/raptor.dpm" => Box(80f, 0f, 70f),
            "models/vehicles/spiderbot.dpm" => Box(75f, 10f, 125f),
            "models/vehicles/bumblebee_body.dpm" => (new Vector3(-245f, -130f, -130f), new Vector3(230f, 130f, 130f)),
            _ => default,
        };
        return maxs.X > 0f;
    }

    private static (Vector3, Vector3) Box(float half, float bottom, float top)
        => (new Vector3(-half, -half, bottom), new Vector3(half, half, top));

    /// <summary>
    /// Where a ray that would otherwise reach <paramref name="end"/> stops: on the nearest hull it enters. A hull
    /// around the start itself is passed over, since the ray cannot be aimed at what it begins inside.
    /// </summary>
    public static Vector3 Nearest(Vector3 start, Vector3 end, ReadOnlySpan<AimHull> hulls)
        => TryNearest(start, end, hulls, allowZeroEntry: false, out Vector3 hit) ? hit : end;

    /// <summary>
    /// Find the nearest hull entered along <paramref name="start"/>→<paramref name="end"/>. Returns true when
    /// a hull stops the segment before <paramref name="end"/>; <paramref name="allowZeroEntry"/> admits a hull
    /// enclosing <paramref name="start"/> (used past a warpzone exit where a target can stand in the doorway).
    /// </summary>
    public static bool TryNearest(Vector3 start, Vector3 end, ReadOnlySpan<AimHull> hulls,
        bool allowZeroEntry, out Vector3 hit)
    {
        float best = 1f;
        bool found = false;
        foreach (AimHull hull in hulls)
            if (WeaponFiring.TraceHitsBox(start, end, hull.Mins, hull.Maxs, out float entry)
                && (allowZeroEntry ? entry >= 0f : entry > 0f) && entry < best)
            {
                best = entry;
                found = true;
            }
        hit = found ? start + (end - start) * best : end;
        return found;
    }
}

/// <summary>The death, frozen and vehicle cameras' <c>cl_eventchase_*</c> vectors.</summary>
public static class EventChaseSettings
{
    public static readonly Vector3 DefaultMins = new(-12f, -12f, -8f), DefaultMaxs = new(12f, 12f, 8f);
    public static readonly Vector3 DefaultViewOffset = new(0f, 0f, 20f), DefaultVehicleViewOffset = new(0f, 0f, 80f);

    /// <summary>An "x y z" cvar's value, or <paramref name="fallback"/> when it is unset or is not three numbers.</summary>
    public static Vector3 Vector(string? value, Vector3 fallback)
        => VecParse.TryParseFloats(value, 3, out float[] v)
            && float.IsFinite(v[0]) && float.IsFinite(v[1]) && float.IsFinite(v[2])
            ? new Vector3(v[0], v[1], v[2]) : fallback;

    /// <summary>The collision box; both corners fall back together when they do not enclose the camera.</summary>
    public static (Vector3 Mins, Vector3 Maxs) Box(string? mins, string? maxs)
    {
        Vector3 lo = Vector(mins, DefaultMins), hi = Vector(maxs, DefaultMaxs);
        return lo.X <= 0f && lo.Y <= 0f && lo.Z <= 0f && hi.X >= 0f && hi.Y >= 0f && hi.Z >= 0f
            ? (lo, hi) : (DefaultMins, DefaultMaxs);
    }
}

/// <summary>The replay viewer's follow camera: an eased glide that never ends up behind a wall.</summary>
public static class FollowCameraCollision
{
    /// <summary>
    /// One frame of the glide from <paramref name="current"/> to <paramref name="goal"/> by the fraction
    /// <paramref name="blend"/>. Both the goal and the eased position are kept on the watched player's side of the
    /// level, so a corner passing between them pulls the camera in at once and it eases back out afterwards.
    /// </summary>
    public static Vector3 Step(CameraSweep? sweep, Vector3 eye, Vector3 current, Vector3 goal, float blend)
    {
        Vector3 reachable = ChaseCameraRig.Sweep(sweep, eye, goal);
        return ChaseCameraRig.Sweep(sweep, eye, Vector3.Lerp(current, reachable, Math.Clamp(blend, 0f, 1f)));
    }
}
