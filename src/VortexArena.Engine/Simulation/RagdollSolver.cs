using System.Numerics;
using System.Runtime.CompilerServices;

namespace VortexArena.Engine.Simulation;

/// <summary>What a <see cref="RagdollTrace"/> found.</summary>
public enum RagdollHit { Clear, Surface, Inside }

/// <summary>
/// Looks for world geometry on the line between two points. <see cref="RagdollHit.Inside"/> means that the line
/// starts in something solid, and then neither the point nor the normal says anything.
/// </summary>
public delegate RagdollHit RagdollTrace(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal);

/// <summary>The level top of a lift, a train or a closed door, which moves and so is not part of the traced world.</summary>
public readonly record struct RagdollPlatform(float Top, Vector2 Min, Vector2 Max);

/// <summary>
/// Rigid bodies held together by limited joints, for <see cref="Ragdoll"/>. It follows "Detailed Rigid Body
/// Simulation with Extended Position Based Dynamics" (Müller et al., 2020): many short substeps, each correcting
/// positions and rotations directly and reading the velocities off the result. That never blows up, however
/// badly a body starts out, which matters more here than accuracy.
/// <para>Units are Quake units, seconds and kilograms. A body's own axes are its principal axes, with Z along a
/// limb.</para>
/// <para>The big methods ask for full optimization at once: compiled in tiers, the first bodies of a match cost two to three times as much.</para>
/// </summary>
internal sealed class RagdollSolver
{
    public const float Step = 1f / 60f;
    private const int Substeps = 12;
    private const int Rounds = 2;                 // a light foot between the floor and a heavy leg does not settle in one
    private const float H = Step / Substeps;
    private const float MaxSpeed = 2400f, MaxSpin = 30f;
    private const float Skin = 0.6f;              // looks this much further than a ball reaches for something to touch
    private const int PlanesPerBall = 3;

    public struct Body
    {
        public Vector3 At, Velocity, Spin;
        public Quaternion Turn;
        public Vector3 LastAt;                    // where the last step began, for drawing in between
        public Quaternion LastTurn;
        public float InvMass;
        public Vector3 InvInertia;                // about the body's own axes
        internal Vector3 From, Before, BeforeSpin; // position, velocity and spin at the start of the substep
        internal Quaternion FromTurn;
        internal Sym World;                       // inverse inertia about the world's axes

        public readonly Vector3 Point(Vector3 local) => At + Vector3.Transform(local, Turn);
        public readonly Vector3 VelocityAt(Vector3 arm) => Velocity + Vector3.Cross(Spin, arm);
    }

    /// <summary>
    /// A joint between two bodies. Angles are of the child against the parent, away from <see cref="Neutral"/>:
    /// bending about the X and Y axes and twist about the limb. A hinge only bends about Y.
    /// </summary>
    public struct Joint
    {
        public int Parent, Child;
        public Vector3 ParentAnchor, ChildAnchor;
        public Quaternion Neutral;
        public bool Hinge;
        public float MinX, MaxX, MinY, MaxY, Twist;
        /// <summary>Torque that turning the joint costs, whatever the direction.</summary>
        public float Friction;
        /// <summary>The pose the muscles pull toward (child against parent), how hard and how fast.</summary>
        public Quaternion Target;
        public float Torque, Rate;
        // How far outside its limits the joint was found. It is walked back in, not snapped.
        internal float SwingSlack, TwistSlack, AxisSlack;
        internal float SwingPast, TwistPast, AxisPast;
        // World axes along which Bend pushed back this substep (pointing into the violation), so SettleJoint
        // can remove the rebound spin that position correction invented.
        internal Vector3 LimitAxis1, LimitAxis2;
    }

    /// <summary>A ball on a body that touches the world.</summary>
    public struct Ball
    {
        public int Body;
        public Vector3 Offset;
        public float Radius, Friction;
        internal int Planes;
    }

    private struct Plane
    {
        public Vector3 Normal;
        public float Distance;
        public float Push, Approach;              // this substep's correction, and the speed it came in with
        public Vector3 Arm;
    }

    /// <summary>Two limbs that may not pass through each other, each a line with a thickness.</summary>
    public struct Pair
    {
        public int A, B;
        public Vector3 A0, A1, B0, B1;
        public float Distance;
        internal float Allowed;                   // eases up to Distance when they start out closer
        internal bool Near;
    }

    internal readonly struct Sym
    {
        private readonly float _xx, _yy, _zz, _xy, _xz, _yz;

        public Sym(Quaternion turn, Vector3 inverse)
        {
            Vector3 x = Vector3.Transform(Vector3.UnitX, turn), y = Vector3.Transform(Vector3.UnitY, turn);
            Vector3 z = Vector3.Cross(x, y);
            Vector3 a = x * inverse.X, b = y * inverse.Y, c = z * inverse.Z;
            _xx = a.X * x.X + b.X * y.X + c.X * z.X;
            _yy = a.Y * x.Y + b.Y * y.Y + c.Y * z.Y;
            _zz = a.Z * x.Z + b.Z * y.Z + c.Z * z.Z;
            _xy = a.X * x.Y + b.X * y.Y + c.X * z.Y;
            _xz = a.X * x.Z + b.X * y.Z + c.X * z.Z;
            _yz = a.Y * x.Z + b.Y * y.Z + c.Y * z.Z;
        }

        public Vector3 Times(Vector3 v) => new(_xx * v.X + _xy * v.Y + _xz * v.Z,
            _xy * v.X + _yy * v.Y + _yz * v.Z, _xz * v.X + _yz * v.Y + _zz * v.Z);
    }

    public readonly Body[] Bodies;
    public readonly Joint[] Joints;
    public readonly Ball[] Balls;
    public readonly Pair[] Pairs;
    private readonly Plane[] _planes;

    public Vector3 Gravity = new(0, 0, -800f);
    /// <summary>Share of its speed a body loses per second, to the air or to water.</summary>
    public float Drag = 0.12f, SpinDrag = 0.8f;
    /// <summary>A push on every body alike, in units per second squared.</summary>
    public Vector3 Pull;
    /// <summary>Speed along this is lost, a share of its length per second. Speed the other way is left alone.</summary>
    public Vector3 Brake;
    /// <summary>Traces see the world, bodies are kept near zero for precision.</summary>
    public Vector3 Offset;
    /// <summary>A level floor the traces do not know about, such as a lift.</summary>
    public RagdollPlatform? Platform;
    /// <summary>How many balls touched something in the last step.</summary>
    public int Touching { get; private set; }

    public RagdollSolver(Body[] bodies, Joint[] joints, Ball[] balls, Pair[] pairs)
    {
        (Bodies, Joints, Balls, Pairs) = (bodies, joints, balls, pairs);
        _planes = new Plane[balls.Length * PlanesPerBall];
        for (int i = 0; i < bodies.Length; i++)
        {
            ref Body b = ref bodies[i];
            b.Turn = Quaternion.Normalize(b.Turn);
            (b.LastAt, b.LastTurn) = (b.At, b.Turn);
        }
        foreach (ref Joint j in joints.AsSpan()) Loosen(ref j, true);
        foreach (ref Pair p in pairs.AsSpan())
        {
            Closest(p, out Vector3 a, out Vector3 b);
            p.Allowed = MathF.Min(p.Distance, Vector3.Distance(a, b));
        }
    }

    /// <summary>Move everything by <paramref name="by"/> without it counting as motion.</summary>
    public void Shift(Vector3 by)
    {
        foreach (ref Body b in Bodies.AsSpan())
        {
            b.At += by;
            b.LastAt += by;
        }
        foreach (ref Ball b in Balls.AsSpan()) b.Planes = 0;
    }

    /// <summary>Hit a body at a point with <paramref name="impulse"/> (mass times velocity).</summary>
    public void Strike(int body, Vector3 at, Vector3 impulse)
    {
        ref Body b = ref Bodies[body];
        b.Velocity += impulse * b.InvMass;
        b.Spin += new Sym(b.Turn, b.InvInertia).Times(Vector3.Cross(at - b.At, impulse));
    }

    /// <summary>Advance by <see cref="Step"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Advance(RagdollTrace? trace)
    {
        foreach (ref Body b in Bodies.AsSpan())
        {
            b.Velocity = Limit(b.Velocity, MaxSpeed);
            b.Spin = Limit(b.Spin, MaxSpin);
            (b.LastAt, b.LastTurn) = (b.At, b.Turn);
        }
        FindPlanes(trace);
        foreach (ref Pair p in Pairs.AsSpan())
        {
            Closest(p, out Vector3 a, out Vector3 b);
            float gap = Vector3.Distance(a, b);
            float closing = (Bodies[p.A].Velocity - Bodies[p.B].Velocity).Length() + 12f * (Bodies[p.A].Spin.Length() + Bodies[p.B].Spin.Length());
            p.Near = gap < p.Distance + 1f + closing * Step;
            p.Allowed = MathF.Min(p.Distance, MathF.Max(p.Allowed, MathF.Min(gap, p.Allowed + 30f * Step)));
        }
        for (int i = 0; i < Substeps; i++) Substep();
        Touching = 0;
        for (int i = 0; i < Balls.Length; i++)
            for (int k = 0; k < Balls[i].Planes; k++)
                if (_planes[i * PlanesPerBall + k].Push > 0f) { Touching++; break; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Limit(Vector3 v, float most)
    {
        float l = v.LengthSquared();
        return l > most * most ? v * (most / MathF.Sqrt(l)) : v;
    }

    // ------------------------------------------------------------------------------------------------
    //  Touching the world
    // ------------------------------------------------------------------------------------------------

    // Traces are the expensive part, so they are made once per step: along the way each ball is going, straight
    // down, and back toward every surface it already leans on. The substeps then work with the planes found.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void FindPlanes(RagdollTrace? trace)
    {
        Span<Vector3> held = stackalloc Vector3[PlanesPerBall];
        for (int i = 0; i < Balls.Length; i++)
        {
            ref Ball ball = ref Balls[i];
            ref readonly Body body = ref Bodies[ball.Body];
            Vector3 arm = Vector3.Transform(ball.Offset, body.Turn), at = body.At + arm;
            var planes = _planes.AsSpan(i * PlanesPerBall, PlanesPerBall);
            int had = ball.Planes, count = 0;
            for (int k = 0; k < had; k++) held[k] = planes[k].Normal;
            if (trace != null)
            {
                Vector3 going = body.VelocityAt(arm) * Step;
                float reach = ball.Radius + Skin, far = going.Length();
                bool inside = false;
                if (far > 0.25f)
                    inside = Probe(trace, at, at + going * ((far + reach) / far), planes, ref count, reach);
                if (!inside)
                    inside = Probe(trace, at, at - new Vector3(0, 0, reach + MathF.Max(0f, -going.Z)), planes, ref count, reach);
                for (int k = 0; k < had && !inside && count < PlanesPerBall; k++)
                    if (held[k].Z < 0.99f)
                        Probe(trace, at, at - held[k] * (reach + 1f), planes, ref count, reach);
                if (inside)
                {
                    // Pushed into something. Whatever stands between it and the middle of its body is what it went through.
                    count = 0;
                    Vector3 middle = ball.Body == 0 ? body.At + new Vector3(0, 0, 8f) : Bodies[0].At;
                    if (!Probe(trace, middle, at, planes, ref count) && count == 0 && ball.Body != 0)
                        Probe(trace, body.At, at, planes, ref count);
                }
            }
            if (count < PlanesPerBall && Platform is { } lift && at.Z - ball.Radius < lift.Top + 8f && at.Z > lift.Top - 8f
                && at.X > lift.Min.X && at.Y > lift.Min.Y && at.X < lift.Max.X && at.Y < lift.Max.Y)
                planes[count++] = new Plane { Normal = Vector3.UnitZ, Distance = lift.Top };
            ball.Planes = count;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Probe(RagdollTrace trace, Vector3 from, Vector3 to, Span<Plane> planes, ref int count, float obliqueReach = 0f)
    {
        RagdollHit hit = trace(from + Offset, to + Offset, out Vector3 point, out Vector3 normal);
        if (hit == RagdollHit.Inside) return true;
        if (hit == RagdollHit.Clear || count >= PlanesPerBall || normal.LengthSquared() < 0.5f) return false;
        Vector3 hitLocal = point - Offset;
        if (obliqueReach > 0f)
        {
            // An oblique ray can clip past a convex edge (such as a stair riser or ledge) and hit a face that does
            // not extend directly behind the ball. Keeping that face's infinite plane invents phantom depth in open
            // air and launches the body; verify straight along -normal and fall back to the radial contact normal
            // through the hit point when no matching face sits behind the ball.
            Vector3 rel = from - hitLocal;
            float perp = Vector3.Dot(rel, normal);
            float bound = MathF.Max(0f, perp) + 0.05f;
            if (perp < obliqueReach && rel.LengthSquared() > bound * bound)
            {
                Vector3 worldFrom = from + Offset;
                RagdollHit behind = trace(worldFrom, worldFrom - normal * (MathF.Max(0f, perp) + 0.25f), out Vector3 pPt, out Vector3 pNorm);
                if (behind == RagdollHit.Surface && Vector3.Dot(pNorm, normal) > 0.98f && MathF.Abs(Vector3.Dot(pPt - point, normal)) < 0.25f)
                {
                    hitLocal = pPt - Offset;
                    normal = pNorm;
                }
                else if (behind != RagdollHit.Inside)
                {
                    float dist = rel.Length();
                    if (dist > 1e-4f) normal = rel / dist;
                }
            }
        }
        var plane = new Plane { Normal = normal, Distance = Vector3.Dot(hitLocal, normal) };
        for (int k = 0; k < count; k++)
            if (Vector3.Dot(planes[k].Normal, normal) > 0.98f)
            {
                planes[k].Distance = MathF.Max(planes[k].Distance, plane.Distance);
                return false;
            }
        planes[count++] = plane;
        return false;
    }

    // ------------------------------------------------------------------------------------------------
    //  One substep
    // ------------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Substep()
    {
        Vector3 field = Gravity + Pull;
        Vector3 fall = field * H;
        float brake = Brake.Length();
        Vector3 away = brake > 1e-3f ? Brake / brake : default;
        int nBodies = Bodies.Length;
        Span<float> energyBefore = nBodies <= 32 ? stackalloc float[nBodies] : new float[nBodies];
        float totalBefore = 0f;
        for (int i = 0; i < nBodies; i++)
        {
            ref Body b = ref Bodies[i];
            (b.From, b.FromTurn) = (b.At, b.Turn);
            b.Velocity += fall - away * (MathF.Max(0f, Vector3.Dot(b.Velocity, away)) * MathF.Min(1f, brake * H));
            (b.Before, b.BeforeSpin) = (b.Velocity, b.Spin);
            b.At += b.Velocity * H;
            b.Turn = Turned(b.Turn, b.Spin * H);
            b.World = new Sym(b.Turn, b.InvInertia);
            float e = BodyEnergy(in b, field);
            energyBefore[i] = e;
            totalBefore += e;
        }

        foreach (ref Plane p in _planes.AsSpan()) p.Push = 0f;
        foreach (ref Joint j in Joints.AsSpan()) j.LimitAxis1 = j.LimitAxis2 = default;
        for (int round = 0; round < Rounds; round++)
        {
            foreach (ref Joint j in Joints.AsSpan()) Bend(ref j);
            foreach (ref Joint j in Joints.AsSpan()) Attach(j);
            foreach (ref Pair p in Pairs.AsSpan())
                if (p.Near) Separate(p);
            for (int i = 0; i < Balls.Length; i++)
                for (int k = 0; k < Balls[i].Planes; k++)
                    Rest(Balls[i], ref _planes[i * PlanesPerBall + k]);
        }

        float keep = MathF.Max(0f, 1f - Drag * H), keepSpin = MathF.Max(0f, 1f - SpinDrag * H);
        foreach (ref Body b in Bodies.AsSpan())
        {
            b.Velocity = (b.At - b.From) * (keep / H);
            Quaternion d = b.Turn * Quaternion.Conjugate(b.FromTurn);
            b.Spin = Limit(new Vector3(d.X, d.Y, d.Z) * ((d.W < 0f ? -2f : 2f) * keepSpin / H), MaxSpin);
        }

        for (int i = 0; i < Balls.Length; i++)
            for (int k = 0; k < Balls[i].Planes; k++)
                Settle(Balls[i], _planes[i * PlanesPerBall + k]);
        foreach (ref Joint j in Joints.AsSpan()) SettleJoint(j);
        ConservePassiveEnergy(energyBefore, totalBefore, field);
        foreach (ref Joint j in Joints.AsSpan()) Flex(j);

        foreach (ref Joint j in Joints.AsSpan()) Loosen(ref j, false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float BodyKinetic(in Body b)
    {
        Vector3 spin = Vector3.Transform(b.Spin, Quaternion.Conjugate(b.Turn));
        return 0.5f * b.Velocity.LengthSquared() / b.InvMass
            + 0.5f * Vector3.Dot(spin * spin, Vector3.One / b.InvInertia);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float BodyEnergy(in Body b, Vector3 field) =>
        BodyKinetic(in b) - Vector3.Dot(field, b.At) / b.InvMass;

    // Passive constraints (joint limits, ball-and-socket attachments, limb separation, floor contacts) cannot create
    // mechanical energy in reality, but XPBD position projection (such as pulling a compressed knee back into its
    // stop on landing) converts position error into velocity through (At - From) / H. Trim any net energy gain back
    // out of the bodies whose energy rose, before muscles (Flex) run.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ConservePassiveEnergy(ReadOnlySpan<float> energyBefore, float totalBefore, Vector3 field)
    {
        int n = Bodies.Length;
        Span<float> kinetic = n <= 32 ? stackalloc float[n] : new float[n];
        Span<float> gain = n <= 32 ? stackalloc float[n] : new float[n];
        float totalAfter = 0f, totalKinetic = 0f, gainBudget = 0f;
        for (int i = 0; i < n; i++)
        {
            ref readonly Body b = ref Bodies[i];
            float t = BodyKinetic(in b);
            float e = t - Vector3.Dot(field, b.At) / b.InvMass;
            kinetic[i] = t;
            totalAfter += e;
            totalKinetic += t;
            float g = e - energyBefore[i];
            if (g > 0f && t > 1e-6f)
            {
                float cap = MathF.Min(t, g);
                gain[i] = cap;
                gainBudget += cap;
            }
        }
        float excess = totalAfter - totalBefore;
        if (excess <= 1e-3f || totalKinetic <= 1e-6f) return;

        if (gainBudget > 1e-6f)
        {
            float share = MathF.Min(1f, excess / gainBudget);
            for (int i = 0; i < n; i++)
            {
                if (gain[i] <= 0f) continue;
                float trim = gain[i] * share;
                float scale = MathF.Sqrt(MathF.Max(0f, (kinetic[i] - trim) / kinetic[i]));
                Bodies[i].Velocity *= scale;
                Bodies[i].Spin *= scale;
                kinetic[i] -= trim;
                totalKinetic -= trim;
                excess -= trim;
            }
        }
        if (excess > 1e-3f && totalKinetic > 1e-6f)
        {
            float scale = MathF.Sqrt(MathF.Max(0f, (totalKinetic - excess) / totalKinetic));
            for (int i = 0; i < n; i++)
            {
                Bodies[i].Velocity *= scale;
                Bodies[i].Spin *= scale;
            }
        }
    }

    /// <summary>What the muscles have done since the start, in the units of <see cref="Energy"/>.</summary>
    public double Work { get; private set; }

    /// <summary>The energy of all bodies, moving and fallen, in the solver's own units (mass times velocity squared).</summary>
    public float Energy()
    {
        float sum = 0f;
        foreach (ref readonly Body b in Bodies.AsSpan())
        {
            Vector3 spin = Vector3.Transform(b.Spin, Quaternion.Conjugate(b.Turn));
            sum += (0.5f * b.Velocity.LengthSquared() - Vector3.Dot(Gravity + Pull, b.At)) / b.InvMass
                + 0.5f * Vector3.Dot(spin * spin, Vector3.One / b.InvInertia);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Quaternion Turned(Quaternion q, Vector3 by)
    {
        var d = new Quaternion(by * 0.5f, 0f) * q;
        return Quaternion.Normalize(new Quaternion(q.X + d.X, q.Y + d.Y, q.Z + d.Z, q.W + d.W));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Give(in Body b, Vector3 arm, Vector3 n)
    {
        Vector3 c = Vector3.Cross(arm, n);
        return b.InvMass + Vector3.Dot(c, b.World.Times(c));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Move(ref Body b, Vector3 arm, Vector3 push)
    {
        b.At += push * b.InvMass;
        b.Turn = Turned(b.Turn, b.World.Times(Vector3.Cross(arm, push)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Kick(ref Body b, Vector3 arm, Vector3 push)
    {
        b.Velocity += push * b.InvMass;
        b.Spin += b.World.Times(Vector3.Cross(arm, push));
    }

    /// <summary>Turn the child back by <paramref name="angle"/> about <paramref name="axis"/>, and the parent the other way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TurnBack(ref Body parent, ref Body child, Vector3 axis, float angle)
    {
        angle = Math.Clamp(angle, -MaxSpin * H, MaxSpin * H);
        Vector3 p = parent.World.Times(axis), c = child.World.Times(axis);
        float push = angle / (Vector3.Dot(axis, p) + Vector3.Dot(axis, c));
        parent.Turn = Turned(parent.Turn, p * push);
        child.Turn = Turned(child.Turn, c * -push);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Attach(in Joint j)
    {
        ref Body p = ref Bodies[j.Parent];
        ref Body c = ref Bodies[j.Child];
        Vector3 pa = Vector3.Transform(j.ParentAnchor, p.Turn), ca = Vector3.Transform(j.ChildAnchor, c.Turn);
        Vector3 off = c.At + ca - p.At - pa;
        float gap = off.Length();
        if (gap < 1e-5f) return;
        Vector3 n = off / gap, push = n * (gap / (Give(p, pa, n) + Give(c, ca, n)));
        Move(ref p, pa, push);
        Move(ref c, ca, -push);
    }

    // ------------------------------------------------------------------------------------------------
    //  Joint limits
    // ------------------------------------------------------------------------------------------------

    /// <summary>The rotation of a joint away from its neutral pose, in the parent's axes turned to neutral.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Quaternion Bent(in Joint j, Quaternion parent, Quaternion child)
    {
        Quaternion q = Quaternion.Conjugate(j.Neutral) * (Quaternion.Conjugate(parent) * child);
        return q.W < 0f ? -q : q;
    }

    /// <summary>Split a rotation into a twist about Z and the bend that follows it, as a rotation vector in X and Y.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static (Vector2 Bend, float Twist) Split(Quaternion q)
    {
        float l = MathF.Sqrt(q.Z * q.Z + q.W * q.W);
        if (l < 1e-6f) return (new Vector2(q.X, q.Y) * MathF.PI, 0f);
        var twist = new Quaternion(0, 0, q.Z / l, q.W / l);
        Quaternion s = q * Quaternion.Conjugate(twist);
        float side = MathF.Sqrt(s.X * s.X + s.Y * s.Y);
        float angle = 2f * MathF.Atan2(side, s.W);
        return (side > 1e-6f ? new Vector2(s.X, s.Y) * (angle / side) : default, Wrap(2f * MathF.Atan2(twist.Z, twist.W)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Wrap(float a) => a > MathF.PI ? a - 2f * MathF.PI : a < -MathF.PI ? a + 2f * MathF.PI : a;

    /// <summary>How far a bend is out toward the limits: 1 is on them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Strain(in Joint j, Vector2 bend)
    {
        float x = bend.X / MathF.Max(0.01f, bend.X > 0 ? j.MaxX : -j.MinX);
        float y = bend.Y / MathF.Max(0.01f, bend.Y > 0 ? j.MaxY : -j.MinY);
        return MathF.Sqrt(x * x + y * y);
    }

    /// <summary>How far a hinge is bent. It is counted from the middle of what the hinge allows, so that one forced
    /// a little past straight behind does not suddenly read as bent the other way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HingeAngle(in Joint j, Quaternion q)
    {
        float middle = 0.5f * (j.MinY + j.MaxY);
        return middle + Wrap(Wrap(2f * MathF.Atan2(q.Y, q.W)) - middle);
    }

    private const float EaseOut = 60f; // units per second, each round
    private const float WalkBack = 2.5f, PullBack = 30f; // radians per second

    // How much a joint is let be beyond a limit in the next substep. One that starts out there (a living pose may) walks back in,
    // and from then on "past" only ever shrinks: a limit that gave way under a load would let the load bend the joint all
    // the way round. What a load did win in the last substep is pulled back fast, but not so fast that it throws the limb.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Slack(ref float past, float over, float scale, bool start)
    {
        past = MathF.Max(0f, start ? over : MathF.Min(past, over) - WalkBack * H * scale);
        return MathF.Max(past, over - (start ? 0f : PullBack * H * scale));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Loosen(ref Joint j, bool start)
    {
        Quaternion q = Bent(j, Bodies[j.Parent].Turn, Bodies[j.Child].Turn);
        if (j.Hinge)
        {
            float flex = HingeAngle(j, q);
            j.SwingSlack = Slack(ref j.SwingPast, MathF.Max(j.MinY - flex, flex - j.MaxY), 1f, start);
            Vector3 mine = Vector3.Transform(Vector3.UnitY, q);
            j.AxisSlack = MathF.Max(0.03f, Slack(ref j.AxisPast, MathF.Acos(Math.Clamp(mine.Y, -1f, 1f)), 1f, start));
            return;
        }
        var (bend, twist) = Split(q);
        float strain = Strain(j, bend); // counts in limits rather than in radians
        j.SwingSlack = Slack(ref j.SwingPast, strain - 1f, strain / MathF.Max(0.05f, bend.Length()), start);
        j.TwistSlack = Slack(ref j.TwistPast, MathF.Abs(twist) - j.Twist, 1f, start);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Bend(ref Joint j)
    {
        ref Body p = ref Bodies[j.Parent];
        ref Body c = ref Bodies[j.Child];
        if (j.Hinge)
        {
            Vector3 own = Vector3.Transform(Vector3.UnitY, p.Turn * j.Neutral), axis = Vector3.Transform(Vector3.UnitY, c.Turn);
            Vector3 off = Vector3.Cross(own, axis);
            float sin = off.Length();
            if (sin > 1e-5f)
            {
                float angle = MathF.Atan2(sin, Vector3.Dot(own, axis)) - j.AxisSlack;
                if (angle > 0f)
                {
                    Vector3 n = off / sin;
                    TurnBack(ref p, ref c, n, angle);
                    j.LimitAxis1 = n;
                }
            }
            float flex = HingeAngle(j, Bent(j, p.Turn, c.Turn));
            float over = flex > j.MaxY + j.SwingSlack ? flex - j.MaxY - j.SwingSlack
                : flex < j.MinY - j.SwingSlack ? flex - j.MinY + j.SwingSlack : 0f;
            if (over != 0f)
            {
                Vector3 n = Vector3.Normalize(own + axis);
                TurnBack(ref p, ref c, n, over);
                j.LimitAxis2 = over > 0f ? n : -n;
            }
            return;
        }

        Quaternion q = Bent(j, p.Turn, c.Turn);
        var (bend, twist) = Split(q);
        float strain = Strain(j, bend);
        if (strain > 1f + j.SwingSlack && Slope(j, q, strain, false) is { } swing)
        {
            Vector3 n = Vector3.Transform(swing.Axis, p.Turn * j.Neutral);
            TurnBack(ref p, ref c, n, (strain - 1f - j.SwingSlack) / swing.Steep);
            j.LimitAxis1 = n;
            twist = Split(q = Bent(j, p.Turn, c.Turn)).Twist;
        }
        float turned = MathF.Abs(twist);
        if (turned > j.Twist + j.TwistSlack && Slope(j, q, turned, true) is { } wrung)
        {
            Vector3 n = Vector3.Transform(wrung.Axis, p.Turn * j.Neutral);
            TurnBack(ref p, ref c, n, (turned - j.Twist - j.TwistSlack) / wrung.Steep);
            j.LimitAxis2 = n;
        }
    }

    // Take out the rebound spin that a joint-limit position correction invented (the angular twin of Settle).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void SettleJoint(in Joint j)
    {
        if (j.LimitAxis1 != default) SettleAxis(j.Parent, j.Child, j.LimitAxis1);
        if (j.LimitAxis2 != default) SettleAxis(j.Parent, j.Child, j.LimitAxis2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SettleAxis(int parent, int child, Vector3 n)
    {
        ref Body p = ref Bodies[parent];
        ref Body c = ref Bodies[child];
        float rel = Vector3.Dot(c.Spin - p.Spin, n);
        float wanted = MathF.Min(0f, Vector3.Dot(c.BeforeSpin - p.BeforeSpin, n));
        if (rel >= wanted) return;
        Vector3 pi = p.World.Times(n), ci = c.World.Times(n);
        float push = (wanted - rel) / (Vector3.Dot(n, pi) + Vector3.Dot(n, ci));
        p.Spin -= pi * push;
        c.Spin += ci * push;
    }

    // The axis to turn a child about that changes its strain (or twist) the most, and by how much per radian. A limit has to
    // push along this axis exactly: pushing along one that merely looks right does work on the joint, and the limb winds up.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (Vector3 Axis, float Steep)? Slope(in Joint j, Quaternion q, float now, bool twist)
    {
        const float By = 2e-3f;
        Vector3 slope = default;
        for (int i = 0; i < 3; i++)
        {
            Vector3 axis = i == 0 ? Vector3.UnitX : i == 1 ? Vector3.UnitY : Vector3.UnitZ;
            var (bend, wring) = Split(Turned(q, axis * By));
            slope += axis * (((twist ? MathF.Abs(wring) : Strain(j, bend)) - now) / By);
        }
        float steep = slope.Length();
        return steep is > 0.05f and < 200f ? (slope / steep, steep) : null;
    }

    // Muscles and the friction in a joint, as a torque that is never larger than either can give.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Flex(in Joint j)
    {
        ref Body p = ref Bodies[j.Parent];
        ref Body c = ref Bodies[j.Child];
        Vector3 want = default;
        if (j.Torque > 0f)
        {
            Quaternion off = p.Turn * j.Target * Quaternion.Conjugate(c.Turn);
            if (off.W < 0f) off = -off;
            var axis = new Vector3(off.X, off.Y, off.Z);
            float sin = axis.Length();
            if (sin > 1e-5f)
                want = axis * (MathF.Min(9f, 2f * MathF.Atan2(sin, off.W) * j.Rate) / sin);
        }
        Vector3 change = want - (c.Spin - p.Spin);
        float speed = change.Length();
        if (speed < 1e-4f) return;
        Vector3 n = change / speed, pi = p.World.Times(n), ci = c.World.Times(n);
        float push = MathF.Min(speed / (Vector3.Dot(n, pi) + Vector3.Dot(n, ci)), (j.Torque + j.Friction) * H);
        float before = Vector3.Dot(n, c.Spin - p.Spin);
        p.Spin -= pi * push;
        c.Spin += ci * push;
        Work += MathF.Max(0f, 0.5f * push * (before + Vector3.Dot(n, c.Spin - p.Spin)));
    }

    // ------------------------------------------------------------------------------------------------
    //  Contacts
    // ------------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Rest(in Ball ball, ref Plane plane)
    {
        ref Body b = ref Bodies[ball.Body];
        Vector3 n = plane.Normal, arm = Vector3.Transform(ball.Offset, b.Turn) - n * ball.Radius;
        float depth = plane.Distance - Vector3.Dot(b.At + arm, n);
        if (depth <= 0f) return;
        plane.Arm = arm;
        plane.Approach = Vector3.Dot(b.Before + Vector3.Cross(b.Spin, arm), n);
        // Something that starts out buried is eased out, not shot out.
        depth = MathF.Min(depth, H * (EaseOut + MathF.Max(0f, -plane.Approach)));
        float push = depth / Give(b, arm, n);
        plane.Push += push;
        Move(ref b, arm, n * push);

        // Grip: undo the sliding since the substep began, as far as the weight on this spot allows.
        Vector3 local = Vector3.Transform(arm, Quaternion.Conjugate(b.Turn));
        Vector3 slid = b.At + arm - b.From - Vector3.Transform(local, b.FromTurn);
        slid -= n * Vector3.Dot(slid, n);
        float far = slid.Length();
        if (far < 1e-6f) return;
        Vector3 t = slid / far;
        Move(ref b, arm, t * -MathF.Min(far / Give(b, arm, t), ball.Friction * push));
    }

    // Take out the speed that the correction itself added, and leave a hard landing a little bounce.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Settle(in Ball ball, in Plane plane)
    {
        if (plane.Push <= 0f) return;
        ref Body b = ref Bodies[ball.Body];
        float speed = Vector3.Dot(b.VelocityAt(plane.Arm), plane.Normal);
        float wanted = plane.Approach < -160f ? -0.12f * plane.Approach : 0f;
        if (speed > wanted)
            Kick(ref b, plane.Arm, plane.Normal * ((wanted - speed) / Give(b, plane.Arm, plane.Normal)));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Separate(in Pair pair)
    {
        Closest(pair, out Vector3 at, out Vector3 bt);
        Vector3 off = bt - at;
        float gap = off.Length();
        if (gap >= pair.Allowed || gap < 1e-4f) return;
        ref Body a = ref Bodies[pair.A];
        ref Body b = ref Bodies[pair.B];
        Vector3 n = off / gap, aa = at - a.At, ba = bt - b.At;
        float closing = Vector3.Dot(a.Velocity + Vector3.Cross(a.Spin, aa) - b.Velocity - Vector3.Cross(b.Spin, ba), n);
        float depth = MathF.Min(pair.Allowed - gap, H * (40f + MathF.Max(0f, closing)));
        float push = depth / (Give(a, aa, n) + Give(b, ba, n));
        Move(ref a, aa, n * -push);
        Move(ref b, ba, n * push);

        // Cloth and armour drag on each other.
        Vector3 slide = (b.Velocity + Vector3.Cross(b.Spin, ba) - a.Velocity - Vector3.Cross(a.Spin, aa)) * H;
        slide -= n * Vector3.Dot(slide, n);
        float far = slide.Length();
        if (far < 1e-6f) return;
        Vector3 t = slide / far;
        Vector3 drag = t * MathF.Min(far / (Give(a, aa, t) + Give(b, ba, t)), 0.35f * push);
        Move(ref a, aa, drag);
        Move(ref b, ba, -drag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Closest(in Pair pair, out Vector3 a, out Vector3 b)
    {
        ref readonly Body ba = ref Bodies[pair.A];
        ref readonly Body bb = ref Bodies[pair.B];
        Closest(ba.Point(pair.A0), ba.Point(pair.A1), bb.Point(pair.B0), bb.Point(pair.B1), out a, out b);
    }

    /// <summary>The points where two line segments come closest to each other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Closest(Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1, out Vector3 a, out Vector3 b)
    {
        Vector3 u = a1 - a0, v = b1 - b0, w = a0 - b0;
        float uu = u.LengthSquared(), vv = v.LengthSquared(), uv = Vector3.Dot(u, v), uw = Vector3.Dot(u, w), vw = Vector3.Dot(v, w);
        float s = 0f, t;
        if (uu < 1e-6f)
            t = vv < 1e-6f ? 0f : Math.Clamp(vw / vv, 0f, 1f);
        else if (vv < 1e-6f)
            (s, t) = (Math.Clamp(-uw / uu, 0f, 1f), 0f);
        else
        {
            float d = uu * vv - uv * uv;
            s = d > 1e-5f * uu * vv ? Math.Clamp((uv * vw - uw * vv) / d, 0f, 1f) : 0.5f;
            t = (uv * s + vw) / vv;
            if (t < 0f) (t, s) = (0f, Math.Clamp(-uw / uu, 0f, 1f));
            else if (t > 1f) (t, s) = (1f, Math.Clamp((uv - uw) / uu, 0f, 1f));
        }
        a = a0 + u * s;
        b = b0 + v * t;
    }
}
