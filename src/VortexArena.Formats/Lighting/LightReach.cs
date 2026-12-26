using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>
/// Tells which surfaces of a map a distant light can fall on. A renderer looks up the shadow maps of its sun for every
/// pixel in range, also deep inside a building where the answer is always the same.
/// Doors and lifts do not count as walls, so what is called dark stays dark when they move.
/// </summary>
/// <param name="walls">What stops the light, from <see cref="Walls"/>.</param>
/// <param name="towardLight">From the map to the light.</param>
public sealed class LightReach(IEnumerable<LightTrace.Triangle> walls, Vector3 towardLight)
{
    private const float Spacing = 14, Lift = .75f;
    private readonly LightTrace _walls = new(walls);
    private readonly Vector3 _toward = Vector3.Normalize(towardLight);

    /// <summary>Whether the light falls on any point of these triangles. Stops at the first one it finds.</summary>
    /// <param name="normals">Which way each point faces. Without them both sides of a triangle count.</param>
    public bool Any(IReadOnlyList<Vector3> points, IReadOnlyList<Vector3>? normals, IReadOnlyList<int> indices)
    {
        int count = indices.Count / 3;
        if (count == 0) return false;
        // In strides, so that a large room is looked at from end to end before any part of it is looked at closely.
        int stride = Stride(count);
        for (int n = 0, i = 0; n < count; n++, i = (i + stride) % count)
        {
            int a = indices[3 * i], b = indices[3 * i + 1], c = indices[3 * i + 2];
            if (normals is not null && Math.Max(Vector3.Dot(normals[a], _toward),
                Math.Max(Vector3.Dot(normals[b], _toward), Vector3.Dot(normals[c], _toward))) <= 0) continue;
            if (Falls(points[a], points[b], points[c])) return true;
        }
        return false;
    }

    private bool Falls(Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 u = b - a, v = c - a;
        var normal = Vector3.Cross(u, v);
        float area = normal.Length();
        if (area < 1e-4f) return false;
        // Start on the side the light comes from: triangles wind both ways in the meshes of the game.
        normal /= area;
        float facing = Vector3.Dot(normal, _toward);
        var lift = normal * (facing >= 0 ? Lift : -Lift);
        float longest = MathF.Sqrt(Math.Max(u.LengthSquared(), Math.Max(v.LengthSquared(), (v - u).LengthSquared())));
        int steps = Math.Clamp((int)MathF.Ceiling(longest / Spacing), 1, 256);
        for (int i = 0; i < steps; i++)
        for (int j = 0; j < steps - i; j++)
        {
            var p = a + u * ((i + 1 / 3f) / steps) + v * ((j + 1 / 3f) / steps) + lift;
            if (!_walls.Blocked(p, _toward, 100_000)) return true;
        }
        return false;
    }

    private static int Stride(int count)
    {
        for (int stride = Math.Max(1, (int)(count * .618f)); ; stride++)
            if (Gcd(stride, count) == 1) return stride;
        static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
    }

    /// <summary>The faces nobody sees through and no light passes. Doors and lifts are left out, since they move.</summary>
    public static IEnumerable<LightTrace.Triangle> Walls(VmapDocument doc)
    {
        const int solid = 1, translucent = 0x2000_0000;
        var moving = doc.Brushes.Select(b => b.SubmodelIndex).Concat(doc.Meshes.Select(m => m.SubmodelIndex)).Where(i => i != 0).ToHashSet();
        var carried = doc.Entities.Where(e => e.ClassName is not ("worldspawn" or "func_group")).ToArray();
        var loose = carried.SelectMany(e => e.BrushIds).ToHashSet();
        var brushes = doc.Brushes.ToDictionary(b => b.Id);
        var patches = doc.Patches.ToDictionary(p => p.Id);
        var options = new VmapSurfaceOptions
        {
            PatchSubdivisions = LightTrace.PatchSteps,
            HiddenSubmodels = moving,
            HiddenPatches = carried.SelectMany(e => e.PatchIds).ToHashSet(),
        };
        bool Hides((int Brush, int Face) source)
        {
            int contents = solid;
            if (source.Brush != 0)
            {
                if (loose.Contains(source.Brush) || !brushes.TryGetValue(source.Brush, out var brush)) return false;
                if ((brush.ContentFlags & translucent) != 0) return false;
                contents = brush.Faces[source.Face].ContentFlags | brush.ContentFlags;
            }
            else if (source.Face >= 0 && patches.TryGetValue(source.Face, out var patch)) contents = patch.ContentFlags;
            return (contents & (solid | translucent)) == solid;
        }

        foreach (var s in VmapGeometryBuilder.BuildSurfaces(doc, options, trace: true)
            .Concat(doc.Blocks.Chunks.Keys.SelectMany(c => VmapBlockMesher.MeshChunk(doc.Blocks, c).Surfaces)))
        {
            (int, int) last = (-1, -1);
            bool hides = true;
            for (int i = 0; i < s.Indices.Count; i += 3)
            {
                if (s.Sources.Count > 0 && s.SourceOf(s.Indices[i]) is var source && source != last) hides = Hides(last = source);
                if (hides) yield return new(s.Positions[s.Indices[i]], s.Positions[s.Indices[i + 1]], s.Positions[s.Indices[i + 2]]);
            }
        }
    }
}
