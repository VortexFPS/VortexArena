using System;
using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The movement of the first-person view on a jump and on a landing. A landing gives the head a push down that a
/// damped spring takes up and returns, with a small nod and a lean to the side the player was sliding to; a jump
/// leaves the head behind for a moment. Everything is a push on a spring that is already moving, so a landing in the
/// middle of another one adds to it instead of starting the motion over.
/// </summary>
public sealed class JumpLandView
{
    /// <summary>The player's motion this frame. Quake units and seconds.</summary>
    public readonly record struct Frame(float Rise, float SideSpeed, bool OnGround, bool JumpHeld);

    /// <summary>Strength 1, speed 1 and 200 units/s are the shipped <c>cl_bobfall</c>, <c>cl_bobfallcycle</c>
    /// and <c>cl_bobfallminspeed</c>.</summary>
    public readonly record struct Settings(float Strength, float Speed, float MinSpeed)
    {
        public static Settings FromCvars(float bobfall, float cycle, float minSpeed)
            => new(cycle > 0f ? Math.Clamp(bobfall, 0f, 0.1f) / 0.05f : 0f, cycle / 3f, MathF.Max(minSpeed, 1f));
    }

    /// <summary>The furthest the eye may leave its place, in units, and the view its angle, in degrees.</summary>
    public const float MaxDip = 14f, MaxLift = 4f, MaxTilt = 1.5f;

    private const float MaxStep = 0.1f, Rate = 13f, Damping = 0.6f;
    private const float Takeoff = 90f;      // rising faster than this off the ground is a jump or a throw
    // What a push must be to carry the spring one unit (or degree) out: rate * e^(damping * angle / root).
    private static readonly float Push = Rate * MathF.Exp(
        Damping / MathF.Sqrt(1f - Damping * Damping) * MathF.Acos(Damping));

    private PlayerPosture.Swing _dip, _nod, _roll;
    private float _rise;
    private bool _started, _ground;

    /// <summary>Added to the height of the eye, in units.</summary>
    public float Offset { get; private set; }
    /// <summary>Added to the view's pitch (down positive) and roll, in degrees.</summary>
    public Vector2 Tilt { get; private set; }

    /// <summary>Stand still (a spawn, another player's eyes).</summary>
    public void Reset()
    {
        _dip = _nod = _roll = default;
        Offset = 0f;
        Tilt = default;
        _started = false;
    }

    /// <summary>The player was moved: the change of speed is no landing, but a dip under way goes on.</summary>
    public void Teleported() => _started = false;

    /// <summary>How deep a landing at this speed dips the eye, in units, at strength 1.</summary>
    public static float DipFor(float impact, float minSpeed)
    {
        // The threshold is a ramp: half of it is felt as nothing, and nothing changes suddenly above that.
        float t = Math.Clamp((impact - 0.5f * minSpeed) / minSpeed, 0f, 1f);
        return 11f * MathF.Tanh(impact / 520f) * t * t * (3f - 2f * t);
    }

    public void Step(in Frame f, in Settings s, float dt)
    {
        if (!(dt > 0f)) return;
        dt = MathF.Min(dt, MaxStep);
        if (!float.IsFinite(f.Rise + f.SideSpeed)) return;

        if (_started && s.Strength > 0f)
        {
            // A low frame rate can hide the one tick of ground between two hops: the turn upwards tells of it.
            bool bounced = !_ground && !f.OnGround && _rise < -s.MinSpeed && f.Rise > Takeoff;
            float speed = MathF.Max(s.Speed, 0.2f);
            if (f.OnGround && !_ground || bounced)
            {
                // Someone hopping along holds the jump down: a full dip each time would only shake the view.
                float depth = DipFor(-_rise, s.MinSpeed) * s.Strength * (f.JumpHeld ? 0.6f : 1f);
                _dip.Speed -= depth * Push * speed;
                _nod.Speed += depth * 0.085f * Push * speed;
                _roll.Speed += depth * 0.07f * MathF.Tanh(f.SideSpeed / 200f) * Push * speed;
            }
            else if (_ground && !f.OnGround && f.Rise > Takeoff)
            {
                float amount = MathF.Tanh(f.Rise / 300f) * s.Strength;
                _dip.Speed -= 1.8f * amount * Push * speed;
                _nod.Speed -= 0.35f * amount * Push * speed;
            }
        }
        _started = true;
        _ground = f.OnGround;
        _rise = f.Rise;

        float rate = Rate * MathF.Max(s.Speed, 0.2f);
        _dip.Step(0f, rate, Damping, dt);
        _nod.Step(0f, rate * 0.85f, 0.7f, dt);
        _roll.Step(0f, rate * 0.75f, 0.7f, dt);
        Offset = _dip.Value < 0f ? Soft(_dip.Value, MaxDip) : Soft(_dip.Value, MaxLift);
        Tilt = new(Soft(_nod.Value, MaxTilt), Soft(_roll.Value, MaxTilt));
    }

    // Straight through zero, and never past the limit.
    private static float Soft(float value, float limit) => limit * MathF.Tanh(value / limit);
}
