using System;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Glides the first-person eye between the standing and the crouched height. The height the simulation gives
/// is a step (35 to 20 units on the tick the crouch begins); this follows it with a critically damped spring, so
/// the view starts and ends the move softly, never overshoots, and takes the same time at any frame rate.
/// </summary>
public sealed class EyeHeightSmoother
{
    // A longer step than this is a stall; the spring would arrive anyway.
    private const float MaxStep = 0.1f;

    private PlayerGait.Spring _height;
    private bool _started;

    /// <summary>The height last given, in units above the player's origin.</summary>
    public float Height => _height.Value;

    /// <summary>Forget the height: the next one is taken as it is (a spawn, another player's eyes).</summary>
    public void Reset() => _started = false;

    /// <summary>
    /// Follow <paramref name="target"/>. <paramref name="time"/> is <c>cl_smoothviewheight</c>, the time constant
    /// in seconds: at the default 0.05 a crouch takes about a quarter of a second. 0 follows at once.
    /// </summary>
    public float Step(float target, float time, float dt)
    {
        if (!_started || !(time > 0f) || !float.IsFinite(_height.Value + _height.Speed))
        {
            _started = true;
            _height = new() { Value = target };
        }
        else if (dt > 0f)
            _height.Step(target, 1f / MathF.Max(time, 0.005f), MathF.Min(dt, MaxStep));
        return _height.Value;
    }
}
