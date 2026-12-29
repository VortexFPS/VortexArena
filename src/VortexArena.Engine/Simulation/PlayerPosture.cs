using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Carries a player's trunk over the legs <see cref="PlayerGait"/> walks. The trunk leans into a push and back
/// against a stop, banks into a turn, swings its shoulders against the hips at every stride, folds over a landing
/// and opens up in a jump. Each of these is a soft spring that goes a little too far and comes back, which is what
/// makes it look like weight instead of a pose.
/// <para>All results are rotations in model space (X ahead, Y left, Z up) on top of the clip.
/// <see cref="PlayerSkeleton"/> spreads them along the spine and keeps the gaze and the gun almost still, so the
/// way a player aims stays readable.</para>
/// </summary>
internal sealed class PlayerPosture
{
    /// <summary>What the legs are doing. Speeds and accelerations are along the body's own axes, in units of a
    /// stock-sized player. Beat is the cycle of a running player: X the forward reach of the right hip, Y the side
    /// the weight is on (left positive), Z the depth of the stance. Hips is how far they are turned from the aim.</summary>
    internal readonly record struct Drive(Vector2 Velocity, Vector2 Push, float YawRate, float Run, float Move,
        float Duck, bool Air, float Rise, float Sag, float Height, Vector3 Beat, float Hips = 0f);

    // A spring that overshoots, exact for any step.
    internal struct Swing
    {
        public float Value, Speed;

        public void Step(float target, float rate, float damping, float dt)
        {
            float x = Value - target, fall = damping * rate, turn = rate * MathF.Sqrt(1f - damping * damping);
            var (s, c) = MathF.SinCos(turn * dt);
            float decay = MathF.Exp(-fall * dt), b = (Speed + fall * x) / turn;
            Value = target + decay * (x * c + b * s);
            Speed = decay * (Speed * c - (fall * b + turn * x) * s);
        }

        // Hang on something that just moved by this much, keeping the speed of its own.
        public void Carry(float moved, float rate, float damping, float dt)
        {
            float speed = moved / MathF.Max(dt, 1e-5f);
            Value -= moved;
            Speed -= speed;
            Step(0f, rate, damping, dt);
            Speed += speed;
        }
    }

    private const float Deg = MathF.PI / 180f;
    private const float AsideRate = 7f;

    private Swing _ahead, _curl, _turn, _arms, _hang;
    private PlayerGait.Spring _aside;
    private float _height, _clock;
    private bool _started;

    /// <summary>The bend of the trunk, as a rotation vector: the direction is the axis, the length the angle.</summary>
    public Vector3 Lean { get; private set; }
    /// <summary>What the stride adds at the shoulders: roll and yaw against the hips, and a nod.</summary>
    public Vector3 Stride { get; private set; }
    /// <summary>How far the arms trail the trunk, up positive, for their weight. In units.</summary>
    public float ArmLag { get; private set; }
    /// <summary>Slow shift of the weight from leg to leg while standing, -1..1.</summary>
    public float Rest { get; private set; }

    public void Reset() => _started = false;

    public void Advance(in Drive d, float dt)
    {
        if (!_started)
        {
            _started = true;
            _ahead = _curl = _turn = _arms = _hang = default;
            _aside = default;
            _height = d.Height;
            (_ahead.Value, _aside.Value) = Aim(d);
        }
        _clock += dt;

        var (ahead, aside) = Aim(d);
        _ahead.Step(ahead, 11f, 0.7f, dt);
        // Sideways the whole body has to be tipped over the feet, which takes a moment and never overshoots. Quick
        // changes from side to side are over before it gets far.
        _aside.Step(aside, AsideRate, dt);

        // Folding over the knees on a landing; opening up on the way into a jump and closing around the top.
        float top = 1f - MathF.Min(1f, MathF.Abs(d.Rise) / 260f);
        float curl = d.Air ? float.Lerp(d.Rise > 0f ? -9f : 1f, 8f, top * top * (3f - 2f * top)) * Deg : 0f;
        curl += Math.Clamp(-d.Sag * 1.5f, -4f, 19f) * Deg;
        _curl.Step(curl, 15f, 0.65f, dt);

        // The chest comes round a moment after the head, and gives way a little to hips that run another way.
        _turn.Step(-0.26f * MathF.Tanh(d.YawRate * 0.055f / 0.26f) + 0.24f * d.Hips, 18f, 0.7f, dt);

        // The arms and the gun hang on the chest by a spring of their own. They keep their speed when the trunk
        // changes its own, so they float up when it drops away and sink when it is caught.
        const float armRate = 19f, armDamping = 0.5f;
        float moved = d.Height - _height;
        _height = d.Height;
        if (MathF.Abs(moved) > 60f * MathF.Max(dt * 60f, 0.2f)) moved = _arms.Speed * dt;
        _arms.Carry(moved, armRate, armDamping, dt);
        // Folding around the top of a jump takes the gun down with the head, or the player would hide behind it.
        _hang.Step(d.Air ? 1.5f * top : 0f, 12f, 0.9f, dt);
        ArmLag = 3f * MathF.Tanh((_arms.Value - _hang.Value) / 3f);

        float calm = 1f - 0.45f * d.Duck, still = 1f - d.Move;
        float breath = MathF.Sin(_clock * (MathF.Tau / 3.7f));
        Rest = still * MathF.Tanh(2.4f * MathF.Sin(_clock * (MathF.Tau / 7.3f))); // stays on a leg for a while
        Lean = (new Vector3(-_aside.Value, _ahead.Value + _curl.Value, 0f)
            + new Vector3(0f, 0.9f * Deg * breath * still, 0f)) * calm + new Vector3(0f, 0f, _turn.Value);
        float swing = float.Lerp(4.5f, 7f, d.Run), nod = float.Lerp(0.4f, 0.9f, d.Run), roll = float.Lerp(1.5f, 2f, d.Run);
        Stride = new Vector3(-roll * d.Beat.Y, nod * d.Beat.Z, swing * d.Beat.X) * (Deg * calm);
    }

    // The lean that balances what the legs do: into the way we go, more so while speeding up, back while braking.
    // Off the ground nothing can be pushed against: a blast throws the hips out from under the shoulders, and a
    // curve is flown lying into it.
    private static (float Ahead, float Aside) Aim(in Drive d)
    {
        Vector2 go = d.Velocity / 360f, push = d.Push / 2400f;
        go = go.Length() > 1.4f ? go * (1.4f / go.Length()) : go;
        float hard = push.Length();
        if (hard > 1e-4f) push *= MathF.Tanh(hard) / hard;
        float ahead = go.X > 0f ? 8f * go.X : 2.5f * go.X, aside = 5f * go.Y;
        if (d.Air) return ((ahead - 4.8f * push.X) * Deg, (aside + 9f * MathF.Tanh(d.Push.Y / 700f)) * Deg);
        return ((ahead + 8f * push.X) * Deg, (aside + 2.5f * push.Y) * Deg);
    }
}
