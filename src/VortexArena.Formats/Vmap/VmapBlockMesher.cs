using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Meshed render output for a single 16x16x16 <see cref="VmapBlockChunk"/> (backlog K2 &amp; K3).
/// Vertices, normals, UVs, and clockwise-from-outside Q3/Godot triangle indices are grouped per material
/// inside <see cref="Surfaces"/> using the exact <see cref="VmapSurface"/> contract consumed by the host.
/// </summary>
public sealed class VmapBlockChunkMesh
{
    public VmapBlockChunkMesh(
        ChunkCoord coord,
        IReadOnlyList<VmapSurface> surfaces,
        int fullBlockQuadCount)
    {
        Coord = coord;
        Surfaces = surfaces;
        FullBlockQuadCount = fullBlockQuadCount;

        int verts = 0, tris = 0;
        for (int i = 0; i < surfaces.Count; i++)
        {
            verts += surfaces[i].VertexCount;
            tris += surfaces[i].TriangleCount;
        }
        TotalVertices = verts;
        TotalTriangles = tris;
    }

    public ChunkCoord Coord { get; }
    public IReadOnlyList<VmapSurface> Surfaces { get; }
    public int FullBlockQuadCount { get; }
    public int TotalVertices { get; }
    public int TotalTriangles { get; }
    public bool IsEmpty => TotalTriangles == 0;
}

/// <summary>
/// Greedy 2D chunk mesher for full <see cref="BlockShape.Block"/> cells plus exact shape mesher for
/// <see cref="BlockShape.Slab"/>, <see cref="BlockShape.Ramp"/>, <see cref="BlockShape.Stairs"/>,
/// <see cref="BlockShape.Pillar"/>, and <see cref="BlockShape.Arch"/> across all 4 rotations (backlog K2 &amp; K3).
///
/// Full-block faces are culled against opaque full-block neighbours — INCLUDING across chunk borders — and
/// merged per slice and material into minimal rectangular quads with world-unit axial UVs so adjacent blocks
/// tile seamlessly without seams or stretching.
/// </summary>
public static class VmapBlockMesher
{
    /// <summary>World repeats per Quake unit for block texture projection (1 repeat per 64u, matching brushes).</summary>
    public const float DefaultRepeatsPerUnit = 1f / 64f;

    /// <summary>
    /// Mesh a single 16x16x16 chunk in <paramref name="layer"/>. Returns an empty mesh when the chunk does not
    /// exist or contains no visible faces.
    /// </summary>
    public static VmapBlockChunkMesh MeshChunk(VmapBlockLayer layer, ChunkCoord chunkCoord)
    {
        ArgumentNullException.ThrowIfNull(layer);

        if (!layer.TryGetChunk(chunkCoord, out VmapBlockChunk? chunk) || chunk.IsEmpty)
            return new VmapBlockChunkMesh(chunkCoord, Array.Empty<VmapSurface>(), 0);

        int blockSize = layer.BlockSize;
        BlockCoord chunkBase = chunkCoord.MinBlock;

        // Precompute per-palette opacity flags and canonical material keys once for the chunk.
        int paletteCount = layer.Palette.Count;
        bool[] isTranslucent = new bool[paletteCount];
        string[] surfaceMaterials = new string[paletteCount];
        for (int i = 1; i < paletteCount; i++)
        {
            string raw = layer.Palette[i];
            BlockMaterialDef def = BlockMaterialCatalog.Resolve(raw);
            isTranslucent[i] = def.IsTranslucent;
            // Preserve the palette's semantic id (or raw texture path) as Surface.Material so
            // EditorBlockWorld resolves both shipped textures and semantic preview tints/flags cleanly.
            surfaceMaterials[i] = raw;
        }

        var builders = new Dictionary<string, SurfaceBuilder>(StringComparer.OrdinalIgnoreCase);
        int fullBlockQuadCount = 0;

        // ---- Pass 1: 2D greedy quad meshing for full Block cells across all 6 face directions ----
        // Directions: 0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z
        ushort[] mask = new ushort[VmapBlockLayer.ChunkSize * VmapBlockLayer.ChunkSize];

        for (int dir = 0; dir < 6; dir++)
        {
            int axis = dir >> 1;              // 0=X, 1=Y, 2=Z
            int sign = (dir & 1) == 0 ? 1 : -1;
            int uAxis = axis == 0 ? 1 : 0;    // X->Y, Y->X, Z->X
            int vAxis = axis == 2 ? 1 : 2;    // X->Z, Y->Z, Z->Y

            Vector3 normal = axis switch
            {
                0 => new Vector3(sign, 0f, 0f),
                1 => new Vector3(0f, sign, 0f),
                _ => new Vector3(0f, 0f, sign),
            };
            VmapTexProjection proj = VmapTexProjection.AxialFor(normal, DefaultRepeatsPerUnit);

            for (int s = 0; s < VmapBlockLayer.ChunkSize; s++)
            {
                bool anyVisible = false;
                Array.Clear(mask);

                for (int v = 0; v < VmapBlockLayer.ChunkSize; v++)
                for (int u = 0; u < VmapBlockLayer.ChunkSize; u++)
                {
                    int lx = axis == 0 ? s : (uAxis == 0 ? u : v);
                    int ly = axis == 1 ? s : (uAxis == 1 ? u : v);
                    int lz = axis == 2 ? s : (uAxis == 2 ? u : v);

                    BlockCell cell = chunk.GetLocal(lx, ly, lz);
                    if (!cell.IsFullBlock)
                        continue;

                    int gx = chunkBase.X + lx;
                    int gy = chunkBase.Y + ly;
                    int gz = chunkBase.Z + lz;
                    int nx = gx + (axis == 0 ? sign : 0);
                    int ny = gy + (axis == 1 ? sign : 0);
                    int nz = gz + (axis == 2 ? sign : 0);

                    BlockCell neighbor = layer.GetCell(nx, ny, nz);
                    if (IsFaceCulledByNeighbor(cell, neighbor, isTranslucent))
                        continue;

                    mask[v * VmapBlockLayer.ChunkSize + u] = cell.MaterialIndex;
                    anyVisible = true;
                }

                if (!anyVisible)
                    continue;

                // Greedy 2D rectangle merge over mask[v, u]
                for (int v = 0; v < VmapBlockLayer.ChunkSize; v++)
                {
                    int u = 0;
                    while (u < VmapBlockLayer.ChunkSize)
                    {
                        ushort matIdx = mask[v * VmapBlockLayer.ChunkSize + u];
                        if (matIdx == 0)
                        {
                            u++;
                            continue;
                        }

                        // Expand width along +u
                        int w = 1;
                        while (u + w < VmapBlockLayer.ChunkSize && mask[v * VmapBlockLayer.ChunkSize + u + w] == matIdx)
                            w++;

                        // Expand height along +v
                        int h = 1;
                        while (v + h < VmapBlockLayer.ChunkSize)
                        {
                            bool rowMatches = true;
                            int rowBase = (v + h) * VmapBlockLayer.ChunkSize + u;
                            for (int k = 0; k < w; k++)
                            {
                                if (mask[rowBase + k] != matIdx)
                                {
                                    rowMatches = false;
                                    break;
                                }
                            }
                            if (!rowMatches)
                                break;
                            h++;
                        }

                        // Clear consumed rectangle
                        for (int dv = 0; dv < h; dv++)
                        {
                            int rowBase = (v + dv) * VmapBlockLayer.ChunkSize + u;
                            for (int du = 0; du < w; du++)
                                mask[rowBase + du] = 0;
                        }

                        // Emit ONE quad spanning [u..u+w] x [v..v+h] on plane s + (sign > 0 ? 1 : 0)
                        float planeCoord = (s + (sign > 0 ? 1 : 0)) * (float)blockSize;
                        float u0 = u * (float)blockSize;
                        float u1 = (u + w) * (float)blockSize;
                        float v0 = v * (float)blockSize;
                        float v1 = (v + h) * (float)blockSize;

                        Vector3 baseOrigin = new(
                            chunkBase.X * (float)blockSize,
                            chunkBase.Y * (float)blockSize,
                            chunkBase.Z * (float)blockSize);

                        Vector3 p00 = baseOrigin + ComposeAxis(axis, uAxis, vAxis, planeCoord, u0, v0);
                        Vector3 p10 = baseOrigin + ComposeAxis(axis, uAxis, vAxis, planeCoord, u1, v0);
                        Vector3 p11 = baseOrigin + ComposeAxis(axis, uAxis, vAxis, planeCoord, u1, v1);
                        Vector3 p01 = baseOrigin + ComposeAxis(axis, uAxis, vAxis, planeCoord, u0, v1);

                        SurfaceBuilder sb = GetBuilder(builders, surfaceMaterials[matIdx]);
                        EmitQuad(sb, p00, p10, p11, p01, normal, proj);
                        fullBlockQuadCount++;

                        u += w;
                    }
                }
            }
        }

        // ---- Pass 2: Non-full architectural shapes (Slab, Ramp, Stairs, Pillar, Arch) ----
        var solids = new List<BlockConvexSolid>(6);
        ReadOnlySpan<BlockCell> cells = chunk.Cells;
        for (int i = 0; i < cells.Length; i++)
        {
            BlockCell cell = cells[i];
            if (cell.IsEmpty || cell.Shape == BlockShape.Block)
                continue;

            VmapBlockChunk.FromLinearIndex(i, out int lx, out int ly, out int lz);
            var coord = new BlockCoord(chunkBase.X + lx, chunkBase.Y + ly, chunkBase.Z + lz);

            solids.Clear();
            VmapBlockShapeGeometry.BuildSolids(coord, cell, blockSize, solids);
            if (solids.Count == 0)
                continue;

            SurfaceBuilder sb = GetBuilder(builders, surfaceMaterials[cell.MaterialIndex]);

            // For multi-part shapes, cull any face strictly flush against an adjacent opaque full block
            // on the outer boundary of the cell (cheap 6-face check) while keeping all interior/sloped faces crisp.
            Vector3 cellMin = layer.CellToWorldMin(coord);
            Vector3 cellMax = layer.CellToWorldMax(coord);

            for (int sIdx = 0; sIdx < solids.Count; sIdx++)
            {
                BlockConvexSolid solid = solids[sIdx];
                for (int fIdx = 0; fIdx < solid.Faces.Length; fIdx++)
                {
                    BlockConvexFace face = solid.Faces[fIdx];
                    if (face.Vertices.Length < 3)
                        continue;

                    if (IsBoundaryFaceOccluded(layer, coord, cell, cellMin, cellMax, face, isTranslucent))
                        continue;

                    VmapTexProjection proj = VmapTexProjection.AxialFor(face.Normal, DefaultRepeatsPerUnit);
                    EmitConvexPolygon(sb, face.Vertices, face.Normal, proj);
                }
            }
        }

        // Deterministic surface ordering by material name.
        var result = new List<VmapSurface>(builders.Count);
        foreach (string key in builders.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            SurfaceBuilder sb = builders[key];
            if (sb.Indices.Count > 0)
                result.Add(sb.ToSurface());
        }

        return new VmapBlockChunkMesh(chunkCoord, result, fullBlockQuadCount);
    }

    private static bool IsFaceCulledByNeighbor(BlockCell cell, BlockCell neighbor, bool[] isTranslucent)
    {
        if (!neighbor.IsFullBlock)
            return false;

        bool neighborTrans = neighbor.MaterialIndex < isTranslucent.Length && isTranslucent[neighbor.MaterialIndex];
        if (!neighborTrans)
            return true; // Opaque full block hides any full-block face behind it.

        bool selfTrans = cell.MaterialIndex < isTranslucent.Length && isTranslucent[cell.MaterialIndex];
        return selfTrans && cell.MaterialIndex == neighbor.MaterialIndex;
    }

    private static bool IsBoundaryFaceOccluded(
        VmapBlockLayer layer,
        BlockCoord coord,
        BlockCell cell,
        Vector3 cellMin,
        Vector3 cellMax,
        BlockConvexFace face,
        bool[] isTranslucent)
    {
        const float eps = 1e-3f;
        Vector3 n = face.Normal;

        // Only axis-aligned faces sitting strictly on one of the 6 outer planes of the cell can be occluded
        // by a neighbouring full block.
        int dx = 0, dy = 0, dz = 0;
        if (n.X > 0.999f && MathF.Abs(face.Dist - cellMax.X) < eps) dx = 1;
        else if (n.X < -0.999f && MathF.Abs(face.Dist + cellMin.X) < eps) dx = -1;
        else if (n.Y > 0.999f && MathF.Abs(face.Dist - cellMax.Y) < eps) dy = 1;
        else if (n.Y < -0.999f && MathF.Abs(face.Dist + cellMin.Y) < eps) dy = -1;
        else if (n.Z > 0.999f && MathF.Abs(face.Dist - cellMax.Z) < eps) dz = 1;
        else if (n.Z < -0.999f && MathF.Abs(face.Dist + cellMin.Z) < eps) dz = -1;
        else return false;

        BlockCell neighbor = layer.GetCell(coord.X + dx, coord.Y + dy, coord.Z + dz);
        return IsFaceCulledByNeighbor(cell, neighbor, isTranslucent);
    }

    private static Vector3 ComposeAxis(int axis, int uAxis, int vAxis, float s, float u, float v)
    {
        float x = 0f, y = 0f, z = 0f;
        if (axis == 0) x = s; else if (axis == 1) y = s; else z = s;
        if (uAxis == 0) x = u; else if (uAxis == 1) y = u; else z = u;
        if (vAxis == 0) x = v; else if (vAxis == 1) y = v; else z = v;
        return new Vector3(x, y, z);
    }

    /// <summary>
    /// Emit one quad as two triangles in Q3/Godot CLOCKWISE-from-outside winding order (matching
    /// <see cref="VmapGeometryBuilder"/>: <c>Dot(Cross(p1 - p0, p2 - p0), normal) &lt; 0</c>).
    /// </summary>
    private static void EmitQuad(
        SurfaceBuilder sb,
        Vector3 p00, Vector3 p10, Vector3 p11, Vector3 p01,
        Vector3 normal,
        VmapTexProjection proj)
    {
        int baseIdx = sb.Positions.Count;
        sb.Positions.Add(p00);
        sb.Positions.Add(p10);
        sb.Positions.Add(p11);
        sb.Positions.Add(p01);

        sb.Normals.Add(normal);
        sb.Normals.Add(normal);
        sb.Normals.Add(normal);
        sb.Normals.Add(normal);

        sb.Uvs.Add(proj.Evaluate(p00));
        sb.Uvs.Add(proj.Evaluate(p10));
        sb.Uvs.Add(proj.Evaluate(p11));
        sb.Uvs.Add(proj.Evaluate(p01));

        // Verify natural orientation and emit strictly clockwise seen from +normal (Godot front-face order).
        float orient = Vector3.Dot(Vector3.Cross(p10 - p00, p11 - p00), normal);
        if (orient > 0f)
        {
            // (p00, p10, p11, p01) is CCW from +normal -> reverse to CW: (0, 2, 1) and (0, 3, 2).
            sb.Indices.Add(baseIdx + 0);
            sb.Indices.Add(baseIdx + 2);
            sb.Indices.Add(baseIdx + 1);

            sb.Indices.Add(baseIdx + 0);
            sb.Indices.Add(baseIdx + 3);
            sb.Indices.Add(baseIdx + 2);
        }
        else
        {
            // Already CW from +normal -> emit (0, 1, 2) and (0, 2, 3).
            sb.Indices.Add(baseIdx + 0);
            sb.Indices.Add(baseIdx + 1);
            sb.Indices.Add(baseIdx + 2);

            sb.Indices.Add(baseIdx + 0);
            sb.Indices.Add(baseIdx + 2);
            sb.Indices.Add(baseIdx + 3);
        }
    }

    /// <summary>
    /// Fan-triangulate a convex polygon (ordered CCW from outside) into Q3/Godot CLOCKWISE triangles.
    /// </summary>
    private static void EmitConvexPolygon(
        SurfaceBuilder sb,
        Vector3[] vertices,
        Vector3 normal,
        VmapTexProjection proj)
    {
        int count = vertices.Length;
        int baseIdx = sb.Positions.Count;
        for (int i = 0; i < count; i++)
        {
            Vector3 p = vertices[i];
            sb.Positions.Add(p);
            sb.Normals.Add(normal);
            sb.Uvs.Add(proj.Evaluate(p));
        }

        // Check orientation of first non-degenerate triangle to guarantee clockwise winding from +normal.
        float orient = Vector3.Dot(Vector3.Cross(vertices[1] - vertices[0], vertices[2] - vertices[0]), normal);
        bool reverse = orient > 0f;

        for (int i = 1; i + 1 < count; i++)
        {
            if (reverse)
            {
                sb.Indices.Add(baseIdx);
                sb.Indices.Add(baseIdx + i + 1);
                sb.Indices.Add(baseIdx + i);
            }
            else
            {
                sb.Indices.Add(baseIdx);
                sb.Indices.Add(baseIdx + i);
                sb.Indices.Add(baseIdx + i + 1);
            }
        }
    }

    private static SurfaceBuilder GetBuilder(Dictionary<string, SurfaceBuilder> map, string material)
    {
        if (!map.TryGetValue(material, out SurfaceBuilder? sb))
        {
            sb = new SurfaceBuilder(material);
            map[material] = sb;
        }
        return sb;
    }

    private sealed class SurfaceBuilder
    {
        public SurfaceBuilder(string material) => Material = material;
        public string Material { get; }
        public List<Vector3> Positions { get; } = new();
        public List<Vector3> Normals { get; } = new();
        public List<Vector2> Uvs { get; } = new();
        public List<int> Indices { get; } = new();

        public VmapSurface ToSurface()
        {
            var s = new VmapSurface { Material = Material };
            s.Positions.AddRange(Positions);
            s.Normals.AddRange(Normals);
            s.Uvs.AddRange(Uvs);
            s.Indices.AddRange(Indices);
            return s;
        }
    }
}
