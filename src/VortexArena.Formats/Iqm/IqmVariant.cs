using System;
using System.Numerics;

namespace VortexArena.Formats.Iqm;

/// <summary>
/// Whether two IQM files are versions of the same character, so that one can be drawn in place of the other: the
/// simpler <c>_lod1</c>/<c>_lod2</c> files beside a player model.
/// </summary>
public static class IqmVariant
{
    /// <summary>The same bones in the same rest pose: a pose made for one then fits the other.</summary>
    public static bool SameSkeleton(IqmData a, IqmData b)
    {
        if (a.Joints.Length != b.Joints.Length)
            return false;
        for (int i = 0; i < a.Joints.Length; i++)
        {
            IqmJoint p = a.Joints[i], q = b.Joints[i];
            // q and -q are the same rotation, and the exporters did not agree on the sign.
            if (p.Name != q.Name || p.Parent != q.Parent
                || Vector3.Distance(p.Translate, q.Translate) > 0.01f || Vector3.Distance(p.Scale, q.Scale) > 0.001f
                || MathF.Abs(Quaternion.Dot(Quaternion.Normalize(p.Rotate), Quaternion.Normalize(q.Rotate))) < 0.99999f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// For every material of the full model, in its order, the place of the same material in a simpler version. Some
    /// stock files list theirs in another order. Null when the version lacks one.
    /// </summary>
    public static int[]? MatchMaterials(ReadOnlySpan<string> full, ReadOnlySpan<string> simpler)
    {
        var order = new int[full.Length];
        for (int i = 0; i < full.Length; i++)
        {
            int at = -1;
            for (int j = 0; j < simpler.Length && at < 0; j++)
                if (simpler[j] == full[i] && !order.AsSpan(0, i).Contains(j))
                    at = j;
            if (at < 0)
                return null;
            order[i] = at;
        }
        return order;
    }
}
