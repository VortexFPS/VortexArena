using System;
using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>One boot coming down.</summary>
/// <param name="Position">On the floor, in Quake units.</param>
/// <param name="Yaw">Where the toes point, in radians.</param>
/// <param name="Strength">About 0.4 for a small step, 0.9 for a run, up to 1.3 for a hard landing.</param>
public readonly record struct Footfall(bool Left, Vector3 Position, float Yaw, Vector3 Normal, float Strength)
{
    /// <summary>Strength of a landing.</summary>
    /// <param name="speed">Units per second downward.</param>
    public static float OfLanding(float speed) => 0.7f + 0.6f * Math.Clamp(speed / 900f, 0f, 1f);
}

/// <summary>
/// Steps for a player whose legs are not animated, which is the local player in first person. Distance and speed give
/// the rhythm, with the same step rate as <see cref="PlayerGait"/>. The two boots take turns, and a landing puts both
/// of them down.
/// </summary>
public sealed class StrideTracker
{
    private const float Slowest = 40f, Aside = 6f, Jumped = 160f;

    private readonly Action<Footfall> _step;
    private Vector3 _was;
    private bool _known, _grounded, _left;
    private float _phase, _fall;

    /// <param name="step">Called for every step. The position is a guess that still has to be put on the floor.</param>
    public StrideTracker(Action<Footfall> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        _step = step;
    }

    public void Reset() => (_known, _phase, _fall) = (false, 0f, 0f);

    /// <summary>Steps per second at a speed: twice the cycles of the animated legs.</summary>
    public static float Cadence(float speed, bool ducked)
        => 2f * (ducked ? 1.10f + 3.2f * speed / (speed + 200f) : 0.75f + 3f * speed / (speed + 330f));

    /// <param name="yaw">Where the player looks, in radians.</param>
    public void Advance(Vector3 origin, Vector3 velocity, float yaw, bool onGround, bool ducked, float dt)
    {
        if (dt <= 0f)
            return;
        // A teleport or a respawn is no step.
        if (!_known || Vector3.Distance(origin, _was) > Jumped + velocity.Length() * dt)
        {
            _known = true;
            _grounded = onGround;
            _phase = 0.5f;
            _fall = 0f;
            _was = origin;
            return;
        }
        _was = origin;
        var way = new Vector2(velocity.X, velocity.Y);
        float speed = way.Length();
        if (!onGround)
        {
            _grounded = false;
            _fall = MathF.Max(0f, -velocity.Z);
            return;
        }
        if (!_grounded)
        {
            _grounded = true;
            float strength = Footfall.OfLanding(_fall);
            Put(origin, yaw, Vector2.Zero, strength);
            Put(origin, yaw, Vector2.Zero, strength);
            _phase = _fall = 0f;
            return;
        }
        if (speed < Slowest)
        {
            _phase = MathF.Min(_phase, 0.7f);
            return;
        }
        float rate = Cadence(speed, ducked);
        _phase += rate * dt;
        if (_phase < 1f)
            return;
        _phase = MathF.Min(_phase - 1f, 0.5f);
        // A boot lands ahead of the hips, by up to a third of the step.
        Put(origin, yaw, way / speed * MathF.Min(speed / rate * 0.33f, 26f), 0.5f + 0.4f * Math.Clamp(speed / 320f, 0f, 1f));
    }

    private void Put(Vector3 origin, float yaw, Vector2 ahead, float strength)
    {
        _left = !_left;
        (float sin, float cos) = MathF.SinCos(yaw);
        float side = _left ? Aside : -Aside;
        _step(new Footfall(_left, origin + new Vector3(ahead.X - sin * side, ahead.Y + cos * side, -PlayerLegRig.FeetBelowOrigin),
            yaw + (_left ? 0.10f : -0.10f), Vector3.UnitZ, strength));
    }
}
