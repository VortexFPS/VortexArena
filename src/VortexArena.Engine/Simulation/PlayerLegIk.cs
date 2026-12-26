using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Stock IQMs export the baked thigh/shin rotations and an independent ankle target.
/// Blending their local tracks separately pulls the boot away from the shin. Resolve
/// this rig explicitly so ordinary parented feet and unfamiliar models are untouched.
/// Bone numbers are one-based, like PlayerSkeleton.
/// </summary>
internal readonly record struct PlayerLegIk(int Thigh, int Shin, int Foot, Vector3 Tip)
{
    public static PlayerLegIk Resolve(SkeletonManager mgr, int handle, ISkeletalModel model, int pelvis, string side)
    {
        int Find(string name) => mgr.FindBone(handle, name + side);
        int Parent(int b) => mgr.GetBoneParent(handle, b);
        int thigh = Find("upperleg"), shin = Find("lowerleg"), foot = Find("foot");
        int hip = Find("hip"), control = Find("leg");
        if (thigh == 0 || shin == 0 || foot == 0 || hip == 0 || control == 0
            || Parent(shin) != thigh || Parent(thigh) != hip || Parent(hip) != pelvis
            || Parent(foot) != control || Parent(control) != Parent(pelvis))
            return default;

        // The shin has no ankle child. Recover its endpoint from the bind pose,
        // cancelling the common root (which can itself carry a scale).
        BoneMatrix Bind(int b) => model.BindRelative(b - 1);
        var leg = BoneMatrix.Concat(BoneMatrix.Concat(Bind(pelvis), Bind(hip)),
            BoneMatrix.Concat(Bind(thigh), Bind(shin)));
        var ankle = Bind(control).Transform(Bind(foot).Origin);
        Vector3 tip = leg.InverseOrthonormal().Transform(ankle);
        return tip.LengthSquared() > 1e-4f ? new(thigh, shin, foot, tip) : default;
    }

    // Some backward runs fold the ankle almost into the hip. Crossing under it
    // then swings the knee through a huge arc in just two frames. Soften the
    // top of the swing while leaving planted boots and jump poses alone.
    public float SwingCorrection(in BoneMatrix thigh, in BoneMatrix shin, Vector3 ankle)
    {
        float length = Vector3.Distance(thigh.Origin, shin.Origin) + shin.Rotate(Tip).Length();
        float drop = thigh.Origin.Z - ankle.Z;
        float start = length * 0.68f;
        if (length < 0.01f || drop >= start) return 0f;

        float band = length * 0.23f;
        float desired = start - band * (1f - MathF.Exp((drop - start) / band));
        // Never move the target out of reach.
        Vector3 delta = ankle - thigh.Origin;
        float limit = MathF.Sqrt(MathF.Max(0, length * length - delta.X * delta.X - delta.Y * delta.Y));
        return MathF.Max(0, MathF.Min(desired, limit) - drop);
    }

    public bool Solve(ref BoneMatrix thigh, ref BoneMatrix shin, Vector3 ankle)
        => TwoBoneIk.Solve(ref thigh, ref shin, shin.Rotate(Tip), ankle, Vector3.UnitX);
}
