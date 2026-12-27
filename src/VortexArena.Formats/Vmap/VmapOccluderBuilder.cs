using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Builds a conservative Quake-space static world occluder triangle mesh from a <see cref="VmapDocument"/>
/// for <see cref="VmapBakedCache.OccludersBlob"/> (Godot <c>ArrayOccluder3D</c>).
///
/// <para><b>Conservatism guarantee (never over-cull):</b></para>
/// <list type="bullet">
///   <item>Only worldspawn static opaque solid brushes (<c>SubmodelIndex == 0</c>, not owned by any
///     non-worldspawn brush entity, not tool/decoration/warpzone/liquid/translucent/nonsolid) and opaque
///     solid voxel blocks (<see cref="VmapDocument.Blocks"/>) contribute.</item>
///   <item>Moving entities (doors, lifts, breakables), gametype-conditional <c>func_wall</c> submodels,
///     patches, curves, sky, nodraw, alpha-cutout, glass, grates, fences, and liquids are excluded.</item>
///   <item>Only triangles with area &gt;= 512 qu² (<c>|e1 × e2| &gt;= 1024</c>) are emitted — matching
///     <c>MapLoader.BuildWorldOccluderArrays</c> so Godot's CPU software occlusion rasterizer skips tiny
///     trim while preserving room-to-room wall, floor, and ceiling occlusion.</item>
/// </list>
/// </summary>
public static class VmapOccluderBuilder
{
    private const int ContentsSolid = 0x1;
    private const int ContentsLava = 0x8;
    private const int ContentsSlime = 0x10;
    private const int ContentsWater = 0x20;
    private const int ContentsFog = 0x40;
    private const int ContentsTranslucent = 0x2000_0000;
    private const int ExcludedContents = ContentsLava | ContentsSlime | ContentsWater | ContentsFog | ContentsTranslucent;

    private const int SurfSky = 0x0004;
    private const int SurfNoDraw = 0x0080;
    private const int SurfHint = 0x0100;
    private const int SurfSkip = 0x0200;
    private const int SurfNonSolid = 0x4000;
    private const int SurfAlphaShadow = 0x10000;
    private const int ExcludedSurfaceFlags = SurfSky | SurfNoDraw | SurfHint | SurfSkip | SurfNonSolid | SurfAlphaShadow;

    /// <summary>Minimum occluder triangle area in square Quake units (matches <c>MapLoader.BuildWorldOccluderArrays</c>).</summary>
    public const float MinTriangleAreaQu2 = 512f;

    private const float MinCrossSq = (MinTriangleAreaQu2 * 2f) * (MinTriangleAreaQu2 * 2f);

    private static readonly string[] NonOpaqueMaterialTokens =
    [
        "glass", "window", "grate", "fence", "chain", "railing", "ladder", "wire",
        "water", "slime", "lava", "fog", "portal", "mirror", "warp",
        "trans", "alpha", "decal", "beam", "flare", "holo", "laser", "plasma",
        "forcefield", "shield", "foliage", "vine", "ivy", "leaf", "leaves", "web",
        "smoke", "steam", "flame",
    ];

    /// <summary>
    /// Build Quake-space vertices and triangle indices (Q3 clockwise winding, matching <see cref="VmapGeometryBuilder"/>)
    /// for all static opaque world geometry in <paramref name="doc"/>.
    /// </summary>
    /// <param name="doc">Source map document.</param>
    /// <param name="isOpaqueMaterial">
    /// Optional shader-backed opacity predicate (e.g. from <c>AssetSystem.GetSurfaceInfo</c>). When null,
    /// falls back to conservative Q3 surface/content flags and material-name filtering.
    /// </param>
    public static (Vector3[] Vertices, int[] Indices) Build(
        VmapDocument doc,
        Func<string, bool>? isOpaqueMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var nonWorldBrushes = CollectNonWorldEntityBrushes(doc);
        bool IsEligibleBrush(VmapBrush brush) => IsStaticOpaqueWorldBrush(brush, nonWorldBrushes);

        var verts = new List<Vector3>(1024);
        var indices = new List<int>(2048);
        var weld = new Dictionary<(long X, long Y, long Z), int>(1024);

        if (doc.Brushes.Count > 0)
        {
            var culling = new VmapFaceCulling(doc, IsEligibleBrush);
            for (int bi = 0; bi < doc.Brushes.Count; bi++)
            {
                VmapBrush brush = doc.Brushes[bi];
                if (!IsEligibleBrush(brush))
                    continue;

                Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
                int faceCount = Math.Min(windings.Length, brush.Faces.Count);
                for (int fi = 0; fi < faceCount; fi++)
                {
                    Vector3[] winding = windings[fi];
                    if (winding.Length < 3)
                        continue;

                    VmapFace face = brush.Faces[fi];
                    if (!IsOpaqueOccluderFace(face, isOpaqueMaterial))
                        continue;

                    foreach (List<Vector3> fragment in culling.Subtract(brush, face.Plane, winding))
                    {
                        if (fragment.Count < 3)
                            continue;
                        AppendPolygon(fragment, verts, indices, weld);
                    }
                }
            }
        }

        if (doc.Blocks.TotalBlockCount > 0)
        {
            var sortedChunks = new List<ChunkCoord>(doc.Blocks.Chunks.Keys);
            sortedChunks.Sort();

            foreach (ChunkCoord coord in sortedChunks)
            {
                VmapBlockChunkMesh chunkMesh = VmapBlockMesher.MeshChunk(doc.Blocks, coord);
                foreach (VmapSurface surface in chunkMesh.Surfaces)
                {
                    BlockMaterialDef def = BlockMaterialCatalog.Resolve(surface.Material);
                    if (def.IsTranslucent || def.IsLiquid)
                        continue;
                    if (!IsOpaqueMaterialName(surface.Material, isOpaqueMaterial))
                        continue;

                    for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
                    {
                        Vector3 pa = surface.Positions[surface.Indices[i]];
                        Vector3 pb = surface.Positions[surface.Indices[i + 1]];
                        Vector3 pc = surface.Positions[surface.Indices[i + 2]];
                        AppendTriangle(pa, pb, pc, verts, indices, weld);
                    }
                }
            }
        }

        return indices.Count == 0
            ? (Array.Empty<Vector3>(), Array.Empty<int>())
            : (verts.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// Build and store <see cref="VmapBakedCache.OccludersBlob"/> into <paramref name="cache"/>.
    /// Removes any previous occluder blob if the document has no eligible static opaque faces.
    /// </summary>
    public static bool TryBakeToCache(
        VmapDocument doc,
        VmapBakedCache cache,
        Func<string, bool>? isOpaqueMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(cache);

        (Vector3[] verts, int[] indices) = Build(doc, isOpaqueMaterial);
        if (indices.Length == 0)
        {
            cache.Blobs.Remove(VmapBakedCache.OccludersBlob);
            cache.BlobVersions.Remove(VmapBakedCache.OccludersBlob);
            return false;
        }

        byte[] encoded = VmapBuildCache.EncodeOccluderBlob(verts, indices);
        cache.SetBlob(VmapBakedCache.OccludersBlob, encoded, VmapBuildCache.OccluderBlobVersion);
        return true;
    }

    private static HashSet<int> CollectNonWorldEntityBrushes(VmapDocument doc)
    {
        var ids = new HashSet<int>();
        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (e.BrushIds.Count == 0)
                continue;
            if (string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            for (int j = 0; j < e.BrushIds.Count; j++)
                ids.Add(e.BrushIds[j]);
        }
        return ids;
    }

    private static bool IsStaticOpaqueWorldBrush(VmapBrush brush, HashSet<int> nonWorldBrushes)
    {
        if (brush.SubmodelIndex != 0)
            return false;
        if (nonWorldBrushes.Contains(brush.Id))
            return false;
        if (brush.IsToolBrush || brush.IsFromDecoration)
            return false;
        // Zero ContentFlags means "unset" (solid by default for editor-authored brushes) unless
        // a face is passable or carries liquid/translucent contents.
        if (brush.ContentFlags != 0)
        {
            if ((brush.ContentFlags & ContentsSolid) == 0)
                return false;
            if ((brush.ContentFlags & ExcludedContents) != 0)
                return false;
        }
        else
        {
            for (int i = 0; i < brush.Faces.Count; i++)
            {
                VmapFace f = brush.Faces[i];
                if (VmapBrush.IsPassable(f.SurfaceFlags, f.ContentFlags)
                    || (f.ContentFlags & ExcludedContents) != 0)
                    return false;
            }
        }
        if (brush.HasWarpzoneWindow())
            return false;
        return true;
    }

    private static bool IsOpaqueOccluderFace(VmapFace face, Func<string, bool>? isOpaqueMaterial)
    {
        if ((face.SurfaceFlags & ExcludedSurfaceFlags) != 0)
            return false;
        if ((face.ContentFlags & ExcludedContents) != 0)
            return false;
        if (VmapBrush.IsToolMaterial(face.Material) || VmapBrush.IsWarpzoneWindow(face.Material))
            return false;
        return IsOpaqueMaterialName(face.Material, isOpaqueMaterial);
    }

    private static bool IsOpaqueMaterialName(string? material, Func<string, bool>? isOpaqueMaterial)
    {
        if (string.IsNullOrWhiteSpace(material))
            return false;
        if (isOpaqueMaterial is not null)
            return isOpaqueMaterial(material);

        for (int i = 0; i < NonOpaqueMaterialTokens.Length; i++)
        {
            if (material.Contains(NonOpaqueMaterialTokens[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static void AppendPolygon(
        List<Vector3> polygon,
        List<Vector3> verts,
        List<int> indices,
        Dictionary<(long X, long Y, long Z), int> weld)
    {
        Vector3 p0 = polygon[0];
        for (int v = 1; v + 1 < polygon.Count; v++)
            AppendTriangle(p0, polygon[v + 1], polygon[v], verts, indices, weld);
    }

    private static void AppendTriangle(
        Vector3 pa,
        Vector3 pb,
        Vector3 pc,
        List<Vector3> verts,
        List<int> indices,
        Dictionary<(long X, long Y, long Z), int> weld)
    {
        if (!IsFinite(pa) || !IsFinite(pb) || !IsFinite(pc))
            return;
        if (Vector3.Cross(pb - pa, pc - pa).LengthSquared() < MinCrossSq)
            return;

        int ia = AddVertex(pa, verts, weld);
        int ib = AddVertex(pb, verts, weld);
        int ic = AddVertex(pc, verts, weld);
        if (ia == ib || ib == ic || ic == ia)
            return;

        indices.Add(ia);
        indices.Add(ib);
        indices.Add(ic);
    }

    private static int AddVertex(Vector3 v, List<Vector3> verts, Dictionary<(long X, long Y, long Z), int> weld)
    {
        var key = (
            (long)MathF.Round(v.X * 64f),
            (long)MathF.Round(v.Y * 64f),
            (long)MathF.Round(v.Z * 64f));
        if (!weld.TryGetValue(key, out int idx))
        {
            idx = verts.Count;
            verts.Add(v);
            weld[key] = idx;
        }
        return idx;
    }

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
