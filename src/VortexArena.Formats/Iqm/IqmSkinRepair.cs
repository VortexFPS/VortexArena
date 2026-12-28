using System.Numerics;

namespace VortexArena.Formats.Iqm;

/// <summary>
/// Gives a bone to every vertex an exporter left without one. A vertex whose four weights are all zero follows
/// nothing: it stays behind, or is pinned to the root, while the skin around it moves, and draws a spike across the
/// model. Three stock player models have some (<c>megaerebus</c>, <c>ignismasked</c>, <c>seraphinamasked</c>).
/// </summary>
public static class IqmSkinRepair
{
    /// <summary>
    /// Every vertex of a mesh without weights takes the bones and weights of the nearest vertex of the same mesh
    /// that has some, so the skin stays in one piece. In a mesh with none at all, it takes the bone nearest to it in
    /// the rest pose. Vertices with weights are left exactly as they were. Changes the arrays it is given.
    /// </summary>
    /// <returns>How many vertices were repaired.</returns>
    public static int Apply(IqmJoint[] joints, IqmMesh[] meshes, Vector3[] positions, byte[]? bones, byte[]? weights)
    {
        if (joints.Length == 0 || bones is null || weights is null)
            return 0;

        int repaired = 0;
        Vector3[]? rest = null;
        var bare = new List<int>();
        foreach (IqmMesh mesh in meshes)
        {
            int end = mesh.FirstVertex + mesh.VertexCount;
            bare.Clear();
            for (int v = mesh.FirstVertex; v < end; v++)
                if (IsUnweighted(weights, v))
                    bare.Add(v);
            if (bare.Count == 0)
                continue;

            // All found before any is written: a repaired vertex must not become the neighbour of the next one.
            var donors = new int[bare.Count];
            for (int i = 0; i < donors.Length; i++)
                donors[i] = NearestWeighted(positions, weights, mesh.FirstVertex, end, positions[bare[i]]);
            for (int i = 0; i < donors.Length; i++)
            {
                int to = bare[i] * 4;
                if (donors[i] >= 0)
                {
                    bones.AsSpan(donors[i] * 4, 4).CopyTo(bones.AsSpan(to, 4));
                    weights.AsSpan(donors[i] * 4, 4).CopyTo(weights.AsSpan(to, 4));
                }
                else
                {
                    rest ??= RestPositions(joints);
                    bones.AsSpan(to, 4).Clear();
                    bones[to] = NearestJoint(rest, positions[bare[i]]);
                    weights[to] = 255;
                }
            }
            repaired += donors.Length;
        }
        return repaired;
    }

    /// <summary>Whether all four weights of a vertex are zero.</summary>
    public static bool IsUnweighted(ReadOnlySpan<byte> weights, int vertex)
        => (weights[vertex * 4] | weights[vertex * 4 + 1] | weights[vertex * 4 + 2] | weights[vertex * 4 + 3]) == 0;

    private static int NearestWeighted(Vector3[] positions, byte[] weights, int first, int end, Vector3 at)
    {
        int best = -1;
        float bestDistance = float.PositiveInfinity;
        for (int v = first; v < end; v++)
        {
            float distance = Vector3.DistanceSquared(positions[v], at);
            if (distance < bestDistance && !IsUnweighted(weights, v))
            {
                bestDistance = distance;
                best = v;
            }
        }
        return best;
    }

    private static Vector3[] RestPositions(IqmJoint[] joints)
    {
        var world = new Matrix4x4[joints.Length];
        var at = new Vector3[joints.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            IqmJoint j = joints[i];
            Matrix4x4 local = Matrix4x4.CreateScale(j.Scale) * Matrix4x4.CreateFromQuaternion(j.Rotate)
                * Matrix4x4.CreateTranslation(j.Translate);
            world[i] = j.Parent >= 0 ? local * world[j.Parent] : local;
            at[i] = world[i].Translation;
        }
        return at;
    }

    private static byte NearestJoint(Vector3[] rest, Vector3 at)
    {
        int best = 0;
        for (int i = 1; i < Math.Min(rest.Length, 256); i++) // the file names bones in one byte
            if (Vector3.DistanceSquared(rest[i], at) < Vector3.DistanceSquared(rest[best], at))
                best = i;
        return (byte)best;
    }
}
