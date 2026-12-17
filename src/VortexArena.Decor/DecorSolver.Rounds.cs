using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    private static Vector3 ChordNormal(Vector3 a, Vector3 b) =>
        Vector3.Normalize(Vector3.Cross(b - a, Vector3.UnitZ));

    // Only vertical extrusions have a constant section at every height. Reject warped
    // columns, sloping tops and folds in the control net. Sample at the skin's stations.
    private static Vector3[]? VerticalRound(VmapPatch patch, InterpretedSurfaceRun run, bool head)
    {
        if (run.Height < 12 || MathF.Abs(run.Normal.Z) > .001f) return null;
        bool horizontal = MathF.Abs(patch.Controls[0].Z - patch.Controls[patch.Width - 1].Z) < .01f;
        int count = horizontal ? patch.Width : patch.Height;
        int rows = horizontal ? patch.Height : patch.Width;
        Vector3 At(int i, int j) => patch.Controls[horizontal ? j * patch.Width + i : i * patch.Width + j];
        float dz = At(0, rows - 1).Z - At(0, 0).Z;
        if (MathF.Abs(MathF.Abs(dz) - run.Height) > .01f) return null;
        for (int j = 0; j < rows; j++)
        {
            float z = At(0, j).Z;
            if (j > 0 && (z - At(0, j - 1).Z) * dz < 0) return null;
            for (int i = 0; i < count; i++)
                if (Vector3.DistanceSquared(At(i, j), At(i, 0) with { Z = z }) > .0001f) return null;
        }
        int steps = count / 2 * VmapGeometryBuilder.DefaultPatchSubdivisions;
        var path = new Vector3[steps + 1];
        float side = head == (dz > 0) ? 1 : 0;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            path[i] = horizontal ? DecorMaskFrame.SamplePatch(patch, t, side).Position
                : DecorMaskFrame.SamplePatch(patch, side, t).Position;
        }
        if (Vector3.DistanceSquared(path[0], path[^1]) < 16) return null;
        if (Vector3.Dot(ChordNormal(path[0], path[^1]), run.Normal) < 0) Array.Reverse(path);
        return path;
    }

    private static bool CanWrap(Vector3[] path, WallStrip left, WallStrip right,
        IReadOnlyList<InterpretedFeature> doors)
    {
        var previous = left.Normal;
        float length = Vector3.Distance(left.A, left.B);
        for (int i = 1; i <= path.Length; i++)
        {
            bool last = i == path.Length;
            var a = path[i - 1];
            var b = last ? right.B : path[i];
            float span = last ? Vector3.Distance(right.A, right.B) : Vector3.Distance(a, b);
            if (span < 1) return false;
            var n = last ? right.Normal : ChordNormal(a, b);
            // Gently turning connectors only. A hairpin can invert a sweep.
            if (Vector3.Dot(previous, n) < .88f || Vector3.Dot(n, ChordNormal(path[0], path[^1])) < .3f ||
                (Vector3.DistanceSquared(previous, n) > .0002f &&
                DecorWallLayout.Miter(previous, n, left.Relief, Math.Min(length, span)) == previous)) return false;
            if (last) break;
            var cuts = ClipPolylineAroundDoorways(a, b, n, left.Relief, left.Height, doors);
            if (cuts.Count != 1 || Vector3.Distance(cuts[0].A, cuts[0].B) < span - .01f) return false;
            previous = n;
            length = span;
        }
        return true;
    }
}
