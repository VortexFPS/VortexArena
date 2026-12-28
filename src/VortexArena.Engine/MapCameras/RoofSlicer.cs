using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Formats.Bsp;

namespace VortexArena.Engine.MapCameras;

/// <summary>
/// A copy of a map without its roofs, for the picture from above. A flat cut at one height would either leave the
/// ceilings of the lower rooms or take away the upper ones, so every place is cut at its own height: above the highest
/// floor players reach there.
/// </summary>
public static class RoofSlicer
{
    public static BspData Slice(BspData bsp, PlayableSpace floor)
    {
        var faces = (BspFace[])bsp.Faces.Clone();
        // Faces may share a range of indices, so the shortened lists go behind the old ones instead of over them.
        var indices = new List<int>(bsp.Triangles);
        var kept = new List<int>();
        for (int i = 0; i < faces.Length; i++)
        {
            BspFace face = faces[i];
            if (face.Type == BspFaceType.Patch)
            {
                if (face.FirstVertex >= 0 && face.FirstVertex + face.VertexCount <= bsp.Vertices.Length && IsRoof(face)) Drop(i);
                continue;
            }
            if (face.Type is not (BspFaceType.Flat or BspFaceType.Mesh) || face.IndexCount <= 0
                || face.FirstIndex < 0 || face.FirstIndex + face.IndexCount > bsp.Triangles.Length)
                continue;

            kept.Clear();
            for (int t = face.FirstIndex; t + 2 < face.FirstIndex + face.IndexCount; t += 3)
            {
                Vector3 a = Corner(face, t), b = Corner(face, t + 1), c = Corner(face, t + 2);
                if (!Above(floor, (a + b + c) / 3f, MathF.Min(a.Z, MathF.Min(b.Z, c.Z))))
                    kept.AddRange([bsp.Triangles[t], bsp.Triangles[t + 1], bsp.Triangles[t + 2]]);
            }
            if (kept.Count == 0) Drop(i);
            else if (kept.Count < face.IndexCount)
            {
                faces[i] = face with { FirstIndex = indices.Count, IndexCount = kept.Count };
                indices.AddRange(kept);
            }
        }
        return bsp.WithFaces(faces, indices.ToArray());

        // The face stays in the list, since the map's parts name their faces by number.
        void Drop(int i) => faces[i] = faces[i] with { Type = BspFaceType.Flare, IndexCount = 0 };

        Vector3 Corner(BspFace face, int index) =>
            bsp.Vertices[Math.Clamp(face.FirstVertex + bsp.Triangles[index], 0, bsp.Vertices.Length - 1)].Position;

        bool IsRoof(BspFace patch)
        {
            Vector3 sum = Vector3.Zero;
            float low = float.MaxValue;
            for (int v = 0; v < patch.VertexCount; v++)
            {
                Vector3 p = bsp.Vertices[patch.FirstVertex + v].Position;
                sum += p;
                low = MathF.Min(low, p.Z);
            }
            return patch.VertexCount > 0 && Above(floor, sum / patch.VertexCount, low);
        }
    }

    private static bool Above(PlayableSpace floor, Vector3 middle, float low)
    {
        float roof = floor.RoofAbove(middle.X, middle.Y);
        return float.IsPositiveInfinity(roof) ? middle.Z > floor.Maxs.Z : low > roof;
    }
}
