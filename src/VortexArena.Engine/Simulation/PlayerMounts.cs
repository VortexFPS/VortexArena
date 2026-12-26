using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Forge;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// The joints of Player Forge outfits that lie between two others: knee caps, elbow caps and cloth turn half as far as
/// the limb beside them, and each plate of the waist takes its own share of the bend in the spine. They hang on the
/// first joint, sit where the second one is and carry nothing else. Pistons (struts) are held by one plate and point at
/// another. Clips hold the poses of all these too, but aim, the procedural body and ragdolls move the limbs since.
/// </summary>
internal sealed class PlayerMounts
{
    public static readonly PlayerMounts None = new([], []);

    public readonly Mount[] Hinges;
    public readonly Strut[] Struts;

    private PlayerMounts(Mount[] hinges, Strut[] struts) => (Hinges, Struts) = (hinges, struts);

    /// <summary>Bones are counted from 0. <paramref name="Straight"/> is the second joint's bind rotation, seen from the first.</summary>
    internal readonly record struct Mount(int Bone, int Before, int After, Quaternion Straight, float Share)
    {
        public Quaternion Turn(Quaternion after) => Quaternion.Slerp(Straight, after, Share);
    }

    /// <summary><paramref name="Seat"/> is its bind pose seen from <paramref name="Low"/>, the plate that holds it, and
    /// <paramref name="End"/> the point of <paramref name="High"/> that it points at, <paramref name="Way"/> from its seat.</summary>
    internal readonly record struct Strut(int Bone, int Low, int High, BoneMatrix Seat, Vector3 End, Vector3 Way)
    {
        public BoneMatrix Between(in BoneMatrix low, in BoneMatrix high)
        {
            Vector3 at = low.Transform(Seat.Origin);
            Vector3 a = Vector3.Normalize(low.Rotate(Way)), b = Vector3.Normalize(high.Transform(End) - at);
            var swing = Quaternion.Normalize(new Quaternion(Vector3.Cross(a, b), 1f + Vector3.Dot(a, b)));
            return BoneMatrix.FromTRS(at, swing * Rotation(low) * Rotation(Seat), new Vector3(low.Up.Length()));
        }
    }

    public static PlayerMounts Of(ISkeletalModel model)
    {
        var found = new List<Mount>();
        var struts = new List<Strut>();
        int count = model.BoneCount;
        for (int i = 0; i < count; i++)
        {
            string name = model.BoneName(i);
            if (ForgeMesh.Strut(name) is { } strut)
            {
                int low = Find(strut.Low), high = Find(strut.High);
                if (low < 0 || high < 0 || model.BoneParent(i) < 0) continue;
                BoneMatrix down = Bind(model, low).InverseOrthonormal(), seat = BoneMatrix.Concat(down, Bind(model, i));
                struts.Add(new(i, low, high, seat, Bind(model, high).InverseOrthonormal().Transform(strut.End), down.Transform(strut.End) - seat.Origin));
                continue;
            }
            var hinge = ForgeMesh.PlateHinge(name);
            string target = name switch
            {
                "mid_knee_L" or "mid_knee_R" => "lowerleg" + name[^2..],
                "mid_elbow_L" or "mid_elbow_R" => "forearm" + name[^2..],
                "mid_hip_L" or "mid_hip_R" => "upperleg" + name[^2..],
                "mid_arm_L" or "mid_arm_R" => "upperarm" + name[^2..],
                _ => hinge?.Next ?? ""
            };
            int before = model.BoneParent(i), after = target == "" || before < 0 ? -1 : Find(target);
            if (after >= 0 && Straight(model, before, after) is { } straight)
                found.Add(new(i, before, after, straight, hinge?.Share ?? .5f));
        }
        return found.Count + struts.Count == 0 ? None : new(found.ToArray(), struts.ToArray());

        int Find(string name)
        {
            for (int b = 0; b < count; b++)
                if (model.BoneName(b) == name) return b;
            return -1;
        }
    }

    private static BoneMatrix Bind(ISkeletalModel model, int bone)
    {
        var at = BoneMatrix.Identity;
        for (; bone >= 0; bone = model.BoneParent(bone))
            at = BoneMatrix.Concat(model.BindRelative(bone), at);
        return at;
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
    public void Follow(Span<BoneMatrix> pose)
    {
        foreach (ref readonly Mount m in Hinges.AsSpan())
        {
            BoneMatrix after = pose[m.After];
            Quaternion before = Rotation(pose[m.Before]);
            Quaternion turn = before * m.Turn(Quaternion.Inverse(before) * Rotation(after));
            pose[m.Bone] = BoneMatrix.FromTRS(after.Origin, turn, new Vector3(after.Up.Length()));
        }
        foreach (ref readonly Strut s in Struts.AsSpan())
            pose[s.Bone] = s.Between(pose[s.Low], pose[s.High]);
    }

    public static Quaternion Rotation(BoneMatrix m)
    {
        m = m.ToRigid();
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            m.Fwd.X, m.Fwd.Y, m.Fwd.Z, 0, m.Left.X, m.Left.Y, m.Left.Z, 0, m.Up.X, m.Up.Y, m.Up.Z, 0, 0, 0, 0, 1)));
    }
}
