using System.Numerics;
using Spring = VortexArena.Engine.Simulation.PlayerGait.Spring;
using Swing = VortexArena.Engine.Simulation.PlayerPosture.Swing;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// How a player carries the head and the gun on top of the trunk <see cref="PlayerPosture"/> bends. Both hang on
/// springs of their own: the head turns first, looks around while nothing happens and nods when the body is caught;
/// the gun trails turns and starts, sways with the stride, sinks to an easy carry between fights and comes up at
/// once for a shot. While weapons change it goes down to the right hip in one hand.
/// <para>Angles are rotation vectors in model space (X ahead, Y left, Z up), distances are in units of a
/// stock-sized player.</para>
/// </summary>
internal sealed class PlayerCarriage
{
    private const float Deg = MathF.PI / 180f;

    private Swing _nod, _back, _aside, _trail, _lift;
    private Spring _lookX, _lookY, _strideX, _strideY, _carry, _float;
    private float _height, _calm, _wait, _sinceShot;
    private Vector2 _glance;
    private uint _dice = 1;
    private bool _started, _wasAir;

    /// <summary>Turn of the head away from where the player aims.</summary>
    public Vector3 Head { get; private set; }
    public Vector3 GunShift { get; private set; }
    public Vector3 GunTurn { get; private set; }
    /// <summary>How far the elbows swing out around the line from shoulder to hand.</summary>
    public float GunElbow { get; private set; }
    public float SupportElbow { get; private set; }
    /// <summary>0 with the gun up, 1 with it down at the hip.</summary>
    public float Holster { get; private set; }
    /// <summary>Fore and aft swing of a free hand, -1..1.</summary>
    public float FreeSwing { get; private set; }

    public void Reset() => _started = false;

    /// <param name="shot">The player is shooting or hitting.</param>
    /// <param name="lower">How far a weapon change has taken the gun down, 0..1.</param>
    public void Advance(in PlayerPosture.Drive d, float armLag, bool shot, float lower, uint seed, float dt)
    {
        if (!_started)
        {
            _started = true;
            _nod = _back = _aside = _trail = _lift = default;
            _wasAir = d.Air;
            _lookX = _lookY = _strideX = _strideY = _carry = _float = default;
            _height = d.Height;
            _calm = _wait = 0f;
            _sinceShot = 10f;
            _glance = default;
            _dice = seed * 2654435761u | 1u;
        }
        if (dt <= 0f) return;
        _sinceShot = shot ? 0f : _sinceShot + dt;
        float up = lower * lower * (3f - 2f * lower);
        Holster = up;

        // Head. Standing around, it looks here and there and always comes back.
        _calm = d.Move < 0.05f && !d.Air && _sinceShot > 1.5f && lower <= 0f && MathF.Abs(d.YawRate) < 0.3f ? _calm + dt : 0f;
        if (_calm < 0.9f)
            (_glance, _wait) = (default, 0f);
        else if ((_wait -= dt) <= 0f)
        {
            _glance = _glance == default || Roll() > 0.45f ? new(17f * (2f * Roll() - 1f), 5f * Roll() - 2f) : default;
            _wait = 0.8f + 2.2f * Roll();
        }
        Vector2 go = d.Velocity / 360f;
        // A moving player leads with the eyes: into a turn, and a little toward where the feet go.
        float yaw = _glance.X + 6f * MathF.Tanh(1.2f * go.Y) + 6f * MathF.Tanh(d.YawRate * 0.3f) - 7f * up;
        _lookX.Step(yaw, 11f, dt);
        _lookY.Step(_glance.Y + 8f * up, 11f, dt);
        float moved = d.Height - _height;
        _height = d.Height;
        if (MathF.Abs(moved) > 60f * MathF.Max(dt * 60f, 0.2f)) moved = _nod.Speed * dt;
        _nod.Carry(moved, 21f, 0.55f, dt);
        float nod = -4f * MathF.Tanh(_nod.Value * 0.3f);
        Head = new Vector3(-0.14f * _lookX.Value, _lookY.Value + nod, _lookX.Value) * Deg;

        // Gun. Its weight stays behind when the body starts, stops or turns.
        Vector2 push = d.Air ? default : d.Push / 2400f;
        _back.Step(-1.5f * MathF.Tanh(push.X), 13f, 0.45f, dt);
        _aside.Step(-1.5f * MathF.Tanh(push.Y), 13f, 0.45f, dt);
        _trail.Step(-7f * MathF.Tanh(d.YawRate * 0.22f), 13f, 0.5f, dt);
        // The arms are thrown up to help a jump, and float beside the body around its top.
        if (d.Air && !_wasAir && d.Rise > 100f) _lift.Speed += 95f * MathF.Min(d.Rise / 260f, 1.4f);
        _wasAir = d.Air;
        _lift.Step(0f, 11f, 0.6f, dt);
        _float.Step(d.Air ? 1f - MathF.Min(1f, MathF.Abs(d.Rise) / 260f) : 0f, 12f, dt);
        // The arms swing a little after the shoulders do.
        _strideX.Step(d.Beat.X, 17f, dt);
        _strideY.Step(d.Beat.Y, 17f, dt);
        float swing = 1.5f * _strideX.Value, side = 1.5f * _strideY.Value;
        bool ready = _sinceShot < 1.4f;
        _carry.Step(ready ? 0f : d.Air ? 0.4f : 0.55f + 0.45f * d.Move, ready ? 30f : 4.5f, dt);
        float carry = _carry.Value * (1f - 0.5f * d.Duck), steady = ready ? 0.5f : 1f;
        GunShift = new Vector3(_back.Value + 0.5f * d.Beat.Z * steady - 0.5f * carry,
            _aside.Value + 0.8f * side * steady + 0.6f * carry,
            0.45f * d.Beat.Z * steady - 1.4f * carry + steady * _lift.Value);
        GunTurn = new Vector3(-2.2f * side * steady - 4f * MathF.Tanh(go.Y),
            8f * carry - 1.1f * armLag - 1.2f * steady * _lift.Value + 0.9f * d.Beat.Z * steady,
            _trail.Value + 2f * swing * steady + (4f + 5f * d.Move) * carry) * Deg;
        GunElbow = (5f * swing + 5f * _aside.Value + 9f * _float.Value) * Deg;
        SupportElbow = (5f * swing + 5f * _aside.Value - 9f * _float.Value) * Deg;
        FreeSwing = Math.Clamp(swing, -1f, 1f);
    }

    private float Roll()
    {
        _dice ^= _dice << 13;
        _dice ^= _dice >> 17;
        _dice ^= _dice << 5;
        return (_dice & 0xffffff) / (float)0x1000000;
    }
}
