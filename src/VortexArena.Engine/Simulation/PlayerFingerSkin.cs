using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Formats.Iqm;

namespace VortexArena.Engine.Simulation;

/// <summary>Some stock gloves have three joints per finger but the entire
/// support glove is bound rigidly to the wrist. Repair only that layout at
/// mesh build time. Parsed IQM data can be shared between loading workers.</summary>
public static class PlayerFingerSkin
{
    public static (byte[]? Bones, byte[]? Weights) Resolve(IqmData data)
    {
        var source = (data.BlendIndexes, data.BlendWeights);
        var joints = data.Joints;
        if (joints.Length != 60 || joints[27].Name != "hand_L" || joints[28].Name != "hand_R"
            || joints[34].Name != "bip01 r hand" || data.BlendIndexes is not { } bones
            || data.BlendWeights is not { } weights || bones.Length != weights.Length
            || bones.Length / 4 != data.Positions.Length || bones.Length % 4 != 0)
            return source;

        // Validate the whole five-finger hierarchy. Leave even partially
        // weighted hands alone, including custom skins and lower detail meshes.
        const int wrist = 27, first = 29, second = 40, third = 50;
        for (int f = 0; f < 5; f++)
            if (joints[first + f].Parent != wrist || joints[second + f].Parent != first + f
                || joints[third + f].Parent != second + f)
                return source;
        for (int i = 0; i < bones.Length; i++)
            if (weights[i] > 0 && bones[i] is >= first and < first + 5
                or >= second and < second + 5 or >= third and < third + 5)
                return source;

        Span<BoneMatrix> bind = stackalloc BoneMatrix[joints.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            var j = joints[i];
            if (j.Parent >= i) return source;
            var local = BoneMatrix.FromTRS(j.Translate, j.Rotate, j.Scale);
            bind[i] = j.Parent < 0 ? local : BoneMatrix.Concat(bind[j.Parent], local);
        }

        var ids = (byte[])bones.Clone();
        var blend = (byte[])weights.Clone();
        for (int v = 0; v < data.Positions.Length; v++)
        {
            int i = 4 * v;
            if (ids[i] != wrist || blend[i] != 255) continue;
            Vector3 p = data.Positions[v];
            // Project onto each finger's centerline. Blend across both the
            // knuckle and the middle joint, leaving the cuff on the wrist.
            float best = 2.25f, along = 0;
            int finger = -1;
            for (int f = 0; f < 5; f++)
            {
                Vector3 basePoint = bind[first + f].Origin;
                Vector3 axis = bind[third + f].Origin - basePoint;
                float length2 = axis.LengthSquared();
                if (length2 < 0.01f) continue;
                float t = Vector3.Dot(p - basePoint, axis) / length2;
                float dist = Vector3.DistanceSquared(p, basePoint + axis * Math.Clamp(t, 0f, 1.5f));
                if (dist < best)
                {
                    finger = f;
                    best = dist;
                    along = t;
                }
            }
            if (finger < 0 || along <= 0) continue;
            float influence = Math.Clamp(along * 2f, 0, 1) * Math.Clamp((2.25f - best) / 1.5f, 0, 1);
            float joint = Math.Clamp(along * 2f - 0.4f, 0, 2);
            int amount = (int)MathF.Round(255 * influence);
            blend[i] = (byte)(255 - amount);
            ids[i + 1] = (byte)((joint < 1 ? first : second) + finger);
            ids[i + 2] = (byte)((joint < 1 ? second : third) + finger);
            blend[i + 2] = (byte)MathF.Round(amount * (joint < 1 ? joint : joint - 1));
            blend[i + 1] = (byte)(amount - blend[i + 2]);
        }
        return (ids, blend);
    }
}
