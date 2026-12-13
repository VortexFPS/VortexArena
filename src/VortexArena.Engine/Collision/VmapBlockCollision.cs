using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Engine.Collision;

/// <summary>
/// Builds exact engine <see cref="Brush"/> collision volumes from a <see cref="VmapBlockLayer"/>
/// per 16x16x16 chunk (backlog K2 &amp; K3).
///
/// Full <see cref="BlockShape.Block"/> cells are 3D greedy-merged per chunk and material into minimal
/// axis-aligned <see cref="Brush.FromBox"/> volumes (<see cref="Brush.IsAabb"/> = true for the fastest SAT
/// path). Non-full architectural shapes (<see cref="BlockShape.Slab"/>, <see cref="BlockShape.Ramp"/>,
/// <see cref="BlockShape.Stairs"/>, <see cref="BlockShape.Pillar"/>, <see cref="BlockShape.Arch"/>) reuse
/// <see cref="VmapBlockShapeGeometry"/> so physics collision matches rendered geometry identically.
/// </summary>
public static class VmapBlockCollision
{
    /// <summary>
    /// Build minimal convex collision brushes for a single 16x16x16 chunk in <paramref name="layer"/>.
    /// Returns an empty list when the chunk does not exist or is empty.
    /// </summary>
    public static List<Brush> BuildChunkBrushes(VmapBlockLayer layer, ChunkCoord chunkCoord)
    {
        ArgumentNullException.ThrowIfNull(layer);

        if (!layer.TryGetChunk(chunkCoord, out VmapBlockChunk? chunk) || chunk.IsEmpty)
            return new List<Brush>(0);

        int blockSize = layer.BlockSize;
        BlockCoord chunkBase = chunkCoord.MinBlock;
        var result = new List<Brush>(16);

        // Precompute per-palette contents & resolved texture once for this chunk.
        int paletteCount = layer.Palette.Count;
        var contentsByMat = new int[paletteCount];
        var texByMat = new string?[paletteCount];
        for (int i = 1; i < paletteCount; i++)
        {
            string raw = layer.Palette[i];
            BlockMaterialDef def = BlockMaterialCatalog.Resolve(raw);
            contentsByMat[i] = ResolveSuperContents(def);
            texByMat[i] = string.IsNullOrEmpty(def.TextureName) ? null : def.TextureName;
        }

        // ---- Pass 1: 3D greedy box merging for full Block cells inside this chunk ----
        ReadOnlySpan<BlockCell> cells = chunk.Cells;
        Span<bool> visited = stackalloc bool[VmapBlockChunk.CellCount];
        visited.Clear();

        for (int lz = 0; lz < VmapBlockLayer.ChunkSize; lz++)
        for (int ly = 0; ly < VmapBlockLayer.ChunkSize; ly++)
        for (int lx = 0; lx < VmapBlockLayer.ChunkSize; lx++)
        {
            int idx = VmapBlockChunk.LinearIndex(lx, ly, lz);
            if (visited[idx])
                continue;

            BlockCell start = cells[idx];
            if (!start.IsFullBlock)
                continue;

            ushort mat = start.MaterialIndex;
            int contents = mat < contentsByMat.Length ? contentsByMat[mat] : SuperContents.Solid | SuperContents.Opaque;
            string? texture = mat < texByMat.Length ? texByMat[mat] : null;

            // Expand along +X
            int wx = 1;
            while (lx + wx < VmapBlockLayer.ChunkSize)
            {
                int nIdx = VmapBlockChunk.LinearIndex(lx + wx, ly, lz);
                if (visited[nIdx] || !cells[nIdx].IsFullBlock || cells[nIdx].MaterialIndex != mat)
                    break;
                wx++;
            }

            // Expand along +Y
            int wy = 1;
            while (ly + wy < VmapBlockLayer.ChunkSize)
            {
                bool rowOk = true;
                for (int dx = 0; dx < wx; dx++)
                {
                    int nIdx = VmapBlockChunk.LinearIndex(lx + dx, ly + wy, lz);
                    if (visited[nIdx] || !cells[nIdx].IsFullBlock || cells[nIdx].MaterialIndex != mat)
                    {
                        rowOk = false;
                        break;
                    }
                }
                if (!rowOk)
                    break;
                wy++;
            }

            // Expand along +Z
            int wz = 1;
            while (lz + wz < VmapBlockLayer.ChunkSize)
            {
                bool sliceOk = true;
                for (int dy = 0; dy < wy && sliceOk; dy++)
                for (int dx = 0; dx < wx; dx++)
                {
                    int nIdx = VmapBlockChunk.LinearIndex(lx + dx, ly + dy, lz + wz);
                    if (visited[nIdx] || !cells[nIdx].IsFullBlock || cells[nIdx].MaterialIndex != mat)
                    {
                        sliceOk = false;
                        break;
                    }
                }
                if (!sliceOk)
                    break;
                wz++;
            }

            // Mark consumed volume
            for (int dz = 0; dz < wz; dz++)
            for (int dy = 0; dy < wy; dy++)
            for (int dx = 0; dx < wx; dx++)
                visited[VmapBlockChunk.LinearIndex(lx + dx, ly + dy, lz + dz)] = true;

            var mins = new Vector3(
                (chunkBase.X + lx) * (float)blockSize,
                (chunkBase.Y + ly) * (float)blockSize,
                (chunkBase.Z + lz) * (float)blockSize);
            var maxs = new Vector3(
                (chunkBase.X + lx + wx) * (float)blockSize,
                (chunkBase.Y + ly + wy) * (float)blockSize,
                (chunkBase.Z + lz + wz) * (float)blockSize);

            result.Add(Brush.FromBox(mins, maxs, contents, surfaceFlags: 0, texture: texture));
        }

        // ---- Pass 2: Exact convex brushes for non-full shapes (Slab, Ramp, Stairs, Pillar, Arch) ----
        var solids = new List<BlockConvexSolid>(6);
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

            ushort mat = cell.MaterialIndex;
            int contents = mat < contentsByMat.Length ? contentsByMat[mat] : SuperContents.Solid | SuperContents.Opaque;
            string? texture = mat < texByMat.Length ? texByMat[mat] : null;

            for (int s = 0; s < solids.Count; s++)
            {
                if (BuildSolidBrush(solids[s], contents, texture) is { } brush)
                    result.Add(brush);
            }
        }

        return result;
    }

    /// <summary>Build all collision brushes across every non-empty chunk in <paramref name="layer"/>.</summary>
    public static List<Brush> BuildCollisionSolids(VmapBlockLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.TotalBlockCount == 0 || layer.Chunks.Count == 0)
            return new List<Brush>(0);

        var sortedCoords = new List<ChunkCoord>(layer.Chunks.Keys);
        sortedCoords.Sort();

        var all = new List<Brush>(sortedCoords.Count * 8);
        for (int i = 0; i < sortedCoords.Count; i++)
            all.AddRange(BuildChunkBrushes(layer, sortedCoords[i]));
        return all;
    }

    /// <summary>Map a block material definition into engine <see cref="SuperContents"/> bits.</summary>
    public static int ResolveSuperContents(BlockMaterialDef def)
    {
        if (def.IsLiquid)
            return SuperContents.Water;
        if (def.IsTranslucent)
            return SuperContents.Solid;
        return SuperContents.Solid | SuperContents.Opaque;
    }

    /// <summary>Convert one <see cref="BlockConvexSolid"/> into an engine <see cref="Brush"/>.</summary>
    public static Brush? BuildSolidBrush(BlockConvexSolid solid, int contents, string? texture)
    {
        ArgumentNullException.ThrowIfNull(solid);

        if (solid.IsBox)
            return Brush.FromBox(solid.Mins, solid.Maxs, contents, surfaceFlags: 0, texture: texture);

        if (solid.Faces.Length < 4 || solid.Points.Length < 4)
            return null;

        var sides = new BrushPlane[solid.Faces.Length];
        for (int i = 0; i < solid.Faces.Length; i++)
        {
            BlockConvexFace f = solid.Faces[i];
            sides[i] = new BrushPlane(f.Normal, f.Dist, surfaceFlags: 0, contents: contents, texture: texture);
        }

        Vector3[] edgeDirs = ComputeEdgeDirs(sides);
        return new Brush(sides, solid.Points, edgeDirs, contents, surfaceFlags: 0, isAabb: false, texture: texture);
    }

    private static Vector3[] ComputeEdgeDirs(BrushPlane[] sides)
    {
        var dirs = new List<Vector3>(12);
        for (int i = 0; i < sides.Length; i++)
        for (int j = i + 1; j < sides.Length; j++)
        {
            Vector3 d = Vector3.Cross(sides[i].Normal, sides[j].Normal);
            float len2 = d.LengthSquared();
            if (len2 < 1e-6f)
                continue;
            d *= 1f / MathF.Sqrt(len2);

            bool dup = false;
            for (int q = 0; q < dirs.Count; q++)
            {
                if (MathF.Abs(Vector3.Dot(dirs[q], d)) > 0.999f)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup)
                dirs.Add(d);
        }
        return dirs.ToArray();
    }
}
