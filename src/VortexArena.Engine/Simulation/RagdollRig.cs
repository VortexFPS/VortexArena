using System.Numerics;
using System.Runtime.CompilerServices;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// A player model taken apart into the sixteen bodies of a <see cref="Ragdoll"/>: which bone each one is, how big
/// and heavy it is, and how far its joint turns. Sizes come from the model's own vertices, so a thin and a bulky
/// character both lie on the floor instead of in or above it. Measured once per model.
/// <para>Every body has axes that mean the same on every model: Z runs back up the limb, X is the side the knee or
/// the elbow points to, and bending the joint turns about Y. Trunk, head and feet are X forward, Z up.</para>
/// </summary>
public sealed class RagdollRig
{
    internal const int Pelvis = 0, Abdomen = 1, Chest = 2, Head = 3, UpperArm = 4, Forearm = 5, Hand = 6,
        Thigh = 10, Shin = 11, Foot = 12, Count = 16;
    /// <summary>From a part of the left arm or leg to the same part of the right one.</summary>
    internal const int RightArm = 3, RightLeg = 3;

    private const float Deg = MathF.PI / 180f;

    internal readonly record struct Sphere(Vector3 At, float Radius);

    /// <summary>
    /// One body. <paramref name="Frame"/> turns the bone's axes into the body's, <paramref name="Centre"/> leads from the
    /// bone to the centre of mass; that, the balls and the core are along the body's axes. The core is the line down
    /// the middle that keeps other limbs a <paramref name="Radius"/> away.
    /// </summary>
    internal readonly record struct Part(int Bone, BoneMatrix Frame, Vector3 Centre, float Mass, Vector3 Inertia,
        Sphere[] Balls, Vector3 CoreA, Vector3 CoreB, float Radius);

    internal Part[] Parts { get; private init; } = Array.Empty<Part>();
    /// <summary>The body that each bone of the model moves with.</summary>
    internal int[] BodyOf { get; private init; } = Array.Empty<int>();
    /// <summary>Bones of the fingers, which go slack on their own.</summary>
    internal bool[] Finger { get; private init; } = Array.Empty<bool>();
    internal int[] ParentOf { get; private init; } = Array.Empty<int>();
    internal BoneMatrix[] BindLocal { get; private init; } = Array.Empty<BoneMatrix>();
    internal PlayerMounts.Mount[] Mounts { get; private init; } = Array.Empty<PlayerMounts.Mount>();
    internal float ThighLength { get; private init; }
    internal float BindScale { get; private init; }
    internal float Mass { get; private init; }

    private static readonly ConditionalWeakTable<IqmData, RagdollRig?> Cache = new();

    /// <summary>The rig of <paramref name="iqm"/>, or null for a model that is not built like the stock players.</summary>
    internal static RagdollRig? For(IqmData iqm, PlayerLegRig? legs, int idleFrame)
    {
        if (legs is null) return null;
        lock (Cache)
        {
            if (!Cache.TryGetValue(iqm, out RagdollRig? rig))
                Cache.Add(iqm, rig = Measure(iqm, legs, idleFrame));
            return rig;
        }
    }

    internal static int ParentPart(int part) => part switch
    {
        Pelvis => -1,
        Abdomen or Thigh or Thigh + RightLeg => Pelvis,
        Chest => Abdomen,
        Head or UpperArm or UpperArm + RightArm => Chest,
        _ => part - 1,
    };

    private static string BoneOf(int part)
    {
        string side = part is >= UpperArm + RightArm and < Thigh or >= Thigh + RightLeg ? "_R" : "_L";
        return part switch
        {
            Pelvis => "spine1", Abdomen => "spine2", Chest => "spine4", Head => "neck",
            UpperArm or UpperArm + RightArm => "upperarm" + side, Forearm or Forearm + RightArm => "forearm" + side,
            Hand or Hand + RightArm => "hand" + side, Thigh or Thigh + RightLeg => "upperleg" + side,
            Shin or Shin + RightLeg => "lowerleg" + side, _ => "foot" + side,
        };
    }

    // Kilograms, about what an armoured adult weighs. Hands and feet are a little heavy, which keeps them calm.
    private static float MassOf(int part) => part switch
    {
        Pelvis => 12f, Abdomen => 11f, Chest => 18f, Head => 5.5f,
        UpperArm or UpperArm + RightArm => 2.6f, Forearm or Forearm + RightArm => 1.7f, Hand or Hand + RightArm => 0.9f,
        Thigh or Thigh + RightLeg => 8.5f, Shin or Shin + RightLeg => 4f, _ => 1.6f,
    };

    private static RagdollRig? Measure(IqmData iqm, PlayerLegRig legs, int idleFrame)
    {
        IqmJoint[] joints = iqm.Joints;
        int n = joints.Length;
        if (iqm.BlendIndexes is null || iqm.BlendWeights is null || (uint)idleFrame >= (uint)iqm.Frames.Length) return null;
        var bones = new int[Count];
        for (int i = 0; i < Count; i++)
        {
            string name = BoneOf(i);
            if ((bones[i] = Array.FindIndex(joints, j => j.Name == name)) < 0) return null;
        }
        int skull = Array.FindIndex(joints, j => j.Name == "head");

        var model = new IqmSkeletalModel(iqm);
        BoneMatrix turn = legs.RestTurn;
        var rest = new BoneMatrix[n];
        var idle = new BoneMatrix[n];
        var bind = new BoneMatrix[n];
        for (int i = 0; i < n; i++)
        {
            int p = joints[i].Parent;
            bind[i] = model.BindRelative(i);
            rest[i] = BoneMatrix.Concat(p >= 0 ? rest[p] : turn, bind[i]);
            idle[i] = p >= 0 ? BoneMatrix.Concat(idle[p], model.FrameRelative(idleFrame, i)) : model.FrameRelative(idleFrame, i);
        }

        // Every bone goes with the nearest body above it. The ankle controls hang off the root, but move the boots.
        var bodyOf = new int[n];
        var finger = new bool[n];
        for (int i = 0; i < n; i++)
        {
            int p = joints[i].Parent;
            int own = Array.IndexOf(bones, i);
            bodyOf[i] = own >= 0 ? own : joints[i].Name switch
            {
                "leg_L" or "toe_L" => Foot, "leg_R" or "toe_R" => Foot + RightLeg,
                _ => p >= 0 ? bodyOf[p] : Pelvis,
            };
            finger[i] = own < 0 && bodyOf[i] is Hand or Hand + RightArm && own < 0 && !joints[i].Name.StartsWith("bip01", StringComparison.Ordinal);
        }

        static BoneMatrix Spin(in BoneMatrix m) => m.ToRigid() is var r ? new(r.Fwd, r.Left, r.Up, Vector3.Zero) : default;
        static BoneMatrix From(in BoneMatrix bone, in BoneMatrix frame) => BoneMatrix.Concat(Spin(bone).InverseOrthonormal(), frame);

        var frames = new BoneMatrix[Count];
        var length = new float[Count];
        foreach (int i in new[] { Pelvis, Abdomen, Chest, Head }) frames[i] = From(rest[bones[i]], BoneMatrix.Identity);
        foreach (var (leg, side) in new[] { (legs.Left, 0), (legs.Right, RightLeg) })
        {
            frames[Thigh + side] = leg.ThighTurn.InverseOrthonormal();
            frames[Shin + side] = leg.ShinTurn.InverseOrthonormal();
            frames[Foot + side] = leg.FootTurn.InverseOrthonormal();
            (length[Thigh + side], length[Shin + side]) = (leg.ThighLength, leg.ShinLength);
        }
        foreach (int side in new[] { 0, RightArm })
        {
            // The rest pose holds the arms straight, which says nothing about how the elbow bends. The idle pose does.
            Vector3 upper = idle[bones[Forearm + side]].Origin - idle[bones[UpperArm + side]].Origin;
            Vector3 lower = idle[bones[Hand + side]].Origin - idle[bones[Forearm + side]].Origin;
            Vector3 hinge = Vector3.Cross(upper, lower);
            if (hinge.Length() < 0.05f * upper.Length() * lower.Length()) return null;
            hinge = Vector3.Normalize(hinge);
            frames[UpperArm + side] = From(idle[bones[UpperArm + side]], PlayerLegRig.Limb(upper, hinge));
            frames[Forearm + side] = From(idle[bones[Forearm + side]], PlayerLegRig.Limb(lower, hinge));
            // Hands start out in line with the forearm.
            BoneMatrix straight = BoneMatrix.Concat(Spin(rest[bones[Forearm + side]]), frames[Forearm + side]);
            frames[Hand + side] = From(rest[bones[Hand + side]], straight);
            length[UpperArm + side] = Vector3.Distance(rest[bones[UpperArm + side]].Origin, rest[bones[Forearm + side]].Origin);
            length[Forearm + side] = Vector3.Distance(rest[bones[Forearm + side]].Origin, rest[bones[Hand + side]].Origin);
        }

        // The skin of each body, seen along its axes.
        var skin = new List<Vector3>[Count];
        var toBody = new BoneMatrix[Count];
        for (int i = 0; i < Count; i++)
        {
            skin[i] = new List<Vector3>();
            BoneMatrix at = BoneMatrix.Concat(Spin(rest[bones[i]]), frames[i]);
            toBody[i] = new BoneMatrix(at.Fwd, at.Left, at.Up, rest[bones[i]].Origin).InverseOrthonormal();
        }
        for (int v = 0; v < iqm.Positions.Length; v++)
        {
            int bone = PlayerLegRig.Heaviest(iqm, v);
            if ((uint)bone >= (uint)n) continue;
            int body = bodyOf[bone];
            if (body == Head && bone != skull) continue; // the neck is thinner than the head and belongs to nothing
            skin[body].Add(toBody[body].Transform(turn.Transform(iqm.Positions[v])));
        }

        var parts = new Part[Count];
        float mass = 0f;
        for (int i = 0; i < Count; i++)
        {
            if (skin[i].Count < 8) return null;
            mass += MassOf(i);
            parts[i] = length[i] > 0f ? Rod(i, bones[i], frames[i], length[i], skin[i]) : Block(i, bones[i], frames[i], skin[i]);
        }
        return new RagdollRig
        {
            Parts = parts, BodyOf = bodyOf, Finger = finger, ParentOf = Array.ConvertAll(joints, j => j.Parent), BindLocal = bind,
            Mounts = PlayerMounts.Of(model),
            ThighLength = legs.Left.ThighLength, BindScale = rest[bones[Pelvis]].Up.Length(), Mass = mass,
        };
    }

    private static float Percentile(List<Vector3> points, Func<Vector3, float> of, float share)
    {
        var values = new float[points.Count];
        for (int i = 0; i < values.Length; i++) values[i] = of(points[i]);
        Array.Sort(values);
        return values[Math.Clamp((int)(share * values.Length), 0, values.Length - 1)];
    }

    // An upper arm, a forearm, a thigh or a shin: from its bone down to the next one.
    private static Part Rod(int part, int bone, BoneMatrix frame, float length, List<Vector3> skin)
    {
        // Flesh is rarely wrapped evenly around the bone.
        var axis = new Vector3(Percentile(skin, p => p.X, 0.5f), Percentile(skin, p => p.Y, 0.5f), 0f);
        axis *= MathF.Min(1f, 0.12f * length / MathF.Max(0.01f, axis.Length()));
        float radius = Percentile(skin, p => new Vector2(p.X - axis.X, p.Y - axis.Y).Length(), 0.6f);
        radius = Math.Clamp(radius, 0.08f * length, 0.4f * length);
        bool leg = part >= Thigh, last = part is Forearm or Forearm + RightArm or Shin or Shin + RightLeg;
        var centre = new Vector3(0, 0, -0.45f * length);
        float end = last ? 0.72f * radius : 0.85f * radius;
        var balls = new List<Sphere>
        {
            new(axis with { Z = -0.5f * length } - centre, radius),
            new(new Vector3(0.4f * axis.X, 0.4f * axis.Y, -length) - centre, end),
        };
        // The shoulder stands out beyond the chest, and is what a body on its side lies on.
        if (part is UpperArm or UpperArm + RightArm) balls.Add(new(axis with { Z = -0.3f * radius } - centre, 0.9f * radius));
        float m = MassOf(part), across = m * (length * length / 12f + radius * radius / 4f);
        // A thin rod spins about its length at the slightest touch. Real ones have flesh that lags behind.
        var inertia = new Vector3(across, across, MathF.Max(0.5f * m * radius * radius, 0.4f * across));
        return new Part(bone, frame, centre, m, inertia, balls.ToArray(), axis with { Z = -radius } - centre,
            axis with { Z = MathF.Min(-radius, -length + (leg ? 0.5f : 0.3f) * radius) } - centre, 0.88f * radius);
    }

    // Trunk, head, hands and feet: as big as a box around most of its skin.
    private static Part Block(int part, int bone, BoneMatrix frame, List<Vector3> skin)
    {
        const float cut = 0.07f;
        var low = new Vector3(Percentile(skin, p => p.X, cut), Percentile(skin, p => p.Y, cut), Percentile(skin, p => p.Z, cut));
        var high = new Vector3(Percentile(skin, p => p.X, 1 - cut), Percentile(skin, p => p.Y, 1 - cut), Percentile(skin, p => p.Z, 1 - cut));
        Vector3 half = Vector3.Max((high - low) * 0.5f, new Vector3(0.6f)), centre = (high + low) * 0.5f;
        if (part < UpperArm) centre.Y = 0f;
        float m = MassOf(part), radius, wide;
        Sphere[] balls;
        Vector3 a, b;
        switch (part)
        {
            case Pelvis or Chest:
                radius = MathF.Min(half.X, half.Y) * 0.95f;
                wide = MathF.Max(0f, half.Y - radius);
                float high1 = part == Chest ? 0.25f * half.Z : 0f;
                a = new(0, wide, high1);
                b = new(0, -wide, high1);
                balls = new Sphere[] { new(a, radius), new(b, radius) };
                break;
            case Abdomen:
                radius = MathF.Min(half.X, half.Y) * 0.9f;
                a = b = default;
                balls = new Sphere[] { new(default, radius) };
                break;
            case Head:
                radius = (half.X + half.Y + half.Z) / 3f;
                a = b = default;
                balls = new Sphere[] { new(default, radius) };
                break;
            case Hand or Hand + RightArm:
                // Along the fingers; the palm is flat, so its thickness is the smaller of the other two.
                radius = MathF.Max(0.5f, 0.8f * MathF.Min(half.X, half.Y));
                wide = MathF.Max(0f, half.Z - radius);
                a = new(0, 0, wide);
                b = new(0, 0, -wide);
                balls = new Sphere[] { new(b * 0.7f, radius) };
                break;
            default:
                radius = Math.Clamp(0.8f * half.Z, 0.8f, 3f);
                Vector3 toe = new(half.X - radius, MathF.Max(0f, half.Y - radius), radius - half.Z);
                a = new(radius - half.X, 0, radius - half.Z);
                b = toe with { Y = 0f };
                balls = new Sphere[] { new(a, radius), new(toe, radius), new(toe with { Y = -toe.Y }, radius) };
                break;
        }
        Vector3 q = half * half * (m / 3f);
        var inertia = new Vector3(q.Y + q.Z, q.X + q.Z, q.X + q.Y);
        inertia = Vector3.Max(inertia, new Vector3(0.5f * MathF.Max(inertia.X, MathF.Max(inertia.Y, inertia.Z))));
        // Hands and feet are caught between the ground and a limb many times their weight. Turning a little heavier than
        // they are keeps them from being flicked about.
        if (part is Hand or Hand + RightArm) inertia *= 9f;
        if (part is Foot or Foot + RightLeg) inertia *= 8f;
        return new Part(bone, frame, centre, m, inertia, balls, a, b, (part < UpperArm ? 0.92f : 0.85f) * radius);
    }

    // ------------------------------------------------------------------------------------------------
    //  Joints
    // ------------------------------------------------------------------------------------------------

    /// <summary>An arm hanging down: the elbow points back.</summary>
    private static readonly Quaternion Hanging = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);

    /// <summary>The rotation, against the chest, of an upper arm that points along <paramref name="to"/>.</summary>
    internal static Quaternion ArmToward(Vector3 to)
    {
        to = Vector3.Normalize(to);
        Vector3 axis = Vector3.Cross(-Vector3.UnitZ, to);
        float sin = axis.Length(), angle = MathF.Atan2(sin, -to.Z);
        Vector3 n = sin > 1e-4f ? axis / sin : Vector3.UnitY;
        return Quaternion.CreateFromAxisAngle(n, angle) * Hanging;
    }

    /// <summary>
    /// How far the joint above a body turns, in people. The limits of a living joint are a little wider than where it
    /// stops being comfortable, and a dead one goes all the way to them.
    /// </summary>
    internal static RagdollSolver.Joint JointOf(int part)
    {
        bool right = part is >= UpperArm + RightArm and < Thigh or >= Thigh + RightLeg;
        var j = new RagdollSolver.Joint { Parent = ParentPart(part), Child = part, Neutral = Quaternion.Identity, Target = Quaternion.Identity };
        // Side bends are given for the left half of the body, where positive leads away from it.
        void Range(float minX, float maxX, float minY, float maxY, float twist)
        {
            (j.MinX, j.MaxX) = right ? (-maxX * Deg, -minX * Deg) : (minX * Deg, maxX * Deg);
            (j.MinY, j.MaxY, j.Twist) = (minY * Deg, maxY * Deg, twist * Deg);
        }
        switch (part)
        {
            case Abdomen: Range(-18, 18, -14, 32, 16); break;
            case Chest: Range(-18, 18, -14, 30, 20); break;
            case Head: Range(-38, 38, -42, 48, 60); break;
            case UpperArm or UpperArm + RightArm:
                Range(-92, 92, -92, 92, 75);
                j.Neutral = ArmToward(new Vector3(0.50f, right ? -0.62f : 0.62f, -0.42f));
                break;
            case Forearm or Forearm + RightArm: (j.Hinge, j.MinY, j.MaxY) = (true, 2 * Deg, 142 * Deg); break;
            case Hand or Hand + RightArm: Range(-22, 22, -55, 60, 45); break;
            case Thigh or Thigh + RightLeg: Range(-18, 42, -112, 14, 32); break;
            case Shin or Shin + RightLeg: (j.Hinge, j.MinY, j.MaxY) = (true, 1 * Deg, 138 * Deg); break;
            default: Range(-14, 14, -18, 38, 12); break;
        }
        return j;
    }

    /// <summary>
    /// Limbs that would otherwise pass through each other. Neighbours are kept apart by the limits of the joint between
    /// them.
    /// </summary>
    internal static readonly (int A, int B)[] Apart = Neighbours();

    private static (int, int)[] Neighbours()
    {
        const int r = RightArm; // the same step for legs
        var pairs = new List<(int, int)>();
        foreach (int s in new[] { 0, r })
        {
            foreach (int trunk in new[] { Pelvis, Abdomen, Chest, Head })
            {
                pairs.Add((trunk, Forearm + s));
                pairs.Add((trunk, Hand + s));
            }
            pairs.Add((Abdomen, UpperArm + s));
            pairs.Add((Head, UpperArm + s));
            pairs.Add((Pelvis, Shin + s));
            pairs.Add((Chest, Thigh + s));
            pairs.Add((Chest, Shin + s));
            pairs.Add((Head, Thigh + s));
            pairs.Add((Head, Shin + s));
            foreach (int t in new[] { 0, r })
            {
                pairs.Add((Forearm + s, Thigh + t));
                pairs.Add((Hand + s, Thigh + t));
                pairs.Add((Hand + s, Shin + t));
                pairs.Add((Forearm + s, Shin + t));
            }
        }
        pairs.Add((Forearm, Forearm + r));
        pairs.Add((Forearm, Hand + r));
        pairs.Add((Hand, Forearm + r));
        pairs.Add((Hand, Hand + r));
        pairs.Add((UpperArm, Forearm + r));
        pairs.Add((Forearm, UpperArm + r));
        pairs.Add((Thigh, Thigh + r));
        pairs.Add((Thigh, Shin + r));
        pairs.Add((Shin, Thigh + r));
        pairs.Add((Shin, Shin + r));
        pairs.Add((Shin, Foot + r));
        pairs.Add((Foot, Shin + r));
        pairs.Add((Foot, Foot + r));
        return pairs.ToArray();
    }
}
