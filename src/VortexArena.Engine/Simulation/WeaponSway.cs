using System;
using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The weight of the first-person weapon: where it hangs against the view while the player looks around, runs,
/// strafes, jumps, lands and crouches. Each cause sets where the weapon would like to be, and damped springs take
/// it there, so causes blend, reversals round off, and the weapon settles with a small swing instead of stopping.
/// </summary>
/// <remarks>
/// Offsets are in view space: X forward, Y right, Z up, in Quake units. Angles are pitch (down positive), yaw
/// (left positive) and roll (clockwise positive), in degrees. The springs are exact, so the frame rate does not
/// change the motion.
/// </remarks>
public sealed class WeaponSway
{
    /// <summary>What the player does this frame. World velocity in units/s, view angles in degrees.</summary>
    public readonly record struct Frame(Vector3 Velocity, Vector3 ViewAngles, bool OnGround, bool Crouched);

    /// <summary>Which parts move and how much; 1 is the shipped amount.</summary>
    public record struct Settings
    {
        /// <summary><c>cl_followmodel</c>: inertia against running, jumping, landing, and the crouch.</summary>
        public float Follow;
        /// <summary><c>cl_followmodel_velocity_absolute</c>: turning the view alone pushes nothing.</summary>
        public bool FollowWorld;
        /// <summary><c>cl_leanmodel</c>: trailing the view as it turns.</summary>
        public float Lean;
        /// <summary><c>cl_bobmodel</c>, <c>_side</c>, <c>_up</c>, <c>_speed</c>: the swing with the steps.</summary>
        public float BobSide, BobUp, BobSpeed;
        /// <summary>The hand that holds the weapon: 1 right, -1 left, 0 the middle.</summary>
        public float Hand;

        public static Settings Default => new() { Follow = 1f, Lean = 1f, BobSide = 1f, BobUp = 1f, BobSpeed = 1f, Hand = 1f };
    }

    /// <summary>The furthest the weapon leaves its place, per axis.</summary>
    public static readonly Vector3 MaxOffset = new(3.5f, 3f, 4f), MaxAngles = new(7f, 7f, 9f);

    private const float MaxStep = 0.1f, Runs = 400f;

    private PlayerPosture.Swing _x, _y, _z, _pitch, _yaw, _roll;    // inertia
    private PlayerPosture.Swing _lookPitch, _lookYaw, _lookRoll;    // trailing the view
    private PlayerGait.Spring _heldPitch, _heldYaw;                 // the view as the arms have caught up with it
    private PlayerGait.Spring _velX, _velY, _velZ;                  // the velocity the weapon is used to
    private PlayerGait.Spring _crouch, _air, _step, _speed;
    private Vector3 _view;
    private float _phase, _fall;
    private bool _started, _ground;

    /// <summary>All of the movement, for the weapon's place against the view.</summary>
    public Vector3 Offset { get; private set; }
    /// <summary>All of the turn of the weapon against the view.</summary>
    public Vector3 Angles { get; private set; }
    /// <summary>The inertia part of <see cref="Offset"/> alone (<c>hud_dynamic_follow</c> moves the HUD with it).</summary>
    public Vector3 Inertia { get; private set; }

    /// <summary>Hang still.</summary>
    public void Reset()
    {
        _x = _y = _z = _pitch = _yaw = _roll = _lookPitch = _lookYaw = _lookRoll = default;
        _crouch = _air = _step = _speed = default;
        Offset = Angles = Inertia = default;
        _phase = _fall = 0f;
        _started = false;
    }

    /// <summary>The view was turned or the player moved from outside: take it as it is, without a swing.</summary>
    public void Teleported() => _started = false;

    public void Step(in Frame f, in Settings s, float dt)
    {
        if (!(dt > 0f)) return;
        dt = MathF.Min(dt, MaxStep);
        if (!Finite(f.Velocity) || !Finite(f.ViewAngles)) return;

        Vector3 local = ToView(f.Velocity, f.ViewAngles);
        Vector3 carried = s.FollowWorld ? f.Velocity : local;
        if (!_started)
        {
            _started = true;
            _view = f.ViewAngles;
            _heldPitch = new() { Value = _view.X };
            _heldYaw = new() { Value = _view.Y };
            _velX = new() { Value = carried.X };
            _velY = new() { Value = carried.Y };
            _velZ = new() { Value = carried.Z };
            _ground = f.OnGround;
            _fall = 0f;
        }

        _crouch.Step(f.Crouched ? 1f : 0f, 13f, dt);
        _air.Step(f.OnGround ? 0f : 1f, f.OnGround ? 16f : 10f, dt);
        Follow(f, s, local, carried, dt);
        Look(f.ViewAngles, s, dt);
        var (bob, turn) = Bob(f, s, dt);

        Offset = Limit(Inertia + new Vector3(0f, _lookYaw.Value * 0.10f, _lookPitch.Value * 0.08f) + bob, MaxOffset);
        Angles = Limit(new Vector3(_pitch.Value + _lookPitch.Value, _yaw.Value + _lookYaw.Value,
            _roll.Value + _lookRoll.Value) + turn, MaxAngles);
    }

    // Weight: the weapon is left behind by a push, hangs low on the way up and floats on the way down.
    private void Follow(in Frame f, in Settings s, Vector3 local, Vector3 carried, float dt)
    {
        _velX.Step(carried.X, 9f, dt);
        _velY.Step(carried.Y, 9f, dt);
        _velZ.Step(carried.Z, 9f, dt);
        Vector3 push = carried - new Vector3(_velX.Value, _velY.Value, _velZ.Value);
        if (s.FollowWorld) push = ToView(push, f.ViewAngles);

        float amount = s.Follow, side = MathF.Tanh(local.Y / Runs), rise = MathF.Tanh(f.Velocity.Z / 350f) * _air.Value;
        Vector2 shove = new(MathF.Tanh(push.X / 260f), MathF.Tanh(push.Y / 260f));
        float tuck = _crouch.Value;

        // Landing: the arms go on down.
        if (f.OnGround && !_ground && _fall > 60f)
        {
            float hit = MathF.Tanh(_fall / 500f) * amount;
            _z.Speed -= 62f * hit;
            _pitch.Speed += 60f * hit;
            _roll.Speed += 30f * hit * (s.Hand < 0f ? -1f : 1f);
        }
        _ground = f.OnGround;
        _fall = f.OnGround ? 0f : MathF.Max(0f, -f.Velocity.Z);

        _x.Step(amount * (-1.5f * shove.X - 0.9f * tuck), 13f, 0.65f, dt);
        _y.Step(amount * (-1.1f * shove.Y - 0.35f * side - 0.5f * tuck * s.Hand), 12f, 0.62f, dt);
        _z.Step(amount * (-1.3f * rise - 0.7f * tuck - 0.25f * MathF.Abs(shove.X)), 13f, 0.55f, dt);
        _pitch.Step(amount * (1.6f * rise - 1.3f * shove.X), 12f, 0.6f, dt);
        _yaw.Step(amount * 1.1f * shove.Y, 11f, 0.65f, dt);
        _roll.Step(amount * (2.4f * side + 1.6f * shove.Y - 4.5f * tuck * s.Hand), 9f, 0.7f, dt);
        Inertia = new(_x.Value, _y.Value, _z.Value);
    }

    // The arms follow the view through a spring: at an even turn they stay a fixed angle behind, and
    // when it ends the weapon swings about a tenth of that past its rest.
    private void Look(Vector3 view, in Settings s, float dt)
    {
        // Unwrapped, so crossing 180 degrees is no turn.
        _view = new(_view.X + Wrap(view.X - _view.X), _view.Y + Wrap(view.Y - _view.Y), view.Z);
        _heldPitch.Step(_view.X, 18f, dt);
        _heldYaw.Step(_view.Y, 18f, dt);
        float pitch = _view.X - _heldPitch.Value, yaw = _view.Y - _heldYaw.Value;
        if (MathF.Abs(_view.Y) > 3600f)
        {
            float turns = 360f * MathF.Round(_view.Y / 360f);
            _view.Y -= turns;
            _heldYaw.Value -= turns;
        }

        float up = MathF.Tanh(pitch / 26f), left = MathF.Tanh(yaw / 26f);
        _lookPitch.Step(-3.4f * up * s.Lean, 13f, 0.45f, dt);
        _lookYaw.Step(-4.2f * left * s.Lean, 13f, 0.45f, dt);
        _lookRoll.Step(-3f * left * s.Lean, 11f, 0.5f, dt);
    }

    // A figure of eight: once from side to side for two steps, and down with each of them.
    private (Vector3 Offset, Vector3 Angles) Bob(in Frame f, in Settings s, float dt)
    {
        float pace = MathF.Min(new Vector2(f.Velocity.X, f.Velocity.Y).Length(), Runs * 1.15f);
        _speed.Step(pace, 14f, dt);
        _step.Step(f.OnGround ? 1f : 0f, f.OnGround ? 9f : 12f, dt);
        float speed = MathF.Max(0f, _speed.Value) / Runs;
        // Slower steps are longer apart, but not in proportion: a walk is no slowed-down run.
        _phase += dt * 10f * s.BobSpeed * (0.52f + 0.48f * MathF.Min(speed, 1f)) * MathF.Min(1f, speed * 8f);
        if (_phase > MathF.Tau) _phase -= MathF.Tau * MathF.Floor(_phase / MathF.Tau);

        // Shorter and lower in a crouch.
        float size = MathF.Pow(speed, 0.8f) * Math.Clamp(_step.Value, 0f, 1f) * (1f - 0.35f * _crouch.Value);
        var (sin, cos) = MathF.SinCos(_phase);
        float twice = 2f * sin * cos, step = 1f - 2f * sin * sin;   // sin and cos of the double phase
        // One hand carries it, so the two steps are not quite alike; and it drops faster than it is lifted.
        float up = step - 0.18f * twice + 0.14f * s.Hand * cos;
        return (size * new Vector3(0.16f * twice * s.BobUp, 0.78f * sin * s.BobSide, 0.40f * up * s.BobUp),
            size * new Vector3(-0.55f * (step * 0.6f + twice * 0.8f) * s.BobUp, -0.6f * cos * s.BobSide, 0.9f * sin * s.BobSide));
    }

    /// <summary>A world vector as forward, right and up of the view.</summary>
    private static Vector3 ToView(Vector3 v, Vector3 angles)
    {
        VortexArena.Common.Math.QMath.AngleVectors(angles, out Vector3 forward, out Vector3 right, out Vector3 up);
        return new(Vector3.Dot(v, forward), Vector3.Dot(v, right), Vector3.Dot(v, up));
    }

    private static float Wrap(float degrees) => degrees - 360f * MathF.Round(degrees / 360f);

    private static bool Finite(Vector3 v) => float.IsFinite(v.X + v.Y + v.Z);

    private static Vector3 Limit(Vector3 v, Vector3 most) => new(
        most.X * MathF.Tanh(v.X / most.X), most.Y * MathF.Tanh(v.Y / most.Y), most.Z * MathF.Tanh(v.Z / most.Z));
}
