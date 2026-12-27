using System;
using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Common.Menu;

/// <summary>What the player in the menu's scene is doing. Idle, Aim and Run go on; the others happen once and end in Idle.</summary>
public enum HeroStance { Idle, Aim, Run, Jump, Taunt, Victory }

/// <summary>What the player model is posed with this frame, in the terms the match uses for a player.</summary>
/// <param name="Velocity">Game units a second, seen from the player: X ahead, Y to their left, Z up.</param>
/// <param name="OnGround">False in the air of a jump.</param>
/// <param name="Height">Units above the ground.</param>
/// <param name="Action">What the upper body does on top of standing or running.</param>
/// <param name="ActionStart">When that began, on the clock of <see cref="HeroStanceMachine.Clock"/>.</param>
public readonly record struct HeroMotion(Vector3 Velocity, bool OnGround, float Height, AnimDecide.AnimUpperAction Action, float ActionStart);

/// <summary>
/// Turns the chosen stance into the motion of a player over time. The model's own animation code blends between what this
/// says, so a stance only has to name a velocity and an action.
/// </summary>
public sealed class HeroStanceMachine
{
    /// <summary>A hop of about 25 units: half a second in the air under the game's gravity.</summary>
    public const float Gravity = 800f, HopSpeed = 200f, HopSeconds = 2f * HopSpeed / Gravity;
    public const float RunSpeed = 360f, AimEvery = 1.1f;
    /// <summary>How long a one-time stance keeps going after its movement, so that the model settles before it is idle.</summary>
    private const float Settle = 0.25f, DefaultTaunt = 2.2f;
    // Forward, a step to each side, forward: the run is shown with its strafing.
    private const float ForwardSeconds = 2.4f, StrafeSeconds = 1.3f;

    private float _since, _actionStart;
    private AnimDecide.AnimUpperAction _action;

    public HeroStance Stance { get; private set; } = HeroStance.Idle;

    /// <summary>Seconds this has run. Never goes back, so an action that starts again has another start time.</summary>
    public float Clock { get; private set; }

    /// <summary>How long the model's taunt is. A one-time stance with a taunt lasts as long.</summary>
    public float TauntSeconds { get; set; } = DefaultTaunt;

    public static bool Loops(HeroStance stance) => stance is HeroStance.Idle or HeroStance.Aim or HeroStance.Run;

    /// <summary>Begin a stance. Asking again for one that goes on changes nothing; the others start over.</summary>
    public void Trigger(HeroStance stance)
    {
        if (stance == Stance && Loops(stance)) return;
        Begin(stance);
    }

    private void Begin(HeroStance stance)
    {
        Stance = stance;
        _since = 0f;
        Act(stance switch
        {
            HeroStance.Taunt or HeroStance.Victory => AnimDecide.AnimUpperAction.Taunt,
            HeroStance.Aim => AnimDecide.AnimUpperAction.Shoot,
            _ => AnimDecide.AnimUpperAction.None,
        });
    }

    private void Act(AnimDecide.AnimUpperAction action) => (_action, _actionStart) = (action, Clock);

    /// <summary>How long a one-time stance lasts; infinite for one that goes on.</summary>
    public float Length(HeroStance stance) => stance switch
    {
        HeroStance.Jump => HopSeconds + Settle,
        HeroStance.Taunt => MathF.Max(0.5f, TauntSeconds),
        HeroStance.Victory => MathF.Max(MathF.Max(0.5f, TauntSeconds), 2f * (HopSeconds + Settle)),
        _ => float.PositiveInfinity,
    };

    public HeroMotion Advance(float dt)
    {
        if (!(dt > 0f)) dt = 0f;
        Clock += dt;
        _since += dt;
        if (_since >= Length(Stance)) Begin(HeroStance.Idle);
        if (Stance == HeroStance.Aim && Clock - _actionStart >= AimEvery) Act(AnimDecide.AnimUpperAction.Shoot);

        Vector3 velocity = Vector3.Zero;
        float height = 0f;
        bool ground = true;
        switch (Stance)
        {
            case HeroStance.Run:
                velocity = Running(_since);
                break;
            case HeroStance.Jump:
                Hop(_since, ref velocity, ref height, ref ground);
                break;
            case HeroStance.Victory when _since < 2f * (HopSeconds + Settle):
                Hop(_since % (HopSeconds + Settle), ref velocity, ref height, ref ground);
                break;
        }
        return new HeroMotion(velocity, ground, height, _action, _actionStart);
    }

    private static Vector3 Running(float t)
    {
        t %= 2f * (ForwardSeconds + StrafeSeconds);
        if (t < ForwardSeconds) return new Vector3(RunSpeed, 0f, 0f);
        t -= ForwardSeconds;
        if (t < StrafeSeconds) return new Vector3(0f, RunSpeed, 0f);
        t -= StrafeSeconds;
        return t < ForwardSeconds ? new Vector3(RunSpeed, 0f, 0f) : new Vector3(0f, -RunSpeed, 0f);
    }

    private static void Hop(float t, ref Vector3 velocity, ref float height, ref bool ground)
    {
        if (t >= HopSeconds) return;
        ground = false;
        velocity = new Vector3(0f, 0f, HopSpeed - Gravity * t);
        height = MathF.Max(0f, HopSpeed * t - 0.5f * Gravity * t * t);
    }
}

/// <summary>
/// How far the player in the menu's scene is turned. A drag turns them at once and lets go with the speed it had; a button
/// glides. Radians, always in (-pi, pi].
/// </summary>
public sealed class HeroTurntable
{
    /// <summary>What one press of a rotate button turns.</summary>
    public const float Step = MathF.PI / 4f;
    private const float Damping = 4f, HeldDamping = 25f, MaxSpeed = 12f, GlideRate = 9f, Still = 0.02f;

    private float _speed, _dragged, _glide;
    private bool _held;

    public float Yaw { get; private set; }
    public float Speed => _speed;
    public bool Moving => _speed != 0f || _glide != 0f || _dragged != 0f;

    /// <summary>The mouse button went down on the player, or came up again.</summary>
    public void Hold(bool held)
    {
        _held = held;
        if (held) (_speed, _glide) = (0f, 0f);
    }

    /// <summary>Turn by this much now, and keep turning a little afterwards.</summary>
    public void Drag(float delta)
    {
        if (!float.IsFinite(delta)) return;
        _glide = 0f;
        _dragged += delta;
        Yaw = Wrap(Yaw + delta);
    }

    /// <summary>Turn by this much over the next moments. Presses add up.</summary>
    public void Glide(float delta)
    {
        if (!float.IsFinite(delta)) return;
        _speed = 0f;
        _glide += delta;
    }

    /// <summary>Glide back to facing the way the scene has them, the short way round.</summary>
    public void Reset() => (_speed, _dragged, _glide) = (0f, 0f, -Yaw);

    public void Advance(float dt)
    {
        if (!(dt > 0f)) return;
        if (_dragged != 0f)
        {
            // Smoothed: one frame's mouse movement says little about the speed of a throw.
            float now = System.Math.Clamp(_dragged / dt, -MaxSpeed, MaxSpeed);
            _speed += (now - _speed) * MathF.Min(1f, dt * 20f);
            _dragged = 0f;
            return;
        }
        if (_glide != 0f)
        {
            float part = MathF.Abs(_glide) < 0.002f ? _glide : _glide * (1f - MathF.Exp(-GlideRate * dt));
            _glide -= part;
            Yaw = Wrap(Yaw + part);
            return;
        }
        if (_speed == 0f) return;
        // Held still, the player stops under the hand.
        if (!_held) Yaw = Wrap(Yaw + _speed * dt);
        _speed *= MathF.Exp(-(_held ? HeldDamping : Damping) * dt);
        if (MathF.Abs(_speed) < Still) _speed = 0f;
    }

    public static float Wrap(float yaw)
    {
        yaw %= MathF.Tau;
        if (yaw > MathF.PI) yaw -= MathF.Tau;
        else if (yaw <= -MathF.PI) yaw += MathF.Tau;
        return yaw;
    }
}
