using System.Numerics;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>Stock two-handed weapon rig. Bone numbers are one-based.</summary>
internal readonly record struct PlayerArmIk(int LeftShoulder, int RightShoulder, int Upper, int Elbow, int Wrist,
    int GunArm, int GunElbow, int GunHand, Vector3 Grip)
{
    public static PlayerArmIk Resolve(SkeletonManager mgr, int handle, ISkeletalModel model, int weapon, int idle)
    {
        int Find(string name) => mgr.FindBone(handle, name);
        int Parent(int bone) => mgr.GetBoneParent(handle, bone);
        int left = Find("shoulder_L"), right = Find("shoulder_R"), upper = Find("upperarm_L");
        int elbow = Find("forearm_L"), wrist = Find("hand_L");
        int gunHand = Find("hand_R"), gunElbow = Find("forearm_R"), gunArm = Find("upperarm_R");
        if (weapon == 0 || weapon != Find("bip01 r hand") || left == 0 || right == 0 ||
            Parent(left) == 0 || Parent(left) != Parent(right) ||
            Parent(wrist) != elbow || Parent(elbow) != upper || Parent(upper) != left ||
            Parent(weapon) != gunHand || Parent(gunHand) != gunElbow ||
            Parent(gunElbow) != gunArm || Parent(gunArm) != right)
            return default;

        // Sample the model's own ready pose. Express the support wrist relative
        // to the gun, cancelling the common scale on rigs such as Gak.
        BoneMatrix At(int bone)
        {
            BoneMatrix m = model.FrameRelative(idle, bone - 1);
            for (int p = Parent(bone); p > 0; p = Parent(p))
                m = BoneMatrix.Concat(model.FrameRelative(idle, p - 1), m);
            return m;
        }
        var tag = At(weapon);
        float scale = tag.Up.Length();
        if (scale < 1e-5f) return default;
        var grip = tag.ToRigid().InverseOrthonormal().Transform(At(wrist).Origin) / scale;
        return new(left, right, upper, elbow, wrist, gunArm, gunElbow, gunHand, grip);
    }

    public void Apply(PlayerSkeleton player, float weight, PlayerFingers? grip)
    {
        var upper = player.GetBoneAbs(Upper);
        var elbow = player.GetBoneAbs(Elbow);
        var hand = player.GetBoneAbs(Wrist);
        var tag = player.GetBoneAbs(player.BoneWeapon);
        Vector3 target = Vector3.Lerp(hand.Origin, tag.Transform(grip?.Wrist ?? Grip), weight);
        float extent = Vector3.Distance(upper.Origin, elbow.Origin) + Vector3.Distance(elbow.Origin, hand.Origin);
        if (extent < 0.001f) return;

        // Shorter arms need some give at the collarbone. Roll it forward
        // toward the grip by at most ~17 degrees, then tuck the gun in.
        float excess = Vector3.Distance(target, upper.Origin) - extent * 0.92f;
        if (excess > 0)
        {
            var shoulder = player.GetBoneAbs(LeftShoulder);
            Vector3 span = upper.Origin - shoulder.Origin;
            float limit = span.Length() * 0.29f;
            if (limit > 0.001f)
            {
                float roll = limit * MathF.Tanh(excess / limit) * weight;
                var toward = span + Vector3.Normalize(target - upper.Origin) * roll;
                player.SetJointOrientation(LeftShoulder, TwoBoneIk.Swing(shoulder, span, toward, shoulder.Origin));
                upper = player.GetBoneAbs(Upper);
                elbow = player.GetBoneAbs(Elbow);
            }
            Vector3 delta = target - upper.Origin;
            excess = delta.Length() - extent * 0.92f;
            if (excess > 0)
            {
                var gunHand = player.GetBoneAbs(GunHand);
                // Let the gun follow the support arm up to the same soft
                // reach used by Bend. A fixed cap left Gak's wrist behind
                // during strafes. Ease earlier for the uncalibrated fallback pose.
                float tuck = SoftLimit(excess, extent * (grip == null ? 0.25f : 0.38f), extent * 0.08f) * weight;
                var goal = gunHand.Origin - Vector3.Normalize(delta) * tuck;
                Bend(player, GunArm, GunElbow, GunHand, player.GetBoneAbs(GunArm), player.GetBoneAbs(GunElbow),
                    gunHand, goal, MathF.Min(tuck, 1f));
                target += (player.GetBoneAbs(GunHand).Origin - gunHand.Origin) * weight;
            }
        }
        Bend(player, Upper, Elbow, Wrist, upper, elbow, hand, target, weight);
        if (grip != null)
        {
            // Follow the weapon's roll and pitch as well as its position.
            player.SetJointOrientation(Wrist, grip.SupportPalm(tag, hand, weight));
        }
    }

    private static float SoftLimit(float value, float limit, float band)
    {
        float start = limit - band;
        return band > 1e-5f && value > start ? limit - band * MathF.Exp((start - value) / band) : value;
    }

    internal static void Bend(PlayerSkeleton player, int armBone, int elbowBone, int wristBone,
        BoneMatrix upper, BoneMatrix elbow, in BoneMatrix hand, Vector3 target, float weight)
    {
        // Soften the last few percent of extension to prevent an elbow pop.
        Vector3 direction = target - upper.Origin;
        Vector3 lower = player.GetBoneAbs(wristBone).Origin - elbow.Origin;
        float extent = Vector3.Distance(upper.Origin, elbow.Origin) + lower.Length();
        float distance = direction.Length();
        float reach = SoftLimit(distance, extent, extent * 0.08f * weight);
        if (reach < distance)
            target = upper.Origin + direction * (reach / distance);
        if (!TwoBoneIk.Solve(ref upper, ref elbow, lower, target, -Vector3.UnitZ)) return;
        player.SetJointOrientation(armBone, upper);
        player.SetJointOrientation(elbowBone, elbow);
        player.SetJointOrientation(wristBone, hand);
    }
}
