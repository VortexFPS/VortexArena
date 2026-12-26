using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    internal static Vector3 ChordNormal(Vector3 a, Vector3 b) =>
        Vector3.Normalize(Vector3.Cross(b - a, Vector3.UnitZ));

    /// <summary>
    /// The lowest or highest edge of a curved wall, sampled at the skin's stations with the visible side on the left of
    /// the normal, and the height the wall stays plumb from there. Null when the edge is not level or the wall leans.
    /// </summary>
    internal static Vector3[]? RoundEdge(VmapPatch patch, InterpretedSurfaceRun run, bool head, out float plumb)
    {
        const float Need = 20, Lean = .9f;
        plumb = 0;
        if (run.Height < 24 || patch.Width < 3 || patch.Height < 3) return null;
        Vector3[]? best = null;
        float bestZ = 0;
        foreach (bool across in new[] { true, false })
        foreach (int side in new[] { 0, 1 })
        {
            Vector3 At(float t, float up)
            {
                float v = side == 0 ? up : 1 - up;
                return across ? DecorMaskFrame.SamplePatch(patch, t, v).Position : DecorMaskFrame.SamplePatch(patch, v, t).Position;
            }
            int steps = (across ? patch.Width : patch.Height) / 2 * VmapGeometryBuilder.DefaultPatchSubdivisions;
            var path = new Vector3[steps + 1];
            for (int i = 0; i <= steps; i++) path[i] = At(i / (float)steps, 0);
            if (path.Max(p => p.Z) - path.Min(p => p.Z) > .5f || Vector3.DistanceSquared(path[0], path[^1]) < 16) continue;
            float z = path[0].Z;
            if (best != null && (head ? z <= bestZ : z >= bestZ)) continue;
            // Follow the wall away from the edge at several stations until it leaves the vertical.
            float height = float.MaxValue;
            for (int i = 0; i <= steps; i += Math.Max(1, steps / 6))
            {
                float rise = 0;
                for (int k = 1; k <= 32; k++)
                {
                    var q = At(i / (float)steps, k / 32f);
                    float dz = head ? path[i].Z - q.Z : q.Z - path[i].Z;
                    if (dz < rise - .1f || Vector2.Distance(new(q.X, q.Y), new(path[i].X, path[i].Y)) > Lean) break;
                    rise = dz;
                }
                height = Math.Min(height, rise);
            }
            if (height < Need) continue;
            (best, bestZ, plumb) = (path, z, height);
        }
        if (best == null) return null;
        for (int i = 0; i < best.Length; i++) best[i].Z = bestZ;
        var facing = Vector3.Zero;
        for (int i = 1; i < best.Length; i++)
            if (Vector3.DistanceSquared(best[i - 1], best[i]) > .01f) facing += ChordNormal(best[i - 1], best[i]);
        if (Vector3.Dot(facing, run.Normal) < 0) Array.Reverse(best);
        return best;
    }
}
