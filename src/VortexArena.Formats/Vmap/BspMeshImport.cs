using System.Numerics;
using VortexArena.Formats.Bsp;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Finds the compiled triangles that <see cref="BspToVmap"/>'s brushes and patches do not reproduce, and hands
/// them over as <see cref="VmapMesh"/>es.
///
/// A <c>.bsp</c> does not say which of its faces came from a brush and which from a model, so the question is
/// asked of the geometry: a triangle is accounted for when it lies ON a drawn side of a brush. What is left is
/// the models q3map2 baked in. A model resting flush on a wall is still kept, because its own faces point
/// elsewhere or sit off the wall's plane.
/// </summary>
internal static class BspMeshImport
{
    /// <summary>Edge of the lookup cells, in Quake units: about one brush wide on a typical map.</summary>
    private const float Cell = 128f;

    /// <summary>How far off a brush side, or outside its brush, a triangle may lie and still belong to it.</summary>
    private const float Reach = 1f;

    /// <summary>Normal agreement for a triangle to lie on a side (about 8 degrees; slivers have poor normals).</summary>
    private const float Along = .99f;

    /// <summary>Every unexplained face of <paramref name="bsp"/>, numbered from 1 in face order.</summary>
    public static List<VmapMesh> Collect(BspData bsp, IReadOnlyList<VmapBrush> brushes)
    {
        var index = new Index(brushes);
        var submodel = new Dictionary<int, int>();
        for (int m = 1; m < bsp.Models.Length; m++)
            for (int i = 0; i < bsp.Models[m].FaceCount; i++)
                submodel[bsp.Models[m].FirstFace + i] = m;

        // Every face is independent, and a large map has a quarter of a million triangles.
        var found = new VmapMesh?[bsp.Faces.Length];
        Parallel.For(0, bsp.Faces.Length, f => found[f] = Loose(bsp, bsp.Faces[f], index));

        var meshes = new List<VmapMesh>();
        for (int f = 0; f < found.Length; f++)
        {
            if (found[f] is not { } mesh)
                continue;
            mesh.Id = meshes.Count + 1;
            mesh.SubmodelIndex = submodel.GetValueOrDefault(f);
            meshes.Add(mesh);
        }
        return meshes;
    }

    private static VmapMesh? Loose(BspData bsp, BspFace face, Index index)
    {
        if (face.Type is not (BspFaceType.Flat or BspFaceType.Mesh)
            || (uint)face.TextureIndex >= (uint)bsp.Textures.Length
            || face.VertexCount < 3 || face.FirstVertex < 0 || face.FirstVertex + face.VertexCount > bsp.Vertices.Length
            || face.IndexCount < 3 || face.FirstIndex < 0 || face.FirstIndex + face.IndexCount > bsp.Triangles.Length)
            return null;
        BspTexture texture = bsp.Textures[face.TextureIndex];
        if ((texture.SurfaceFlags & (VmapGeometryBuilder.SurfaceNoDraw | VmapGeometryBuilder.SurfaceSky)) != 0)
            return null;

        VmapMesh? mesh = null;
        var map = new Dictionary<int, int>();
        for (int t = face.FirstIndex; t + 2 < face.FirstIndex + face.IndexCount; t += 3)
        {
            int ia = bsp.Triangles[t], ib = bsp.Triangles[t + 1], ic = bsp.Triangles[t + 2];
            if ((uint)ia >= (uint)face.VertexCount || (uint)ib >= (uint)face.VertexCount || (uint)ic >= (uint)face.VertexCount)
                continue;
            BspVertex a = bsp.Vertices[face.FirstVertex + ia], b = bsp.Vertices[face.FirstVertex + ib],
                c = bsp.Vertices[face.FirstVertex + ic];
            // Compiled faces wind clockwise seen from outside.
            Vector3 normal = Vector3.Cross(c.Position - a.Position, b.Position - a.Position);
            float twice = normal.Length();
            if (twice < .01f)
                continue;
            if (index.Explains((a.Position + b.Position + c.Position) / 3f, normal / twice, texture.ShaderName,
                    (texture.SurfaceFlags & DecalFlags) != 0))
                continue;

            mesh ??= new VmapMesh
            {
                Material = texture.ShaderName,
                SurfaceFlags = texture.SurfaceFlags,
                ContentFlags = texture.ContentFlags,
            };
            foreach (int local in (ReadOnlySpan<int>)[ia, ib, ic])
            {
                if (!map.TryGetValue(local, out int to))
                {
                    BspVertex v = bsp.Vertices[face.FirstVertex + local];
                    map[local] = to = mesh.Positions.Count;
                    mesh.Positions.Add(v.Position);
                    mesh.Normals.Add(v.Normal.LengthSquared() > .01f ? Vector3.Normalize(v.Normal) : normal / twice);
                    mesh.Uvs.Add(v.TexCoord);
                }
                mesh.Indices.Add(to);
            }
        }
        return mesh;
    }

    /// <summary>SURF_NONSOLID: with a different texture than the wall under it, a decal rather than the wall.</summary>
    private const int DecalFlags = 0x4000;

    /// <summary>The brushes near a point.</summary>
    private sealed class Index
    {
        private readonly Dictionary<(int, int, int), List<VmapBrush>> _cells = new();

        public Index(IReadOnlyList<VmapBrush> brushes)
        {
            foreach (VmapBrush brush in brushes)
            {
                if (!brush.Faces.Exists(static f => (f.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0)
                    || !VmapWinding.TryGetBounds(brush, out Vector3 lo, out Vector3 hi))
                    continue;
                (int x0, int y0, int z0) = At(lo - new Vector3(Reach));
                (int x1, int y1, int z1) = At(hi + new Vector3(Reach));
                for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                {
                    if (!_cells.TryGetValue((x, y, z), out List<VmapBrush>? list))
                        _cells[(x, y, z)] = list = new List<VmapBrush>();
                    list.Add(brush);
                }
            }
        }

        public bool Explains(Vector3 at, Vector3 normal, string material, bool decal)
        {
            if (!_cells.TryGetValue(At(at), out List<VmapBrush>? near))
                return false;
            foreach (VmapBrush brush in near)
            {
                VmapFace? on = null;
                bool inside = true;
                foreach (VmapFace f in brush.Faces)
                {
                    float off = Vector3.Dot(f.Plane.Normal, at) - f.Plane.Dist;
                    if (off > Reach)
                    {
                        inside = false;
                        break;
                    }
                    if (off > -Reach && Vector3.Dot(f.Plane.Normal, normal) > Along
                        && (f.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0
                        && (!decal || f.Material.Equals(material, StringComparison.OrdinalIgnoreCase)))
                        on = f;
                }
                if (inside && on is not null)
                    return true;
            }
            return false;
        }

        private static (int, int, int) At(Vector3 p) =>
            ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));
    }
}
