using System.Numerics;
using VortexArena.Common.Math;
using R = VortexArena.Engine.Simulation.RagdollRig;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The body of a dead player: it takes over from the last live pose with the speed that every limb had, reacts to
/// what killed it (<see cref="DeathReaction"/>), goes limp and comes to rest on whatever it lands on.
/// <para>The server simulates the bodies (<see cref="Fall"/>) and sends them to everybody, who then draw them in the same
/// place (<see cref="Follow"/>). A client only simulates one itself (<see cref="Advance"/>) when the server sends none,
/// and then keeps it near the corpse that the server knows.</para>
/// </summary>
public sealed class Ragdoll
{
    /// <summary>
    /// How a player died. <paramref name="Velocity"/> is what they were doing just before, <paramref name="Kick"/> what the
    /// last hit added to it, and <paramref name="Hit"/> where that landed, in world space. <paramref name="Limp"/> bodies
    /// were dead before anybody here saw them, so they only fall.
    /// </summary>
    public readonly record struct Death(Vector3 Origin, float Yaw, Vector3 Velocity, Vector3 Kick, Vector3? Hit,
        bool OnGround, int Seed, bool Limp = false);

    /// <summary>Where the server has the corpse now.</summary>
    public readonly record struct Corpse(Vector3 Origin, float Yaw, Vector3 Velocity, RagdollPlatform? On = null, bool Submerged = false);

    private const float SettleAfter = 0.35f, GiveUpAfter = 9f;
    private const float Brake = 6f; // share of its speed, each second
    private const float Leash = 40f, Lost = 400f;

    private readonly RagdollRig _rig;
    private readonly RagdollSolver _solver;
    private readonly DeathReaction _reaction;
    private readonly BoneMatrix[] _follow;        // each bone as its body carries it
    private readonly BoneMatrix[] _local;         // finger bones against their parents, as they gripped
    private readonly bool _limp;
    private readonly float _scale;
    private Vector3 _base;                        // the solver's zero in the world
    private Vector3 _corpseVelocity, _carried;
    private float _carriedYaw;
    private double _clock, _simulated;
    private float _still;
    private int _touched;
    private Vector3 _leadOff;                     // how far this body was from the one it follows, when it began to
    private Quaternion[]? _leadTurns;
    private float _leadAge;

    private readonly Vector3[] _marks = new Vector3[2 * R.Count]; // where both ends of every part were at _markedAt
    private double _markedAt = double.NegativeInfinity;

    /// <summary>Whether the body has come to rest. It then stays put, except that it moves along with its corpse.</summary>
    public bool Asleep { get; private set; }
    public float Age => (float)_clock;
    internal RagdollSolver Solver => _solver;
    internal DeathReaction Reaction => _reaction;

    /// <param name="pose">All bones of the last live pose, in the model's space.</param>
    /// <param name="before">The pose <paramref name="between"/> seconds earlier, or nothing if there is none.</param>
    /// <param name="turned">How far the player turned (degrees) between the two poses.</param>
    internal Ragdoll(RagdollRig rig, ReadOnlySpan<BoneMatrix> pose, ReadOnlySpan<BoneMatrix> before, float between, float turned, in Death death)
    {
        _rig = rig;
        _limp = death.Limp;
        _base = _carried = death.Origin;
        _carriedYaw = death.Yaw;
        BoneMatrix world = PlayerLegRig.Yaw(death.Yaw * (MathF.PI / 180f));
        BoneMatrix earlier = PlayerLegRig.Yaw((death.Yaw - turned) * (MathF.PI / 180f));
        _scale = pose[rig.Parts[R.Pelvis].Bone].Up.Length() / MathF.Max(1e-4f, rig.BindScale);

        var bodies = new RagdollSolver.Body[R.Count];
        var balls = new List<RagdollSolver.Ball>();
        bool moving = between is > 0.001f and < 0.1f && before.Length == pose.Length;
        // Knees that bend or push move the whole body against the player's origin. The corpse flies the way the
        // origin did, so that is not a speed of its own: at a jump it would count twice.
        float sinking = 0f;
        if (moving)
        {
            ref readonly R.Part pelvis = ref rig.Parts[R.Pelvis];
            sinking = Place(pelvis, BoneMatrix.Concat(world, pose[pelvis.Bone])).At.Z - Place(pelvis, BoneMatrix.Concat(earlier, before[pelvis.Bone])).At.Z;
        }
        for (int i = 0; i < R.Count; i++)
        {
            ref readonly R.Part part = ref rig.Parts[i];
            var (at, turn) = Place(part, BoneMatrix.Concat(world, pose[part.Bone]));
            ref RagdollSolver.Body b = ref bodies[i];
            b.At = at;
            b.Turn = turn;
            b.InvMass = 1f / part.Mass;
            b.InvInertia = Vector3.One / (part.Inertia * (_scale * _scale));
            if (moving)
            {
                // Limbs keep swinging the way they did.
                var (from, was) = Place(part, BoneMatrix.Concat(earlier, before[part.Bone]));
                b.Velocity = Short((at - from - new Vector3(0f, 0f, sinking)) / between, 260f);
                Quaternion d = turn * Quaternion.Conjugate(was);
                b.Spin = Short(new Vector3(d.X, d.Y, d.Z) * ((d.W < 0 ? -2f : 2f) / between), 9f);
            }
            b.Velocity += death.Velocity;
            bool trunk = i <= R.Head;
            foreach (R.Sphere s in part.Balls)
                balls.Add(new RagdollSolver.Ball { Body = i, Offset = s.At * _scale, Radius = s.Radius * _scale, Friction = trunk ? 0.62f : 0.8f });
        }

        var joints = new RagdollSolver.Joint[R.Count - 1];
        for (int i = 1; i < R.Count; i++)
        {
            ref RagdollSolver.Joint j = ref joints[i - 1];
            j = R.JointOf(i);
            // An ankle is where the shin ends, which is above the bone that turns the boot.
            Vector3 pivot = i is R.Foot or R.Foot + R.RightLeg
                ? bodies[j.Parent].Point(rig.Parts[j.Parent].Balls[^1].At with { X = 0, Y = 0 } * _scale)
                : world.Transform(pose[rig.Parts[i].Bone].Origin);
            j.ParentAnchor = Vector3.Transform(pivot - bodies[j.Parent].At, Quaternion.Conjugate(bodies[j.Parent].Turn));
            j.ChildAnchor = Vector3.Transform(pivot - bodies[i].At, Quaternion.Conjugate(bodies[i].Turn));
        }

        var pairs = new RagdollSolver.Pair[R.Apart.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            var (a, b) = R.Apart[i];
            ref readonly R.Part pa = ref rig.Parts[a];
            ref readonly R.Part pb = ref rig.Parts[b];
            pairs[i] = new RagdollSolver.Pair
            {
                A = a, B = b, A0 = pa.CoreA * _scale, A1 = pa.CoreB * _scale, B0 = pb.CoreA * _scale, B1 = pb.CoreB * _scale,
                Distance = (pa.Radius + pb.Radius) * _scale,
            };
        }

        _follow = new BoneMatrix[pose.Length];
        _local = new BoneMatrix[pose.Length];
        for (int i = 0; i < pose.Length; i++)
        {
            ref readonly RagdollSolver.Body b = ref bodies[rig.BodyOf[i]];
            _follow[i] = BoneMatrix.Concat(BoneMatrix.FromTRS(b.At, b.Turn, Vector3.One).InverseOrthonormal(), BoneMatrix.Concat(world, pose[i]));
            if (!rig.Finger[i]) continue;
            BoneMatrix parent = pose[rig.ParentOf[i]];
            float size = MathF.Max(1e-4f, parent.Up.Length());
            BoneMatrix m = BoneMatrix.Concat(parent.ToRigid().InverseOrthonormal(), pose[i]);
            _local[i] = new(m.Fwd / size, m.Left / size, m.Up / size, m.Origin / size);
        }

        _solver = new RagdollSolver(bodies, joints, balls.ToArray(), pairs) { Offset = _base };
        _reaction = new DeathReaction(_solver, rig, _scale, death, _base);
        _corpseVelocity = death.Velocity + death.Kick;
    }

    private (Vector3 At, Quaternion Turn) Place(in R.Part part, in BoneMatrix bone)
    {
        BoneMatrix r = bone.ToRigid();
        var axes = BoneMatrix.Concat(new BoneMatrix(r.Fwd, r.Left, r.Up, Vector3.Zero), part.Frame);
        return (bone.Origin + axes.Rotate(part.Centre) * _scale, Turn(axes));
    }

    private static Quaternion Turn(in BoneMatrix m) => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
        m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0, m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1)));

    private static Vector3 Short(Vector3 v, float most) => v.Length() is var l && l > most ? v * (most / l) : v;

    /// <summary>Something hit the corpse: <paramref name="kick"/> is the speed it gave the whole body.</summary>
    public void Hit(Vector3 at, Vector3 kick)
    {
        if (kick.LengthSquared() < 1f) return;
        _reaction.Push(at - _base, kick);
        Wake();
    }

    private void Wake()
    {
        if (!Asleep) return;
        // Its corpse may have been carried somewhere since.
        Asleep = false;
        _still = 0f;
        _simulated = _clock;
        _markedAt = double.NegativeInfinity;
    }

    /// <summary>Move on by <paramref name="dt"/> seconds.</summary>
    public void Advance(float dt, RagdollTrace? trace, in Corpse corpse)
    {
        // A corpse only ever speeds up because something hit it; falling is slower than this from one look to the next.
        Vector3 gained = corpse.Velocity - _corpseVelocity;
        bool hit = corpse.Velocity.Length() > _corpseVelocity.Length() + 90f && _clock > 0f;
        _corpseVelocity = corpse.Velocity;
        if (hit)
        {
            Settle(corpse);
            Hit(_base + _solver.Bodies[R.Abdomen].At - new Vector3(0, 0, 4f), gained);
        }
        if (Asleep) return;

        _clock += Math.Clamp(dt, 0f, 0.1f);
        while (_simulated < _clock - 1e-6)
        {
            Steer(corpse);
            Step(trace, corpse.Submerged);
            if (!Resting()) continue;
            Rest(corpse);
            break;
        }
    }

    private void Step(RagdollTrace? trace, bool submerged)
    {
        _simulated += RagdollSolver.Step;
        bool lying = _solver.Touching > 3 && _touched > 30;
        float rest = Math.Clamp((Age - 1.5f) / 4f, 0f, 1f);
        _solver.Gravity = new Vector3(0, 0, submerged ? -110f : -800f);
        _solver.Drag = (submerged ? 2.2f : 0.12f) + (lying ? 0.4f + 5f * rest : 0f);
        _solver.SpinDrag = (submerged ? 3f : 0.7f) + (lying ? 1.5f + 8f * rest : 0f);
        _reaction.Drive(_solver.Touching > 0 ? ++_touched : _touched = 0);
        _solver.Advance(trace);
    }

    // ------------------------------------------------------------------------------------------------
    //  The server's body
    // ------------------------------------------------------------------------------------------------

    /// <summary>Move on by <paramref name="dt"/> seconds with nothing but the world to hold the body.</summary>
    internal void Fall(float dt, RagdollTrace trace, bool submerged)
    {
        if (Asleep) return;
        _clock += Math.Clamp(dt, 0f, 0.1f);
        while (_simulated < _clock - 1e-6)
        {
            Step(trace, submerged);
            if (!Resting()) continue;
            Rest(default);
            break;
        }
    }

    /// <summary>The trunk is down, though the body may still slide or roll.</summary>
    internal bool Down => Asleep || _touched > 6 && _solver.Touching > 3;

    /// <summary>Something carried the body away, or turned it by <paramref name="yaw"/> degrees about <paramref name="about"/>.</summary>
    internal void Carry(Vector3 by, Vector3 about, float yaw)
    {
        // Far from the solver's zero numbers get coarse, so that is what moves.
        _base += by;
        _solver.Offset = _base;
        _solver.Shift(default); // forgets what it touched
        if (yaw == 0f) return;
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw * (MathF.PI / 180f));
        Vector3 middle = about - _base;
        foreach (ref RagdollSolver.Body b in _solver.Bodies.AsSpan())
        {
            b.At = b.LastAt = middle + Vector3.Transform(b.At - middle, turn);
            b.Turn = b.LastTurn = Quaternion.Normalize(turn * b.Turn);
            b.Velocity = Vector3.Transform(b.Velocity, turn);
            b.Spin = Vector3.Transform(b.Spin, turn);
        }
    }

    /// <summary>Every part gets <paramref name="gained"/> faster, as on a jump pad.</summary>
    internal void Launch(Vector3 gained)
    {
        Wake();
        foreach (ref RagdollSolver.Body b in _solver.Bodies.AsSpan()) b.Velocity += gained;
    }

    /// <summary>Lie down again somewhere else, because what the body lay on is gone.</summary>
    internal void Drop() => Wake();

    internal Vector3 Velocity
    {
        get
        {
            Vector3 sum = default;
            float mass = 0f;
            foreach (ref readonly RagdollSolver.Body b in _solver.Bodies.AsSpan())
            {
                sum += b.Velocity / b.InvMass;
                mass += 1f / b.InvMass;
            }
            return sum / mass;
        }
    }

    /// <summary>The middle of the trunk, and the box around all of the body but its arms and feet, in the world.</summary>
    internal (Vector3 Middle, Vector3 Low, Vector3 High) Bounds()
    {
        RagdollSolver.Body[] bodies = _solver.Bodies;
        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        float floor = float.MaxValue;
        foreach (ref readonly RagdollSolver.Ball ball in _solver.Balls.AsSpan())
        {
            Vector3 at = bodies[ball.Body].Point(ball.Offset);
            floor = MathF.Min(floor, at.Z - ball.Radius);
            if (ball.Body is >= R.UpperArm and < R.Thigh or R.Foot or R.Foot + R.RightLeg) continue;
            low = Vector3.Min(low, at - new Vector3(ball.Radius));
            high = Vector3.Max(high, at + new Vector3(ball.Radius));
        }
        low.Z = floor;
        Vector3 middle = (bodies[R.Pelvis].At + bodies[R.Abdomen].At + bodies[R.Chest].At) / 3f;
        ref readonly RagdollSolver.Body pelvis = ref bodies[R.Pelvis];
        Vector3 at0 = _base + Vector3.Lerp(pelvis.LastAt, pelvis.At, Reached) - pelvis.At;
        return (middle + at0, low + at0, high + at0);
    }

    /// <summary>The body as it is now, to be sent.</summary>
    internal RagdollFrame Frame(float time, bool still)
    {
        float t = Reached;
        ref readonly RagdollSolver.Body pelvis = ref _solver.Bodies[R.Pelvis];
        var frame = new RagdollFrame { Time = time, Still = still, Pelvis = _base + Vector3.Lerp(pelvis.LastAt, pelvis.At, t) };
        for (int i = 0; i < R.Count; i++) frame.Turns[i] = Quaternion.Slerp(_solver.Bodies[i].LastTurn, _solver.Bodies[i].Turn, t);
        return frame;
    }

    // The solver's steps do not end where the caller's do. How much of the last one has passed.
    private float Reached => Asleep ? 1f : Math.Clamp(1f - (float)((_simulated - _clock) / RagdollSolver.Step), 0f, 1f);

    // ------------------------------------------------------------------------------------------------
    //  Everybody else's
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Go where the server has the body at <paramref name="time"/>. The pose that the player died in on this client is
    /// never quite the server's, so the difference fades out over the first moments of the fall.
    /// </summary>
    internal void Follow(RagdollTrack track, float time, float dt)
    {
        Span<Quaternion> turns = stackalloc Quaternion[R.Count];
        if (!track.Sample(time, turns, out Vector3 pelvis, out bool still)) return;
        RagdollSolver.Body[] bodies = _solver.Bodies;
        _clock += Math.Clamp(dt, 0f, 0.1f);
        _simulated = _clock;
        if (_leadTurns == null)
        {
            _leadTurns = new Quaternion[R.Count];
            _leadOff = _limp ? default : bodies[R.Pelvis].At + _base - pelvis;
            for (int i = 0; i < R.Count; i++)
                _leadTurns[i] = _limp ? Quaternion.Identity : Quaternion.Normalize(bodies[i].Turn * Quaternion.Conjugate(turns[i]));
        }
        else _leadAge += dt;

        float own = Math.Clamp(1f - _leadAge / LeadFades, 0f, 1f);
        own = own * own * (3f - 2f * own);
        for (int i = 0; i < R.Count; i++)
        {
            ref RagdollSolver.Body b = ref bodies[i];
            b.Turn = own > 0f ? Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, _leadTurns[i], own) * turns[i]) : turns[i];
            if (i == 0) b.At = pelvis + _leadOff * own - _base;
            else
            {
                ref readonly RagdollSolver.Joint j = ref _solver.Joints[i - 1];
                b.At = bodies[j.Parent].Point(j.ParentAnchor) - Vector3.Transform(j.ChildAnchor, b.Turn);
            }
            (b.LastAt, b.LastTurn) = (b.At, b.Turn);
        }
        Settled = still && own == 0f && _clock > 1f;
    }

    private const float LeadFades = 0.35f;

    /// <summary>The body that this one follows has come to rest.</summary>
    internal bool Settled { get; private set; }

    /// <summary>Stop moving. From here on the body goes wherever its corpse is carried.</summary>
    internal void Rest(in Corpse corpse)
    {
        if (Asleep) return;
        Asleep = true;
        _simulated = _clock;
        (_carried, _carriedYaw) = (corpse.Origin, corpse.Yaw);
        foreach (ref RagdollSolver.Body b in _solver.Bodies.AsSpan())
        {
            (b.LastAt, b.LastTurn) = (b.At, b.Turn);
            b.Velocity = b.Spin = default;
        }
    }

    // While it lay still the body went wherever its corpse did. Make that its real place before it moves again.
    private void Settle(in Corpse corpse)
    {
        if (!Asleep || corpse.Origin == _carried) return;
        _base += corpse.Origin - _carried;
        _solver.Offset = _base;
        _carried = corpse.Origin;
    }

    // The server decides where the body roughly is, so that shots at the corpse hit what is drawn.
    private void Steer(in Corpse corpse)
    {
        ref readonly RagdollSolver.Body pelvis = ref _solver.Bodies[R.Pelvis];
        Vector3 off = corpse.Origin - _base - pelvis.At;
        if (off.LengthSquared() > Lost * Lost)
        {
            _solver.Shift(off);
            off = default;
        }
        var flat = new Vector3(off.X, off.Y, off.Z > 0 ? MathF.Max(0f, off.Z - 40f) : MathF.Min(0f, off.Z + 40f));
        float far = flat.Length();
        // The server's corpse stops dead where it lands. The body slides on from there and is slowed down, but it is never
        // dragged home; only a corpse that is on its way somewhere takes the body along.
        bool going = corpse.Velocity.LengthSquared() > 30f * 30f;
        _solver.Pull = going && far > Leash ? flat * (MathF.Min(900f, 12f * (far - Leash)) / far) : default;
        _solver.Brake = !going && far > 8f ? flat * (-Brake * MathF.Min(1f, (far - 8f) / Leash) / far) : default;
        _solver.Platform = corpse.On is not { } on ? null : new RagdollPlatform(on.Top - _base.Z,
            on.Min - new Vector2(_base.X, _base.Y), on.Max - new Vector2(_base.X, _base.Y));
    }

    // A limb that is wedged somewhere can tremble or creep for seconds. Nobody sees it as moving.
    private bool Stuck()
    {
        if (_simulated - _markedAt < 0.4) return false;
        bool stuck = _simulated - _markedAt < 0.5;
        for (int i = 0; i < R.Count; i++)
        {
            Vector3 end = _solver.Bodies[i].Point(new Vector3(0f, 0f, 6f)), at = _solver.Bodies[i].At;
            stuck &= Vector3.DistanceSquared(at, _marks[2 * i]) < 2.5f * 2.5f && Vector3.DistanceSquared(end, _marks[2 * i + 1]) < 2.5f * 2.5f;
            (_marks[2 * i], _marks[2 * i + 1]) = (at, end);
        }
        _markedAt = _simulated;
        return stuck;
    }

    private bool Resting()
    {
        if (_solver.Touching < 3)
        {
            _still = 0f;
            return Age > 3f * GiveUpAfter;
        }
        float speed = 0f, spin = 0f;
        foreach (ref readonly RagdollSolver.Body b in _solver.Bodies.AsSpan())
        {
            speed = MathF.Max(speed, b.Velocity.LengthSquared());
            spin = MathF.Max(spin, b.Spin.LengthSquared());
        }
        _still = speed < 7f * 7f && spin < 0.6f * 0.6f ? _still + RagdollSolver.Step : 0f;
        return _still > SettleAfter || Stuck() || Age > GiveUpAfter && speed < 40f * 40f;
    }

    /// <summary>
    /// Write every bone as seen from the corpse at <paramref name="origin"/> and <paramref name="angles"/> into
    /// <paramref name="pose"/>.
    /// </summary>
    internal void Write(Span<BoneMatrix> pose, Vector3 origin, Vector3 angles)
    {
        float t = Reached;
        EntityRenderAxes.Axes(angles, reversePitch: true, out Vector3 fwd, out Vector3 left, out Vector3 up);
        BoneMatrix view = new BoneMatrix(fwd, left, up, Vector3.Zero).InverseOrthonormal();
        // A resting body goes where its corpse is carried. It may lie well away from the corpse's origin, so it turns about
        // its own middle, and stays level: the ghost of a respawned player tumbles, which would swing the body through the floor.
        Vector3 eye = origin - _base, middle = default;
        if (Asleep)
        {
            foreach (ref readonly RagdollSolver.Body b in _solver.Bodies.AsSpan()) middle += b.At / R.Count;
            BoneMatrix turned = PlayerLegRig.Yaw((angles.Y - _carriedYaw) * (MathF.PI / 180f));
            view = BoneMatrix.Concat(view, new BoneMatrix(turned.Fwd, turned.Left, turned.Up, middle + _base - _carried));
            eye = middle;
        }

        Span<BoneMatrix> bodies = stackalloc BoneMatrix[R.Count];
        for (int i = 0; i < R.Count; i++)
        {
            ref readonly RagdollSolver.Body b = ref _solver.Bodies[i];
            Quaternion turn = Quaternion.Slerp(b.LastTurn, b.Turn, t);
            Vector3 at = Vector3.Lerp(b.LastAt, b.At, t);
            BoneMatrix m = BoneMatrix.FromTRS(Vector3.Zero, turn, Vector3.One);
            if (i > 0)
            {
                // Joints that the solver left open by a hair would show as stretched skin.
                ref readonly RagdollSolver.Joint j = ref _solver.Joints[i - 1];
                at = bodies[j.Parent].Transform(j.ParentAnchor) - m.Rotate(j.ChildAnchor);
            }
            bodies[i] = new BoneMatrix(m.Fwd, m.Left, m.Up, at);
        }
        foreach (ref BoneMatrix m in bodies)
            m = BoneMatrix.Concat(view, new BoneMatrix(m.Fwd, m.Left, m.Up, m.Origin - eye));

        float slack = _limp ? 1f : Math.Clamp((Age - 0.05f) / 0.7f, 0f, 1f);
        slack = 0.6f * slack * slack * (3f - 2f * slack);
        for (int i = 0; i < pose.Length; i++)
        {
            if (!_rig.Finger[i] || slack == 0f)
            {
                pose[i] = BoneMatrix.Concat(bodies[_rig.BodyOf[i]], _follow[i]);
                continue;
            }
            BoneMatrix grip = _local[i], open = _rig.BindLocal[i];
            Quaternion q = Quaternion.Slerp(Turn(grip.ToRigid()), Turn(open.ToRigid()), slack);
            pose[i] = BoneMatrix.Concat(pose[_rig.ParentOf[i]], BoneMatrix.FromTRS(grip.Origin, q,
                new Vector3(grip.Fwd.Length(), grip.Left.Length(), grip.Up.Length())));
        }
    }
}
