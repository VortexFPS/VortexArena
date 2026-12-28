using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Compiled triangle geometry that no brush or patch in the document explains: terrain, rocks, crates, plants
/// and anything else a mapper placed as a MODEL and q3map2 baked into the level.
///
/// A <c>.bsp</c> keeps such a model only as render triangles. Its brushes are the invisible clip shapes under
/// it, so a document made of brushes and patches alone draws sky where the ground of Warfare's pits should be.
/// The mesh is carried as it was compiled, because there is nothing editable left to recover from it.
///
/// Meshes are scenery only: the clip brushes that q3map2 made for the model still do the colliding.
/// </summary>
public sealed class VmapMesh
{
    /// <summary>Stable identifier, unique within the document's meshes.</summary>
    public int Id { get; set; }

    /// <summary>Shader/texture name.</summary>
    public string Material { get; set; } = string.Empty;

    /// <summary>Q3 surface flags of the shader.</summary>
    public int SurfaceFlags { get; set; }

    /// <summary>Q3 native content flags of the shader.</summary>
    public int ContentFlags { get; set; }

    /// <summary>The inline model the triangles belong to, 0 for the world. Same meaning as on a brush.</summary>
    public int SubmodelIndex { get; set; }

    /// <summary>Vertex positions in Quake units.</summary>
    public List<Vector3> Positions { get; } = new();

    /// <summary>Unit vertex normals, parallel to <see cref="Positions"/>.</summary>
    public List<Vector3> Normals { get; } = new();

    /// <summary>Texture coordinates, parallel to <see cref="Positions"/>.</summary>
    public List<Vector2> Uvs { get; } = new();

    /// <summary>Triangle list, wound clockwise seen from outside like every compiled face.</summary>
    public List<int> Indices { get; } = new();

    /// <summary>True when the buffers agree with each other and every index is in range.</summary>
    public bool IsValid
    {
        get
        {
            if (Positions.Count < 3 || Normals.Count != Positions.Count || Uvs.Count != Positions.Count
                || Indices.Count < 3 || Indices.Count % 3 != 0)
                return false;
            foreach (int i in Indices)
                if ((uint)i >= (uint)Positions.Count)
                    return false;
            return true;
        }
    }

    /// <summary>The box around every vertex; false for a mesh without any.</summary>
    public bool TryGetBounds(out Vector3 min, out Vector3 max)
    {
        min = max = Positions.Count > 0 ? Positions[0] : Vector3.Zero;
        foreach (Vector3 p in Positions)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return Positions.Count > 0;
    }

    /// <summary>Deep copy. Same contract as <see cref="VmapBrush.Clone"/>.</summary>
    public VmapMesh Clone()
    {
        var copy = new VmapMesh
        {
            Id = Id,
            Material = Material,
            SurfaceFlags = SurfaceFlags,
            ContentFlags = ContentFlags,
            SubmodelIndex = SubmodelIndex,
        };
        copy.Positions.AddRange(Positions);
        copy.Normals.AddRange(Normals);
        copy.Uvs.AddRange(Uvs);
        copy.Indices.AddRange(Indices);
        return copy;
    }
}
