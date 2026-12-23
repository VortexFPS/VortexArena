using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

internal static class TwoBoneIk
{
    // Analytic two-link solve in model space. Use the clip's bend plane and keep
    // twist by applying only the shortest swing from each old segment to its new one.
    public static bool Solve(ref BoneMatrix root, ref BoneMatrix joint, Vector3 lower, Vector3 end, Vector3 bendHint)
    {
        Vector3 upper = joint.Origin - root.Origin;
        Vector3 target = end - root.Origin;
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
            // A straight limb gives no hint. Use the limb-specific fallback.
            Vector3 hint = MathF.Abs(Vector3.Dot(axis, bendHint)) < 0.95f ? bendHint : Vector3.UnitY;
            pole = hint - axis * Vector3.Dot(hint, axis);
        }
        Vector3 bend = axis * along + Vector3.Normalize(pole) * height;
        root = Swing(root, upper, bend, root.Origin);
        joint = Swing(joint, lower, axis * reach - bend, root.Origin + bend);
        return true;
    }

    public static BoneMatrix Swing(in BoneMatrix joint, Vector3 from, Vector3 to, Vector3 origin)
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
