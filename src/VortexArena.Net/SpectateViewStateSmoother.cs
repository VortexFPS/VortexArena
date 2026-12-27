using System;
using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// Smoothed first-person viewmodel sway inputs (<c>VelocityQuake</c>, <c>ViewAnglesQuake</c>,
/// <c>OnGround</c>) derived for a native-mode spectator following a remote player.
///
/// While spectating, the local player carrier is <c>MOVETYPE_NONE</c> (<c>OnGround</c> always false,
/// <c>PredictedVelocity</c> stepped at discrete 20-32 Hz server snapshots, and local <c>_viewAngles</c>
/// decoupled from the followed player's view). Feeding those directly to <c>ViewModel</c> shakes
/// <c>FollowModelOffset</c> at snapshot rate, feeds wrong turn angles to <c>LeanModelOffset</c>, and
/// suppresses <c>BobModelOffset</c>. This class holds the continuous interpolated/smoothed spectated
/// pose and cleanly resets (zeroing velocity and flagging a teleport cut) on target switches or teleports.
/// </summary>
public sealed class SpectateViewStateSmoother
{
    /// <summary>Default low-pass time constant (seconds) smoothing sampled velocity across render frames.</summary>
    public const float DefaultVelocitySmoothingTau = 0.05f;

    /// <summary>Maximum plausible fallback origin-delta speed (units/s) before treating a frame as a discontinuity.</summary>
    private const float MaxDerivedSpeed = 4000f;

    private Vector3 _lastOrigin;
    private Vector3 _lastAngles;
    private bool _hasLastOrigin;
    private bool _lastTeleportedFlag;

    // The ground as the smoothed velocity tells it: see FirstPersonMotion.
    private const float Takeoff = 90f;       // JumpLandView's own threshold for a jump
    private const float MaxGroundHold = 0.25f;
    private bool _viewGround;
    private float _airTime, _lastRise;

    /// <summary>True when actively tracking a spectated player.</summary>
    public bool Active { get; private set; }

    /// <summary>NetId of the player currently being spectated, or 0 when inactive.</summary>
    public int TargetNetId { get; private set; }

    /// <summary>Low-pass smoothed velocity of the spectated player in Quake space (units/s).</summary>
    public Vector3 VelocityQuake { get; private set; }

    /// <summary>Smoothed view angles of the spectated player in Quake degrees (pitch, yaw, roll).</summary>
    public Vector3 ViewAnglesQuake { get; private set; }

    /// <summary>Whether the spectated player is currently standing on the ground.</summary>
    public bool OnGround { get; private set; }

    /// <summary>
    /// The velocity and ground state that drive the camera's own motion (<c>FirstPersonView.ViewState</c>: the jump
    /// and landing motion, view bob, roll and velocity zoom). Both are at rest unless the camera is in the eyes of a
    /// living player: a corpse, an orbiting camera or a free observer has none of that motion.
    /// <para>The ground flag comes from the newest snapshot while the velocity is interpolated and smoothed behind
    /// it. Used as it is, the player would leave the ground at no speed and no jump would ever be seen. So the ground
    /// here is held after the flag clears, until the smoothed rise has reached its peak or it is clear that the
    /// player only walked off a ledge.</para>
    /// </summary>
    public (Vector3 VelocityQuake, bool OnGround) FirstPersonMotion(bool alive, bool firstPerson)
        => Active && alive && firstPerson ? (VelocityQuake, _viewGround) : (Vector3.Zero, false);

    private void UpdateViewGround(float dt)
    {
        float rise = VelocityQuake.Z;
        if (OnGround)
        {
            _viewGround = true;
            _airTime = 0f;
        }
        else if (_viewGround)
        {
            _airTime += MathF.Max(dt, 0f);
            if ((rise > Takeoff && rise <= _lastRise) || _airTime > MaxGroundHold)
                _viewGround = false;
        }
        _lastRise = rise;
    }

    /// <summary>Clears all tracked spectating state (e.g. when returning to playing or free-observing).</summary>
    public void Reset()
    {
        Active = false;
        TargetNetId = 0;
        VelocityQuake = Vector3.Zero;
        ViewAnglesQuake = Vector3.Zero;
        OnGround = false;
        _lastOrigin = Vector3.Zero;
        _lastAngles = Vector3.Zero;
        _hasLastOrigin = false;
        _lastTeleportedFlag = false;
        _viewGround = false;
        _airTime = _lastRise = 0f;
    }

    /// <summary>
    /// Updates the smoothed spectated view state for this render frame.
    /// Returns <c>true</c> when a discontinuity occurred (starting spectate, switching targets,
    /// spectated player teleported, or an angle/origin snap) so the caller can invoke
    /// <c>ViewModel.NotifyTeleported()</c> to prevent a sway/lean spike.
    /// </summary>
    public bool Update(
        int targetNetId,
        Vector3 interpolatedOrigin,
        Vector3 viewAnglesQuake,
        Vector3 sampledVelocity,
        bool onGround,
        bool teleportedFlag,
        float dt,
        float velocitySmoothingTau = DefaultVelocitySmoothingTau)
    {
        if (targetNetId <= 0)
        {
            bool wasActive = Active;
            Reset();
            return wasActive;
        }

        bool switchedTarget = !Active || targetNetId != TargetNetId;
        bool teleportEdge = teleportedFlag && (!_lastTeleportedFlag || switchedTarget);
        _lastTeleportedFlag = teleportedFlag;

        bool originJumped = !switchedTarget && _hasLastOrigin
            && Vector3.DistanceSquared(interpolatedOrigin, _lastOrigin) > InterpolationBuffer.TeleportDistance * InterpolationBuffer.TeleportDistance;
        bool angleJumped = !switchedTarget && Active
            && MaxAngleDelta(_lastAngles, viewAnglesQuake) > 90f;

        if (switchedTarget || teleportEdge || originJumped || angleJumped)
        {
            Active = true;
            TargetNetId = targetNetId;
            VelocityQuake = Vector3.Zero;
            ViewAnglesQuake = IsFinite(viewAnglesQuake) ? viewAnglesQuake : Vector3.Zero;
            OnGround = _viewGround = onGround;
            _airTime = _lastRise = 0f;
            _lastOrigin = IsFinite(interpolatedOrigin) ? interpolatedOrigin : Vector3.Zero;
            _lastAngles = ViewAnglesQuake;
            _hasLastOrigin = IsFinite(interpolatedOrigin);
            return true;
        }

        Vector3 targetVelocity = IsFinite(sampledVelocity) ? sampledVelocity : Vector3.Zero;
        if (targetVelocity.LengthSquared() < 1e-4f && _hasLastOrigin && IsFinite(interpolatedOrigin) && dt > 1e-4f)
        {
            Vector3 derived = (interpolatedOrigin - _lastOrigin) * (1f / dt);
            if (IsFinite(derived) && derived.LengthSquared() <= MaxDerivedSpeed * MaxDerivedSpeed)
                targetVelocity = derived;
        }

        if (dt > 0f)
        {
            if (velocitySmoothingTau > 0f)
            {
                float alpha = 1f - MathF.Exp(-dt / velocitySmoothingTau);
                VelocityQuake = Vector3.Lerp(VelocityQuake, targetVelocity, alpha);
            }
            else
            {
                VelocityQuake = targetVelocity;
            }
        }

        ViewAnglesQuake = IsFinite(viewAnglesQuake) ? viewAnglesQuake : ViewAnglesQuake;
        OnGround = onGround;
        UpdateViewGround(dt);
        if (IsFinite(interpolatedOrigin))
        {
            _lastOrigin = interpolatedOrigin;
            _hasLastOrigin = true;
        }
        _lastAngles = ViewAnglesQuake;
        return false;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float MaxAngleDelta(Vector3 a, Vector3 b)
    {
        return MathF.Max(AxisDelta(a.X, b.X), MathF.Max(AxisDelta(a.Y, b.Y), AxisDelta(a.Z, b.Z)));

        static float AxisDelta(float from, float to)
        {
            float d = (to - from) % 360f;
            if (d > 180f) d -= 360f;
            else if (d < -180f) d += 360f;
            return MathF.Abs(d);
        }
    }
}
