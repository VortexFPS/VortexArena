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

    // Analytic two-link solve in model space. Use the clip's bend plane and keep
    // twist by applying only the shortest swing from each old segment to its new one.
    public bool Solve(ref BoneMatrix thigh, ref BoneMatrix shin, Vector3 ankle)
    {
        Vector3 upper = shin.Origin - thigh.Origin;
        Vector3 lower = shin.Rotate(Tip);
        Vector3 target = ankle - thigh.Origin;
        if (Vector3.DistanceSquared(upper + lower, target) < 1e-6f) return false;

        float a = upper.Length(), b = lower.Length(), distance = target.Length();
        if (a < 0.001f || b < 0.001f || distance < 0.001f) return false;
        Vector3 axis = target / distance;
        float reach = Math.Clamp(distance, MathF.Abs(a - b), a + b);
        float along = (reach * reach + a * a - b * b) / (2f * reach);
        float height = MathF.Sqrt(MathF.Max(0f, a * a - along * along));

        Vector3 pole = upper / a - lower / b;
        pole -= axis * Vector3.Dot(pole, axis);
        if (pole.LengthSquared() < 1e-6f)
        {
            // A straight leg gives no hint. Bend toward model forward.
            Vector3 hint = MathF.Abs(axis.X) < 0.95f ? Vector3.UnitX : Vector3.UnitZ;
            pole = hint - axis * Vector3.Dot(hint, axis);
        }
        Vector3 knee = axis * along + Vector3.Normalize(pole) * height;
        thigh = Swing(thigh, upper, knee, thigh.Origin);
        shin = Swing(shin, lower, axis * reach - knee, thigh.Origin + knee);
        return true;
    }

    private static BoneMatrix Swing(in BoneMatrix joint, Vector3 from, Vector3 to, Vector3 origin)
    {
        Vector3 axis = Vector3.Cross(from, to);
        float w = MathF.Sqrt(from.LengthSquared() * to.LengthSquared()) + Vector3.Dot(from, to);
        if (w < 1e-5f)
        {
            Vector3 hint = MathF.Abs(from.Z) < 0.9f * from.Length() ? Vector3.UnitZ : Vector3.UnitX;
            axis = Vector3.Cross(from, hint);
            w = 0f;
        }
        Quaternion q = Quaternion.Normalize(new Quaternion(axis, w));
        return new(Vector3.Transform(joint.Fwd, q), Vector3.Transform(joint.Left, q),
            Vector3.Transform(joint.Up, q), origin);
    }
}
