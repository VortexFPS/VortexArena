using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Decides which <see cref="VmapMesh"/>es belong to a set of brushes, so that a model follows them when they are
/// copied, moved, turned, scaled or deleted.
///
/// A mesh cannot be selected: it is drawn scenery, and what a mapper grabs is the clip shape around it, the floor it
/// stands on or the wall it hangs from. A compiled map does not record the pairing, so it is read from the geometry.
/// Every peer of a shared edit holds the same document and comes to the same answer, which is why no op names its
/// meshes.
/// </summary>
public static class VmapMeshCarry
{
    /// <summary>How far outside a brush a model that stands on it or in it may be, in Quake units.</summary>
    private const float Reach = 4f;

    /// <summary>
    /// The meshes that go where <paramref name="brushIds"/> go. For the world that is a mesh that touches one of the
    /// brushes and fits in the box around them all: a rock in its clip shape, the plants of a room that was selected
    /// with its walls. For a door or another brush entity it is a mesh of the same inline model within the box around
    /// the listed brushes of that entity.
    /// </summary>
    public static List<VmapMesh> CarriedBy(VmapDocument doc, IReadOnlyCollection<int> brushIds)
        => Sort(doc, brushIds, out _);

    /// <summary>
    /// How many meshes lie at or among <paramref name="brushIds"/> without going along. Copying leaves these behind,
    /// so the editor can say so.
    /// </summary>
    public static int LeftBehind(VmapDocument doc, IReadOnlyCollection<int> brushIds)
    {
        Sort(doc, brushIds, out int left);
        return left;
    }

    private static List<VmapMesh> Sort(VmapDocument doc, IReadOnlyCollection<int> brushIds, out int left)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(brushIds);
        left = 0;
        var found = new List<VmapMesh>();
        if (doc.Meshes.Count == 0 || brushIds.Count == 0)
            return found;

        var ids = brushIds as IReadOnlySet<int> ?? new HashSet<int>(brushIds);
        var parts = new Dictionary<int, (List<(VmapBrush Brush, Vector3 Lo, Vector3 Hi)> Brushes, Vector3 Lo, Vector3 Hi)>();
        var reach = new Vector3(Reach);
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (!ids.Contains(brush.Id) || !VmapWinding.TryGetBounds(brush, out Vector3 lo, out Vector3 hi))
                continue;
            lo -= reach;
            hi += reach;
            var part = parts.TryGetValue(brush.SubmodelIndex, out var known) ? known : ([], lo, hi);
            part.Brushes.Add((brush, lo, hi));
            parts[brush.SubmodelIndex] = (part.Brushes, Vector3.Min(part.Lo, lo), Vector3.Max(part.Hi, hi));
        }

        foreach (VmapMesh mesh in doc.Meshes)
        {
            if (!parts.TryGetValue(mesh.SubmodelIndex, out var part) || !mesh.TryGetBounds(out Vector3 lo, out Vector3 hi)
                || !Overlap(lo, hi, part.Lo, part.Hi))
                continue;
            bool inside = Vector3.Max(hi, part.Hi) == part.Hi && Vector3.Min(lo, part.Lo) == part.Lo;
            // A door is one thing. In the world a box also holds what only happens to be between two brushes.
            bool touches = mesh.SubmodelIndex != 0
                || part.Brushes.Exists(b => Overlap(lo, hi, b.Lo, b.Hi) && mesh.Positions.Exists(p => At(b.Brush, p)));
            if (inside && touches)
                found.Add(mesh);
            else if (inside || touches)
                left++;
        }
        return found;
    }

    /// <summary>
    /// Moves every vertex with <paramref name="point"/> and every normal with <paramref name="normal"/>. The caller
    /// asks <see cref="CarriedBy"/> BEFORE it moves the brushes.
    /// </summary>
    internal static void Transform(List<VmapMesh> meshes, Func<Vector3, Vector3> point, Func<Vector3, Vector3>? normal = null)
    {
        foreach (VmapMesh mesh in meshes)
        {
            for (int i = 0; i < mesh.Positions.Count; i++)
                mesh.Positions[i] = point(mesh.Positions[i]);
            if (normal is null)
                continue;
            for (int i = 0; i < mesh.Normals.Count; i++)
                if (normal(mesh.Normals[i]) is var n && n.LengthSquared() > 1e-12f)
                    mesh.Normals[i] = Vector3.Normalize(n);
        }
    }

    private static bool At(VmapBrush brush, Vector3 p)
        => brush.Faces.TrueForAll(f => Vector3.Dot(f.Plane.Normal, p) - f.Plane.Dist <= Reach);

    private static bool Overlap(Vector3 lo, Vector3 hi, Vector3 otherLo, Vector3 otherHi)
        => lo.X <= otherHi.X && lo.Y <= otherHi.Y && lo.Z <= otherHi.Z
           && hi.X >= otherLo.X && hi.Y >= otherLo.Y && hi.Z >= otherLo.Z;
}
