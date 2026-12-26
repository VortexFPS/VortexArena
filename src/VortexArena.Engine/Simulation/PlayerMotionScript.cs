using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Scripted player movement for looking at and measuring animation: a list of held inputs run through a
/// small Quake-style walk/air move over a floor whose height depends only on X. It gives the animation lab
/// (<c>--anim-lab</c>) and the tests the same repeatable footage without a map, a server or a network.
/// It is not the game's physics; only speeds, accelerations and arcs are meant to match.
/// </summary>
public sealed class PlayerMotionScript
{
    /// <summary>Inputs held for <paramref name="Seconds"/>. Move is (forward, left), each -1..1.</summary>
    public readonly record struct Step(string Label, float Seconds, Vector2 Move = default, float Speed = 360f,
        float YawRate = 0f, bool Jump = false, bool Crouch = false, bool Switch = false, bool Shoot = false,
        Blow? Dies = null);

    /// <summary>What kills somebody: the speed it gives the body, and where it hit, both as the player faces.</summary>
    public readonly record struct Blow(Vector3 Kick, Vector3 At);

    /// <summary>Distance from the origin down to the soles.</summary>
    public const float FeetBelowOrigin = 24f;
    private const float HalfWidth = 16f, StepHeight = 31f, Gravity = 800f, JumpSpeed = 260f;

    public string Name { get; }
    public IReadOnlyList<Step> Steps { get; }
    public Func<float, float> Height { get; }
    public float Duration { get; }

    /// <summary>Weapon ids a <see cref="Step.Switch"/> goes through, one after the other.</summary>
    public IReadOnlyList<int> Arsenal { get; set; } = Array.Empty<int>();

    private float _yaw, _time, _change = float.PositiveInfinity, _shot = float.NegativeInfinity;
    private int _weapon, _step = -1;
    private Vector3 _origin, _velocity;
    private bool _onGround = true, _dead;
    private float _died;

    /// <summary>Called when somebody dies, with the place of the hit from their origin.</summary>
    public Action<Vector3>? Killed { get; set; }

    public PlayerMotionScript(string name, IReadOnlyList<Step> steps, Func<float, float>? height = null, float startX = 0f)
    {
        Name = name;
        Steps = steps;
        Height = height ?? (_ => 0f);
        foreach (Step s in steps) Duration += s.Seconds;
        _origin = new Vector3(startX, 0, 0);
        _origin.Z = Support(_origin) + FeetBelowOrigin;
    }

    public Step Current
    {
        get
        {
            float t = _time;
            foreach (Step s in Steps)
                if ((t -= s.Seconds) < 0) return s;
            return Steps[^1];
        }
    }

    public bool Finished => _time >= Duration - 1e-4f;

    /// <summary>The highest floor anywhere under the player's box, which is what holds the origin up.</summary>
    private float Support(Vector3 at)
    {
        float top = float.NegativeInfinity;
        for (float x = -HalfWidth; x <= HalfWidth; x += 2f)
            top = MathF.Max(top, Height(at.X + x));
        return top;
    }

    /// <summary>A vertical ground probe against the routine's floor.</summary>
    public bool Trace(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
    {
        float h = Height(from.X), slope = Height(from.X + 0.5f) - Height(from.X - 0.5f);
        point = new Vector3(from.X, from.Y, h);
        normal = MathF.Abs(slope) > 1.5f ? Vector3.UnitZ : Vector3.Normalize(new Vector3(-slope, 0, 1));
        return h <= from.Z && h >= to.Z;
    }

    /// <summary>The same floor as solid ground for a <see cref="Ragdoll"/>, walls included.</summary>
    public RagdollHit Solid(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
    {
        const float cell = 4f, edge = 0.01f;
        (point, normal) = (to, Vector3.UnitZ);
        if (from.Z < Height(from.X)) return RagdollHit.Inside;
        Vector3 d = to - from;
        int index = (int)MathF.Floor(from.X / cell), last = (int)MathF.Floor(to.X / cell), way = MathF.Sign(d.X);
        for (float t = 0f; ; index += way)
        {
            float left = index * cell, a = Height(left + edge), b = Height(left + cell - edge), slope = (b - a) / cell;
            float leave = index == last ? 1f : ((way > 0 ? left + cell : left) - from.X) / d.X;
            float Above(float s) => from.Z + d.Z * s - a - slope * (from.X + d.X * s - left);
            float before = Above(t), after = Above(leave);
            if (after < 0f)
            {
                float s = before <= 0f ? t : t + (leave - t) * before / (before - after);
                point = from + d * s;
                normal = Vector3.Normalize(new Vector3(-slope, 0f, 1f));
                return RagdollHit.Surface;
            }
            if (index == last) return RagdollHit.Clear;
            t = leave;
            float wall = Height(left + (way > 0 ? cell + edge : -edge));
            if (from.Z + d.Z * t < wall - 0.01f)
            {
                point = from + d * t;
                normal = new Vector3(-way, 0f, 0f);
                return RagdollHit.Surface;
            }
        }
    }

    /// <summary>Advance by <paramref name="dt"/> and write the result onto <paramref name="e"/>.</summary>
    public void Advance(float dt, Entity e)
    {
        const float tick = 1f / 240f;
        for (float left = dt; left > 1e-6f; left -= tick)
            Tick(MathF.Min(tick, left));
        e.Origin = _origin;
        e.Velocity = _velocity;
        e.Angles = new Vector3(0, _yaw, 0);
        e.Flags = _onGround ? e.Flags | EntFlags.OnGround : e.Flags & ~EntFlags.OnGround;
        e.IsDucked = Current.Crouch;
        e.MaxHealth = 100f;
        e.Health = _dead ? -10f : 100f;
        e.DeadState = _dead ? DeadFlag.Dying : DeadFlag.No;
        if (_dead) (e.UpperAction, e.AnimActionTime) = ((byte)AnimDecide.AnimUpperAction.Die1, _died);
        else Handle(dt, e);
    }

    // The two halves of a weapon change last as long as in the game, and a held trigger fires every 0.6 s.
    private void Handle(float dt, Entity e)
    {
        const float half = 0.2f, refire = 0.6f;
        int step = 0;
        for (float t = _time; step < Steps.Count - 1 && (t -= Steps[step].Seconds) >= 0f; step++) { }
        if (step != _step && Steps[step].Switch && Arsenal.Count > 1) _change = 0f;
        else _change += dt;
        _step = step;
        if (Arsenal.Count > 0)
        {
            if (_change >= 2f * half && e.WepPhase != 0) _weapon = (_weapon + 1) % Arsenal.Count;
            if (_change >= half && e.WepPhase == 2) (e.UpperAction, e.AnimActionTime) = ((byte)AnimDecide.AnimUpperAction.Draw, _time);
            e.ActiveWeaponId = Arsenal[_weapon];
            e.WepPhase = (byte)(_change < half ? 2 : _change < 2f * half ? 1 : 0);
            e.SwitchingWeapon = e.WepPhase == 0 ? -1 : Arsenal[(_weapon + 1) % Arsenal.Count];
        }
        if (Steps[step].Shoot && _time - _shot > refire)
        {
            _shot = _time;
            (e.UpperAction, e.AnimActionTime) = ((byte)AnimDecide.AnimUpperAction.Shoot, _time);
        }
    }

    private void Tick(float dt)
    {
        Step s = Current;
        _time += dt;
        if (s.Dies is { } blow != _dead)
        {
            _dead = !_dead;
            if (_dead)
            {
                Matrix4x4 facing = Matrix4x4.CreateRotationZ(_yaw * (MathF.PI / 180f));
                _velocity += Vector3.Transform(s.Dies!.Value.Kick, facing);
                _onGround = false;
                _died = _time;
                Killed?.Invoke(Vector3.Transform(s.Dies.Value.At, facing));
            }
            else _velocity = default;
        }
        if (_dead)
        {
            Toss(dt);
            return;
        }
        _yaw += s.YawRate * dt;
        QMath.AngleVectors(new Vector3(0, _yaw, 0), out Vector3 fwd, out Vector3 right, out _);
        Vector3 wish = fwd * s.Move.X - right * s.Move.Y;
        float top = s.Speed * (s.Crouch ? 0.5f : 1f) * MathF.Min(1f, wish.Length());
        if (wish != Vector3.Zero) wish = Vector3.Normalize(wish);
        // Strafing in the air turns the flight quickly but only pushes to 100 u/s; that is where bunny hopping
        // gets its speed from.
        bool strafing = !_onGround && s.Move.X == 0f;
        if (strafing) top = MathF.Min(top, 100f);
        Vector3 flat = _velocity with { Z = 0 };

        if (_onGround && s.Jump)
        {
            _velocity.Z = JumpSpeed;
            _onGround = false;
        }
        if (_onGround)
        {
            float speed = flat.Length();
            if (speed > 0) flat *= MathF.Max(0, speed - dt * MathF.Max(speed, 100f) * 6f) / speed;
            if (flat.LengthSquared() < 1f && top == 0) flat = Vector3.Zero;
        }
        float add = top - Vector3.Dot(flat, wish);
        if (add > 0) flat += wish * MathF.Min(add, strafing ? 1800f * dt : (_onGround ? 15f : 3f) * dt * top);

        float vz = _velocity.Z;
        _origin += flat * dt;
        float floor = Support(_origin) + FeetBelowOrigin;
        if (_onGround)
        {
            vz = 0;
            if (floor < _origin.Z - StepHeight) _onGround = false; // walked off a ledge
            else _origin.Z = floor;
        }
        if (!_onGround)
        {
            _origin.Z += vz * dt - 0.5f * Gravity * dt * dt;
            vz -= Gravity * dt;
            if (vz <= 0 && _origin.Z <= floor)
            {
                _origin.Z = floor;
                vz = 0;
                _onGround = true;
            }
        }
        _velocity = flat with { Z = vz };
    }

    // A corpse flies like a thrown thing and stops dead where it lands.
    private void Toss(float dt)
    {
        if (_onGround) return;
        Vector3 next = _origin + _velocity * dt;
        if (Support(next) + FeetBelowOrigin > _origin.Z + 1f)
        {
            (next.X, next.Y) = (_origin.X, _origin.Y);
            _velocity.X = _velocity.Y = 0f;
        }
        _velocity.Z -= Gravity * dt;
        float floor = Support(next) + FeetBelowOrigin;
        if (_velocity.Z <= 0f && next.Z <= floor)
        {
            next.Z = floor;
            _velocity = default;
            _onGround = true;
        }
        _origin = next;
    }

    // ------------------------------------------------------------------------------------------------
    //  The stock routines
    // ------------------------------------------------------------------------------------------------

    public static readonly string[] Names = { "run", "walk", "directions", "turn", "jump", "hop", "bunnyhop", "crouch", "terrain", "switch", "fight",
        "die", "dierun", "dieblast", "dieplaces" };

    public static PlayerMotionScript Named(string name)
    {
        static Vector2 M(float f, float l = 0) => new(f, l);
        const float d = 0.7071f;
        return name switch
        {
            "walk" => new(name, new Step[]
            {
                new("stand", 0.4f), new("creep 60", 1.6f, M(1), 60), new("walk 120", 1.8f, M(1), 120),
                new("jog 200", 1.8f, M(1), 200), new("run 360", 1.4f, M(1)), new("walk 120", 1.4f, M(1), 120),
                new("stand", 0.8f), new("walk back 100", 1.6f, M(-1), 100), new("stand", 0.6f),
            }),
            "directions" => new(name, new Step[]
            {
                new("forward", 0.9f, M(1)), new("forward left", 0.9f, M(d, d)), new("left", 0.9f, M(0, 1)),
                new("back left", 0.9f, M(-d, d)), new("back", 0.9f, M(-1)), new("back right", 0.9f, M(-d, -d)),
                new("right", 0.9f, M(0, -1)), new("forward right", 0.9f, M(d, -d)), new("left", 0.5f, M(0, 1)),
                new("right", 0.5f, M(0, -1)), new("left", 0.5f, M(0, 1)), new("stand", 0.6f),
            }),
            "turn" => new(name, new Step[]
            {
                new("stand", 0.4f), new("turn slowly", 2f, YawRate: 60), new("stand", 0.5f),
                new("turn", 1f, YawRate: -180), new("stand", 0.6f), new("flick", 0.2f, YawRate: 600),
                new("stand", 0.8f), new("run in a circle", 3f, M(1), YawRate: 130), new("stand", 0.6f),
            }),
            "jump" => new(name, new Step[]
            {
                new("stand", 0.4f), new("standing jump", 0.1f, Jump: true), new("stand", 1.3f),
                new("run", 0.9f, M(1)), new("running jump", 0.1f, M(1), Jump: true), new("run", 1.5f, M(1)),
                new("back", 0.8f, M(-1)), new("backward jump", 0.1f, M(-1), Jump: true), new("back", 1.2f, M(-1)),
                new("left", 0.8f, M(0, 1)), new("sideways jump", 0.1f, M(0, 1), Jump: true), new("left", 1.2f, M(0, 1)),
                new("stand", 0.8f),
            }),
            "hop" => new(name, new Step[]
            {
                new("run", 0.8f, M(1)), new("bunnyhop", 3.6f, M(1), Jump: true), new("run", 0.8f, M(1)), new("stand", 0.8f),
            }),
            // Hopping the way players do it: jump held, strafing into each turn, faster with every hop.
            "bunnyhop" => new(name, new Step[]
            {
                new("run", 0.8f, M(1)), new("take off", 0.3f, M(1), Jump: true),
                new("strafe left", 0.6f, M(0, 1), Jump: true, YawRate: 75), new("strafe right", 0.66f, M(0, -1), Jump: true, YawRate: -85),
                new("strafe left", 0.66f, M(0, 1), Jump: true, YawRate: 80), new("strafe right", 0.66f, M(0, -1), Jump: true, YawRate: -75),
                new("strafe left", 0.66f, M(0, 1), Jump: true, YawRate: 70), new("strafe right", 0.66f, M(0, -1), Jump: true, YawRate: -65),
                new("land running", 1.1f, M(1)), new("hop sideways", 1.4f, M(0, 1), Jump: true),
                new("hop backward", 1.4f, M(-1), Jump: true), new("land and stop", 1.4f),
            }),
            "switch" => new(name, new Step[]
            {
                new("stand", 0.8f), new("switch", 1.1f, Switch: true), new("switch", 1.1f, Switch: true), new("switch", 1.1f, Switch: true),
                new("run", 0.9f, M(1)), new("switch running", 1.1f, M(1), Switch: true), new("switch running", 1.1f, M(1), Switch: true),
                new("strafe", 0.4f, M(0, 1)), new("switch strafing", 1f, M(0, 1), Switch: true),
                new("switch in a jump", 0.9f, M(0, 1), Switch: true, Jump: true), new("stand", 0.7f),
            }),
            "fight" => new(name, new Step[]
            {
                new("look around", 6f), new("shoot", 1.3f, Shoot: true), new("stand", 1.8f), new("run", 1.2f, M(1)),
                new("run and shoot", 1.6f, M(1), Shoot: true), new("run", 2f, M(1)), new("strafe and shoot", 0.8f, M(0, 1), Shoot: true),
                new("strafe and shoot", 0.8f, M(0, -1), Shoot: true), new("stand", 1f),
            }),
            "crouch" => new(name, new Step[]
            {
                new("stand", 0.4f), new("crouch", 0.8f, Crouch: true), new("crouch walk", 1.6f, M(1), Crouch: true),
                new("crouch left", 1.2f, M(0, 1), Crouch: true), new("crouch back", 1.2f, M(-1), Crouch: true),
                new("run", 1f, M(1)), new("stand", 0.6f),
            }),
            "terrain" => new(name, new Step[]
            {
                new("stand", 0.3f), new("run up stairs", 1.9f, M(1), 300), new("walk down a ramp", 2.6f, M(1), 160),
                new("stand on the ramp", 0.7f), new("run off a ledge", 1.6f, M(1), 320), new("stand", 0.6f),
            }, Course, -40f),
            // Shot while standing: from the front, the back, the side, in the head, in the leg, by a charged shot.
            "die" => new(name, new Step[]
            {
                new("stand", 0.4f), new("shot in the chest", 2.6f, Dies: new(new(-70, 10, 0), new(8, 3, 12))),
                new("stand", 0.3f), new("shot in the back", 2.6f, Dies: new(new(75, 0, 0), new(-8, -3, 8))),
                new("stand", 0.3f), new("shot from the left", 2.6f, Dies: new(new(0, -80, 0), new(0, 8, 6))),
                new("stand", 0.3f), new("shot in the head", 2.6f, Dies: new(new(-110, 0, 10), new(5, 0, 32))),
                new("stand", 0.3f), new("bled out", 2.6f, Dies: new(new(0, 0, 0), new(0, 0, 0))),
                new("crouch", 0.5f, Crouch: true), new("shot crouching", 2.4f, Crouch: true, Dies: new(new(-60, 30, 0), new(8, 0, 0))),
            }),
            "dierun" => new(name, new Step[]
            {
                new("run", 0.8f, M(1)), new("shot running", 2.8f, Dies: new(new(-90, 0, 0), new(8, -4, 12))),
                new("run", 0.9f, M(1)), new("shot in the back", 2.8f, Dies: new(new(120, 20, 0), new(-8, 4, 10))),
                new("strafe", 0.9f, M(0, 1)), new("shot strafing", 2.8f, Dies: new(new(-100, 0, 0), new(8, 2, 6))),
                new("run", 0.7f, M(1)), new("jump", 0.25f, M(1), Jump: true), new("shot in the air", 2.8f, Dies: new(new(-80, -40, 0), new(8, 0, 12))),
            }),
            "dieblast" => new(name, new Step[]
            {
                new("stand", 0.4f), new("rocket at the feet", 3.2f, Dies: new(new(-220, 60, 380), new(8, -2, -20))),
                new("run", 0.7f, M(1)), new("rocket from behind", 3.2f, Dies: new(new(330, 0, 260), new(-12, 0, -4))),
                new("stand", 0.4f), new("charged vortex", 3f, Dies: new(new(-420, 0, 60), new(8, 2, 14))),
                new("stand", 0.4f), new("blown aside", 3.2f, Dies: new(new(40, 460, 240), new(0, -10, 0))),
            }),
            // Up the stairs, down the ramp, over the ledge, against a wall.
            "dieplaces" => new(name, new Step[]
            {
                new("run up stairs", 0.75f, M(1), 300), new("shot on the stairs", 3f, Dies: new(new(-160, 0, 40), new(8, 2, 12))),
                new("run up stairs", 1.3f, M(1), 300), new("shot on the ramp", 3f, Dies: new(new(120, 20, 20), new(-8, 2, 8))),
                new("run down", 1.1f, M(1), 320), new("over the ledge", 3f, Dies: new(new(160, 0, 60), new(-8, 0, 10))),
                new("run", 0.4f, M(1)), new("against the wall", 3f, Dies: new(new(420, 0, 180), new(-8, 0, 0))),
            }, x => x < 1240 ? Course(x) : 60f, -40f),
            _ => new("run", new Step[]
            {
                new("stand", 0.6f), new("run", 2f, M(1)), new("stand", 0.8f), new("run back", 1.6f, M(-1)),
                new("run", 1.2f, M(1)), new("stand", 0.8f),
            }),
        };
    }

    // Eight 12-unit steps, a landing, a ramp down, a short shelf and a drop.
    private static float Course(float x) => x switch
    {
        < 60 => 0,
        < 316 => 12 * (1 + MathF.Floor((x - 60) / 32)),
        < 420 => 96,
        < 820 => 96 - (x - 420) * 0.35f,
        < 900 => -44,
        _ => -134,
    };
}
