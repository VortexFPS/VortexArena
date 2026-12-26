using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Forge;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The joints of Player Forge outfits that lie between two others: knee caps, elbow caps and cloth turn half as far as
/// the limb beside them, and each plate of the waist takes its own share of the bend in the spine. They hang on the
/// first joint, sit where the second one is and carry nothing else. Clips hold their poses too, but aim, the procedural
/// body and ragdolls move the limbs since.
/// </summary>
internal static class PlayerMounts
{
    /// <summary>Bones are counted from 0. <paramref name="Straight"/> is the second joint's bind rotation, seen from the first.</summary>
    internal readonly record struct Mount(int Bone, int Before, int After, Quaternion Straight, float Share)
    {
        public Quaternion Turn(Quaternion after) => Quaternion.Slerp(Straight, after, Share);
    }

    public static Mount[] Of(ISkeletalModel model)
    {
        var found = new List<Mount>();
        int count = model.BoneCount;
        for (int i = 0; i < count; i++)
        {
            string name = model.BoneName(i);
            var hinge = ForgeMesh.PlateHinge(name);
            string target = name switch
            {
                "mid_knee_L" or "mid_knee_R" => "lowerleg" + name[^2..],
                "mid_elbow_L" or "mid_elbow_R" => "forearm" + name[^2..],
                "mid_hip_L" or "mid_hip_R" => "upperleg" + name[^2..],
                "mid_arm_L" or "mid_arm_R" => "upperarm" + name[^2..],
                _ => hinge?.Next ?? ""
            };
            int before = model.BoneParent(i), after = -1;
            if (target == "" || before < 0) continue;
            for (int b = 0; b < count && after < 0; b++)
                if (model.BoneName(b) == target) after = b;
            if (after >= 0 && Straight(model, before, after) is { } straight)
                found.Add(new(i, before, after, straight, hinge?.Share ?? .5f));
        }
        return found.ToArray();
    }

    /// <summary>How a joint is turned, seen from one it hangs on, in the bind pose; null when it does not hang on it.</summary>
    public static Quaternion? Straight(ISkeletalModel model, int before, int after)
    {
        var straight = BoneMatrix.Identity;
        for (; after >= 0 && after != before; after = model.BoneParent(after))
            straight = BoneMatrix.Concat(model.BindRelative(after), straight);
        return after == before ? Rotation(straight) : null;
    }

    /// <summary>Put them where the other bones of <paramref name="pose"/>, in the model's space, want them.</summary>
    public static void Follow(Mount[] mounts, Span<BoneMatrix> pose)
    {
        foreach (ref readonly Mount m in mounts.AsSpan())
        {
            BoneMatrix after = pose[m.After];
            Quaternion before = Rotation(pose[m.Before]);
            Quaternion turn = before * m.Turn(Quaternion.Inverse(before) * Rotation(after));
            pose[m.Bone] = BoneMatrix.FromTRS(after.Origin, turn, new Vector3(after.Up.Length()));
        }
    }

    public static Quaternion Rotation(BoneMatrix m)
    {
        m = m.ToRigid();
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0, m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1)));
    }
}
