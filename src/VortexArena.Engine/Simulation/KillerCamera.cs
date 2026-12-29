using System;
using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// What the screen of a player who was just killed does with the killer: turns the view towards them and follows
/// them, and says how strongly their outline is lit. Pure arithmetic in Quake space; the caller supplies time that
/// already runs at the match's speed (<c>slowmo</c>), the killer's position and whether they are in sight.
///
/// <para>The view turns along the shortest arc by a share of what is left each moment. That share grows from
/// nothing over <see cref="EaseInSeconds"/>, so the view leaves the angle of death gently instead of jerking.</para>
///
/// <para>The outline is lit from the moment of death, burns down over <see cref="HideSeconds"/> while the killer is
/// behind something, comes back within <see cref="ShowSeconds"/> when they step out, and is over after
/// <see cref="HighlightSeconds"/> whatever happens.</para>
/// </summary>
public sealed class KillerCamera
{
    public const float DefaultHighlightSeconds = 4f;
    /// <summary>From dark to full when the killer comes (back) into view.</summary>
    public const float ShowSeconds = 0.15f;
    /// <summary>From full to dark once a wall is in the way.</summary>
    public const float HideSeconds = 2f;
    /// <summary>The last stretch of the highlight's life, over which it always fades.</summary>
    public const float FinalFadeSeconds = 0.5f;
    /// <summary>A killer behind a wall at the moment of death is lit for this long before the fade starts, so there
    /// is always something to look for.</summary>
    public const float GraceSeconds = 0.2f;

    private const float EaseInSeconds = 0.8f;
    private const float FollowRate = 7f;
    private const float BannerFadeSeconds = 0.25f;

    private Vector3 _direction = Vector3.UnitX;
    private float _yaw;
    private float _sight;

    /// <summary>The killer's network id, 0 when nobody is being watched.</summary>
    public int KillerId { get; private set; }
    public bool Active => KillerId != 0;
    /// <summary>Seconds since the death, at the match's speed.</summary>
    public float Age { get; private set; }
    /// <summary>How long the outline may stay at most. 0 = no outline.</summary>
    public float HighlightSeconds { get; set; } = DefaultHighlightSeconds;

    /// <summary>The view to draw with: pitch (down is positive) and yaw in degrees, never any roll.</summary>
    public Vector3 Angles { get; private set; }

    /// <summary>The outline is still within its life, though it may be dark for the moment.</summary>
    public bool Highlighting => Active && Age < HighlightSeconds;

    /// <summary>0 (dark) to 1.</summary>
    public float Highlight
        => Highlighting ? _sight * Math.Clamp((HighlightSeconds - Age) / FinalFadeSeconds, 0f, 1f) : 0f;

    /// <summary>0 to 1; the name stays for as long as the player is dead.</summary>
    public float Banner => Active ? Math.Clamp(Age / BannerFadeSeconds, 0f, 1f) : 0f;

    public void Begin(int killerId, Vector3 viewAngles)
    {
        KillerId = killerId;
        Age = 0f;
        _sight = 0f;
        QMath.AngleVectors(new Vector3(viewAngles.X, viewAngles.Y, 0f), out _direction, out _, out _);
        _yaw = viewAngles.Y;
        Angles = new Vector3(viewAngles.X, viewAngles.Y, 0f);
    }

    public void Reset()
    {
        KillerId = 0;
        Age = 0f;
        _sight = 0f;
    }

    /// <summary>Advance by <paramref name="dt"/> seconds of match time.</summary>
    /// <param name="from">The point the view turns about.</param>
    /// <param name="killer">Where to look, or null while the killer has no position (dead themselves, gone).
    /// The view then rests where it is.</param>
    /// <param name="inSight">Nothing solid between the camera and the killer.</param>
    public void Update(float dt, Vector3 from, Vector3? killer, bool inSight)
    {
        if (!Active || !(dt > 0f))
            return;
        // A long hitch must not finish the turn in one step.
        dt = MathF.Min(dt, 0.1f);
        float middle = Age + dt * 0.5f;
        Age += dt;

        bool lit = killer is not null && (inSight || Age <= GraceSeconds);
        _sight = Math.Clamp(_sight + (lit ? dt / ShowSeconds : -dt / HideSeconds), 0f, 1f);

        if (killer is not { } target)
            return;
        // A visible killer can still be followed after the outline timer ends. Behind
        // cover, ease off with the actual outline and hold the last angle once it goes dark.
        float tracking = inSight ? 1f : Highlight;
        if (tracking <= 0.001f)
            return;
        Vector3 wanted = target - from;
        float length = wanted.Length();
        if (!(length > 1f) || !float.IsFinite(length))
            return;
        float ease = Math.Clamp(middle / EaseInSeconds, 0f, 1f);
        ease = ease * ease * (3f - 2f * ease);
        Turn(wanted / length, 1f - MathF.Exp(-FollowRate * ease * tracking * dt));
    }

    private void Turn(Vector3 wanted, float share)
    {
        float cos = Math.Clamp(Vector3.Dot(_direction, wanted), -1f, 1f);
        if (cos > 0.9999995f)
        {
            _direction = wanted;
        }
        else
        {
            Vector3 axis = Vector3.Cross(_direction, wanted);
            // Straight behind: every way round is equally short, so go round level rather than over the top.
            axis = axis.LengthSquared() > 1e-8f ? Vector3.Normalize(axis)
                : MathF.Abs(_direction.Z) < 0.99f ? Vector3.UnitZ : Vector3.UnitY;
            _direction = Vector3.Normalize(
                Vector3.Transform(_direction, Quaternion.CreateFromAxisAngle(axis, MathF.Acos(cos) * share)));
        }

        float flat = MathF.Sqrt(_direction.X * _direction.X + _direction.Y * _direction.Y);
        // Looking straight up or down there is no yaw to read; keep the last one instead of spinning.
        if (flat > 0.001f)
            _yaw = MathF.Atan2(_direction.Y, _direction.X) * QMath.Rad2Deg;
        Angles = new Vector3(-MathF.Atan2(_direction.Z, flat) * QMath.Rad2Deg, _yaw, 0f);
    }
}
