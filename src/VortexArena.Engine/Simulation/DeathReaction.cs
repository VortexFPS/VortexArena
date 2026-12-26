using System.Numerics;
using R = VortexArena.Engine.Simulation.RagdollRig;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// What a body does in the second after it is killed. A corpse that is limp from the first frame looks like a dropped
/// puppet, so the muscles go on for a moment: the legs hold and then give way one after the other, a hand goes to
/// the wound, arms fly out when the player is blown off their feet and reach for the ground in a fall. All of it is
/// torque on the joints of the <see cref="RagdollSolver"/>, never a pose that is played, so what a body hits always wins.
/// </summary>
internal sealed class DeathReaction
{
    private const float Deg = MathF.PI / 180f;

    private readonly RagdollSolver _solver;
    private readonly RagdollRig _rig;
    private readonly float _strength;             // the torque that carries the whole body on one thigh
    private readonly float _lean, _turn, _windmill;
    private readonly float _holdLeft, _holdRight, _legFade, _trunkHold, _armHold;
    private readonly bool _blown, _flying, _running, _limp;
    private readonly int _clutch;                 // 0 none, 1 left hand, 2 right hand
    private readonly Vector3 _wound;              // against the chest or the belly
    private readonly int _woundBody;
    private float _age, _landed = -1f;

    public DeathReaction(RagdollSolver solver, RagdollRig rig, float scale, in Ragdoll.Death death, Vector3 zero)
    {
        (_solver, _rig, _limp) = (solver, rig, death.Limp);
        _strength = rig.Mass * 800f * rig.ThighLength * scale;
        uint dice = unchecked((uint)death.Seed * 2654435761u) | 1u;
        float Any(float from, float to)
        {
            dice ^= dice << 13;
            dice ^= dice >> 17;
            dice ^= dice << 5;
            return from + (to - from) * (dice >> 8) / (1 << 24);
        }

        for (int i = 0; i < solver.Joints.Length; i++) solver.Joints[i].Friction = Drag(i + 1) * _strength;

        Vector3 hit = (death.Hit ?? death.Origin + new Vector3(0, 0, Any(4f, 16f))) - zero;
        Vector3 kick = death.Kick;
        float force = kick.Length();
        bool head = death.Hit is not null && Vector3.Distance(hit, solver.Bodies[R.Head].At) < 9f * scale;
        _flying = !death.OnGround;
        _running = death.OnGround && new Vector2(death.Velocity.X, death.Velocity.Y).Length() > 150f;
        _blown = force > 260f || _flying;

        // Legs rarely give way together, which is what turns a fall to one side.
        float nerve = head ? 0.25f : 1f;
        _holdLeft = nerve * Any(0.02f, 0.16f);
        _holdRight = nerve * Any(0.02f, 0.16f);
        _legFade = head ? 0.16f : Any(0.28f, 0.42f);
        _trunkHold = head ? 0.05f : Any(0.18f, 0.34f);
        _armHold = head ? 0.04f : Any(0.45f, 0.75f);
        _lean = Any(-14f, 14f) * Deg;
        _turn = Any(-12f, 12f) * Deg;
        _windmill = Any(0f, MathF.Tau);
        if (_limp) return;

        // A hand goes to the wound, if somebody has the time.
        _woundBody = hit.Z > solver.Bodies[R.Chest].At.Z - 5f * scale ? R.Chest : R.Abdomen;
        if (!head && !_blown && !_running && Any(0f, 1f) < 0.7f)
        {
            ref readonly RagdollSolver.Body b = ref solver.Bodies[_woundBody];
            _wound = Vector3.Transform(hit - b.At, Quaternion.Conjugate(b.Turn));
            _wound = new Vector3(MathF.Max(4f, _wound.X), Math.Clamp(_wound.Y, -6f, 6f), Math.Clamp(_wound.Z, -5f, 5f)) * scale;
            _clutch = _wound.Y > Any(-3f, 3f) ? 2 : 1; // the hand from the other side has the shorter way
        }

        if (force > 1f) Push(hit, kick);
        if (force < 120f && death.OnGround)
        {
            // Nobody drops straight down. A light hit still decides which way.
            var flat = new Vector3(kick.X, kick.Y, 0f);
            float any = Any(0f, MathF.Tau);
            flat = flat.Length() > 5f ? Vector3.Normalize(flat) : new Vector3(MathF.Cos(any), MathF.Sin(any), 0f);
            float push = Any(35f, 60f);
            float low = solver.Bodies[R.Foot].At.Z, high = MathF.Max(1f, solver.Bodies[R.Head].At.Z - low);
            foreach (ref RagdollSolver.Body b in solver.Bodies.AsSpan())
                b.Velocity += flat * (push * Math.Clamp((b.At.Z - low) / high, 0f, 1f));
        }
    }

    // What it costs to turn a dead joint, against the strength of a leg. Heavy limbs have stiff joints.
    private static float Drag(int part) => part switch
    {
        R.Abdomen => 0.020f, R.Chest => 0.018f, R.Head => 0.0045f,
        R.UpperArm or R.UpperArm + R.RightArm => 0.0036f, R.Forearm or R.Forearm + R.RightArm => 0.0015f,
        R.Hand or R.Hand + R.RightArm => 0.0005f, R.Thigh or R.Thigh + R.RightLeg => 0.010f,
        R.Shin or R.Shin + R.RightLeg => 0.0055f, _ => 0.0024f,
    };

    // What a living muscle there can do, against the same.
    private static float Muscle(int part) => part switch
    {
        R.Abdomen => 0.20f, R.Chest => 0.16f, R.Head => 0.035f,
        R.UpperArm or R.UpperArm + R.RightArm => 0.060f, R.Forearm or R.Forearm + R.RightArm => 0.030f,
        R.Hand or R.Hand + R.RightArm => 0.006f, R.Thigh or R.Thigh + R.RightLeg => 0.26f,
        R.Shin or R.Shin + R.RightLeg => 0.24f, _ => 0.07f,
    };

    /// <summary>
    /// Give the whole body the speed <paramref name="kick"/>, most of it where it was hit. The push goes in at that spot,
    /// so a hit off the middle also spins the body.
    /// </summary>
    public void Push(Vector3 at, Vector3 kick)
    {
        Span<float> share = stackalloc float[R.Count];
        float total = 0f, mass = 0f;
        int nearest = 0;
        for (int i = 0; i < R.Count; i++)
        {
            ref readonly RagdollSolver.Body b = ref _solver.Bodies[i];
            float d = Vector3.DistanceSquared(b.At, at), m = 1f / b.InvMass;
            share[i] = MathF.Exp(-d / (2f * 13f * 13f));
            total += share[i] * m;
            mass += m;
            if (d < Vector3.DistanceSquared(_solver.Bodies[nearest].At, at)) nearest = i;
        }
        const float local = 0.42f;
        float lost = 0f;
        for (int i = 0; i < R.Count; i++)
        {
            float gain = total > 0.5f ? local * share[i] * mass / total : local;
            float most = MathF.Min(gain, 1.6f);
            lost += (gain - most) / _solver.Bodies[i].InvMass;
            _solver.Bodies[i].Velocity += kick * (1f - local + most);
        }
        foreach (ref RagdollSolver.Body b in _solver.Bodies.AsSpan()) b.Velocity += kick * (lost / mass);
        // The body that was struck turns away under it.
        ref RagdollSolver.Body struck = ref _solver.Bodies[nearest];
        Vector3 arm = at - struck.At;
        struck.Spin += Vector3.Cross(arm, kick) * (0.35f / MathF.Max(36f, arm.LengthSquared() + 36f));
    }

    private static float Fade(float age, float hold, float over)
    {
        float t = Math.Clamp((age - hold) / over, 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    private void Aim(int part, Quaternion target, float tone, float rate)
    {
        ref RagdollSolver.Joint j = ref _solver.Joints[part - 1];
        j.Target = target;
        j.Torque = tone > 0.01f ? tone * Muscle(part) * _strength : 0f;
        j.Rate = rate;
    }

    // How far a joint is bent forward now, in degrees.
    private float Bent(int part)
    {
        ref readonly RagdollSolver.Joint j = ref _solver.Joints[part - 1];
        Quaternion q = Quaternion.Conjugate(_solver.Bodies[j.Parent].Turn) * _solver.Bodies[j.Child].Turn;
        if (q.W < 0f) q = -q;
        return 2f * MathF.Atan2(q.Y, q.W) / Deg;
    }

    // Dying muscles slow a fold down, they never undo one: a target the joint is already past moves along with it.
    private float Yield(int part, float target, bool forward) =>
        forward ? MathF.Max(target, Bent(part)) : MathF.Min(target, Bent(part));

    private static Quaternion Bend(float side, float forward, float twist = 0f)
    {
        var v = new Vector3(side, forward, 0f);
        float a = v.Length();
        Quaternion q = a > 1e-5f ? Quaternion.CreateFromAxisAngle(v / a, a) : Quaternion.Identity;
        return q * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, twist);
    }

    /// <summary>Set the muscles for the next step. <paramref name="touched"/> is for how many steps now the body has touched something.</summary>
    public void Drive(int touched)
    {
        _age += RagdollSolver.Step;
        if (_limp) return;
        // On stairs or a slope it may come to kneel with the trunk well above the feet; that is down as well.
        if (touched > 0 && _landed < 0f && _age > 0.08f && (Trunk() || _age > 0.9f && Slow())) _landed = _age;
        // In the air the body stays tense for as long as the flight takes; hitting the ground knocks it out.
        float since = _flying || _blown ? (_landed < 0f ? 0f : _age - _landed + 0.1f) : _age;
        float knocked = _landed < 0f ? 1f : Fade(_age - _landed, 0.02f, 0.3f);
        float tired = Fade(_age, 1.6f, 1.2f);

        ref readonly RagdollSolver.Body chest = ref _solver.Bodies[R.Chest];
        ref readonly RagdollSolver.Body pelvis = ref _solver.Bodies[R.Pelvis];
        Vector3 up = Vector3.Transform(Vector3.UnitZ, chest.Turn), ahead = Vector3.Transform(Vector3.UnitX, chest.Turn);
        var tilt = new Vector3(up.X, up.Y, 0f);
        float fallen = tilt.Length();
        // Positive when toppling onto the face.
        float forward = Vector3.Dot(tilt, ahead with { Z = 0 }) + 0.004f * Vector3.Dot(chest.Velocity - pelvis.Velocity, ahead with { Z = 0 });

        Legs(since, tired, forward, knocked);

        float trunk = Fade(since, _trunkHold, 0.45f) * tired;
        float bow = _blown ? (forward < 0f ? 16f : -6f) : _running ? 14f : 20f;
        bool folds = !_blown;
        Aim(R.Abdomen, Bend(_lean, (folds ? Yield(R.Abdomen, bow, true) : bow) * Deg, 0.5f * _turn), 0.55f * trunk, 5f);
        Aim(R.Chest, Bend(0.6f * _lean, (folds ? Yield(R.Chest, bow, true) : bow) * Deg, _turn), 0.55f * trunk, 5f);
        // The head is held up against the fall, chin in when going over backward.
        float chin = Math.Clamp(-1.1f * forward, -0.6f, 0.7f);
        Aim(R.Head, Bend(0f, chin), 0.8f * Fade(since, _trunkHold + 0.1f, 0.4f) * knocked * tired, 8f);

        Arms(chest, up, tilt, fallen, knocked * tired);
        if (_landed >= 0f) Slump(_age - _landed);
    }

    // A body does not stay balanced in a heap. Sinews pull a fold open again, far too weakly to lift anything, but enough
    // to tip it over.
    private void Slump(float since)
    {
        // Balanced on its knees with the hips up, it goes on for longer and tips over the way it leans.
        float perched = Perched(out Vector3 leans) * (1f - Fade(since, 0.1f, 0.3f)) * Fade(since, 2.4f, 0.8f);
        if (perched > 0f)
        {
            float side = TipOver * perched * RagdollSolver.Step;
            _solver.Bodies[R.Pelvis].Velocity += leans * side;
            _solver.Bodies[R.Abdomen].Velocity += leans * side;
            _solver.Bodies[R.Chest].Velocity += leans * (0.6f * side);
        }
        float tone = 0.16f * MathF.Max((1f - Fade(since, 0.05f, 0.4f)) * Fade(since, 0.8f, 0.6f), perched);
        Ease(R.Abdomen, 0f, 4f, tone);
        Ease(R.Chest, 0f, 4f, tone);
        foreach (int side in new[] { 0, R.RightLeg })
        {
            Ease(R.Thigh + side, side == 0 ? 14f : -14f, -16f, tone);
            Ease(R.Shin + side, 0f, 24f, tone);
        }
    }

    private const float TipOver = 600f; // units per second, each second

    // How far the hips are held up by the legs under them (0 to 1), and to which side they would fall.
    private float Perched(out Vector3 leans)
    {
        ref readonly RagdollSolver.Body pelvis = ref _solver.Bodies[R.Pelvis];
        Vector3 left = _solver.Bodies[R.Shin].At, right = _solver.Bodies[R.Shin + R.RightLeg].At;
        Vector3 across = Vector3.Transform(Vector3.UnitY, pelvis.Turn) with { Z = 0f };
        across = across.LengthSquared() > 0.01f ? Vector3.Normalize(across) : Vector3.UnitY;
        float off = Vector3.Dot(pelvis.At - 0.5f * (left + right), across);
        leans = across * (MathF.Abs(off) > 0.5f ? MathF.Sign(off) : _turn < 0f ? -1f : 1f);
        return Math.Clamp((pelvis.At.Z - MathF.Max(left.Z, right.Z) - 0.35f * _rig.ThighLength) / (0.35f * _rig.ThighLength), 0f, 1f);
    }

    private void Ease(int part, float sideways, float forward, float tone)
    {
        if (_solver.Joints[part - 1].Torque < tone * Muscle(part) * _strength)
            Aim(part, Bend(sideways * Deg, forward * Deg), tone, 1.6f);
    }

    private bool Slow() => _solver.Bodies[R.Pelvis].Velocity.LengthSquared() < 60f * 60f;

    private bool Trunk()
    {
        // Feet are on the ground from the start; only the rest of the body can land.
        float floor = MathF.Min(_solver.Bodies[R.Foot].At.Z, _solver.Bodies[R.Foot + R.RightLeg].At.Z);
        return _solver.Bodies[R.Pelvis].At.Z - floor < 0.45f * _rig.ThighLength || _solver.Bodies[R.Chest].At.Z - floor < 0.6f * _rig.ThighLength;
    }

    private void Legs(float since, float tired, float forward, float knocked)
    {
        // Going over forward the knees drop to the ground, going over backward the body sits down.
        float sit = float.Lerp(58f, 6f, Math.Clamp(0.5f + 2.2f * forward, 0f, 1f));
        foreach (int side in new[] { 0, R.RightLeg })
        {
            float hold = side == 0 ? _holdLeft : _holdRight, out_ = side == 0 ? 1f : -1f;
            if (_landed < 0f && (_flying || _blown))
            {
                // Off the ground the legs trail and pedal a little.
                float swing = MathF.Sin(5.5f * _age + _windmill + (side == 0 ? 0f : MathF.PI));
                Aim(R.Thigh + side, Bend(out_ * 12f * Deg, (-22f - 20f * swing) * Deg), 0.16f * tired, 4f);
                Aim(R.Shin + side, Bend(0f, (42f + 20f * swing) * Deg), 0.12f * tired, 4f);
                Aim(R.Foot + side, Bend(0f, 18f * Deg), 0.3f * tired, 4f);
                continue;
            }
            float tone = Fade(since, hold, _legFade) * tired;
            // At first they still stand, then they fold.
            float fold = 1f - Fade(since, 0.4f * hold, _legFade);
            // A straight leg under a falling body would lock and carry it over like a pole, so the knees go on folding
            // until it is down.
            float buckle = MathF.Max(0.62f * tone, 0.20f * fold * knocked * tired);
            Aim(R.Thigh + side, Bend(out_ * 9f * Deg, Yield(R.Thigh + side, -float.Lerp(12f, sit, fold), false) * Deg), buckle, 6f);
            Aim(R.Shin + side, Bend(0f, Yield(R.Shin + side, float.Lerp(18f, 100f, fold), true) * Deg), buckle, 7f);
            Aim(R.Foot + side, Bend(0f, -float.Lerp(3f, 14f, fold) * Deg), 0.6f * tone, 6f);
        }
    }

    private void Arms(in RagdollSolver.Body chest, Vector3 up, Vector3 tilt, float fallen, float awake)
    {
        Quaternion toChest = Quaternion.Conjugate(chest.Turn);
        float dropping = Math.Clamp((-chest.Velocity.Z - 50f) / 120f, 0f, 1f);
        float reach = Math.Clamp((fallen - 0.25f) / 0.35f, 0f, 1f) * dropping;
        // Where the ground will be: the way the body tips, and down.
        Vector3 ground = tilt.Length() > 0.05f ? Vector3.Normalize(Vector3.Normalize(tilt) * 0.75f - Vector3.UnitZ) : -Vector3.UnitZ;
        ground = Vector3.Transform(ground, toChest);

        foreach (int side in new[] { 0, R.RightArm })
        {
            float outward = side == 0 ? 1f : -1f, tone, elbow, rate = 7f;
            Vector3 to;
            if (_landed < 0f && _blown)
            {
                // Thrown: both arms fly out and grab at nothing.
                float swing = MathF.Sin(7f * _age + _windmill + (side == 0 ? 0f : 2.2f));
                to = new Vector3(0.55f + 0.30f * swing, outward * 0.85f, 0.15f + 0.45f * MathF.Cos(7f * _age + _windmill + (side == 0 ? 0f : 2.2f)));
                elbow = 38f + 18f * swing;
                tone = 0.55f;
                rate = 5f;
            }
            else if (_clutch == (side == 0 ? 1 : 2) && _age < _armHold + 0.5f)
            {
                (to, elbow) = Toward(side);
                tone = 0.75f * Fade(_age, _armHold, 0.4f);
            }
            else
            {
                to = _running ? new Vector3(0.75f, outward * 0.40f, -0.35f) : new Vector3(0.45f, outward * 0.42f, -0.80f);
                elbow = _running ? 40f : 52f;
                tone = 0.45f * Fade(_age, _armHold, 0.4f);
            }
            if (reach > 0f && _armHold > 0.1f)
            {
                Vector3 brace = ground + new Vector3(0f, outward * 0.45f, 0f);
                to = Vector3.Lerp(Vector3.Normalize(to), Vector3.Normalize(brace), reach);
                elbow = float.Lerp(elbow, 28f, reach);
                tone = MathF.Max(tone, 0.7f * reach * Fade(_age, 0.95f, 0.4f));
                rate = float.Lerp(rate, 10f, reach);
            }
            tone *= awake;
            Aim(R.UpperArm + side, R.ArmToward(to.LengthSquared() > 1e-3f ? to : -Vector3.UnitZ), tone, rate);
            Aim(R.Forearm + side, Bend(0f, elbow * Deg), tone, rate);
            Aim(R.Hand + side, Bend(0f, -12f * Deg), 0.5f * tone, rate);
        }
    }

    // The upper arm and elbow that put a hand on the wound.
    private (Vector3 To, float Elbow) Toward(int side)
    {
        ref readonly RagdollSolver.Body chest = ref _solver.Bodies[R.Chest];
        ref readonly RagdollSolver.Joint shoulder = ref _solver.Joints[R.UpperArm + side - 1];
        ref readonly RagdollSolver.Joint elbow = ref _solver.Joints[R.Forearm + side - 1];
        ref readonly RagdollSolver.Joint wrist = ref _solver.Joints[R.Hand + side - 1];
        Vector3 wound = _solver.Bodies[_woundBody].Point(_wound);
        Vector3 to = Vector3.Transform(wound - chest.At, Quaternion.Conjugate(chest.Turn)) - shoulder.ParentAnchor;
        float a = (elbow.ParentAnchor - shoulder.ChildAnchor).Length(), b = (wrist.ParentAnchor - elbow.ChildAnchor).Length();
        float d = Math.Clamp(to.Length(), MathF.Abs(a - b) + 1f, a + b - 0.5f);
        float flex = MathF.PI - MathF.Acos(Math.Clamp((a * a + b * b - d * d) / (2f * a * b), -1f, 1f));
        float lift = MathF.Acos(Math.Clamp((a * a + d * d - b * b) / (2f * a * d), -1f, 1f));
        // The elbow hangs below and outside the line from the shoulder to the wound.
        Vector3 line = Vector3.Normalize(to), hang = new Vector3(-0.3f, side == 0 ? 0.7f : -0.7f, -0.7f);
        hang = Vector3.Normalize(hang - line * Vector3.Dot(hang, line));
        return (line * MathF.Cos(lift) + hang * MathF.Sin(lift), flex / Deg);
    }
}
