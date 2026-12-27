using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Options controlling conservative static occluder extraction for a <see cref="VmapDocument"/> (backlog P4).
/// </summary>
public sealed class VmapOccluderBakeOptions
{
    /// <summary>Default minimum triangle area in square Quake units (4u × 4u). Smaller micro-slivers are dropped.</summary>
    public const float DefaultMinTriangleArea = 16f;

    /// <summary>Default spatial vertex-weld grid in Quake units (1/16u) for compact indexed occluder meshes.</summary>
    public const float DefaultWeldEpsilon = 0.0625f;

    /// <summary>
    /// Optional authoritative shader opacity predicate (for example backed by the runtime <c>AssetSystem</c>'s
    /// <c>SurfaceInfo</c>: <c>!NoDraw &amp;&amp; !Sky &amp;&amp; !NonSolid &amp;&amp; !Translucent &amp;&amp; !Liquid</c>,
    /// plus excluding portal/warpzone camera shaders). When null, <see cref="VmapOccluderBaker.IsLikelyOpaqueMaterial"/>
    /// provides a conservative headless fallback.
    /// </summary>
    public Func<string, bool>? IsOpaqueMaterial { get; init; }

    /// <summary>Include opaque worldspawn bezier patches (tessellated at <see cref="PatchSubdivisions"/> so chords match rendered geometry 1:1).</summary>
    public bool IncludePatches { get; init; } = true;

    /// <summary>Include greedy-meshed opaque solid cells from <see cref="VmapDocument.Blocks"/> (Phase 3 block layer).</summary>
    public bool IncludeBlocks { get; init; } = true;

    /// <summary>Include opaque worldspawn detail brushes (matching <c>MapLoader.BuildWorldOccluder</c>).</summary>
    public bool IncludeDetailBrushes { get; init; } = true;

    /// <summary>Bezier patch subdivision count (defaults to <see cref="VmapGeometryBuilder.DefaultPatchSubdivisions"/> so occluders never protrude past rendered patches).</summary>
    public int PatchSubdivisions { get; init; } = VmapGeometryBuilder.DefaultPatchSubdivisions;

    /// <summary>Minimum triangle area in square Quake units. Triangles below this threshold are dropped as rasterizer slivers. Zero keeps all non-degenerate triangles.</summary>
    public float MinTriangleArea { get; init; } = DefaultMinTriangleArea;

    /// <summary>Spatial weld tolerance in Quake units for merging shared vertices. Zero welds exact bit-equal positions only.</summary>
    public float WeldEpsilon { get; init; } = DefaultWeldEpsilon;
}

/// <summary>
/// Deterministic Quake-space triangle mesh produced by <see cref="VmapOccluderBaker"/> for Godot's
/// <c>ArrayOccluder3D</c> / <c>OccluderInstance3D</c> and stored in P6 <c>baked.vcache</c> under
/// <see cref="VmapBakedCache.OccludersBlob"/> (<c>"occluders"</c>).
/// </summary>
public sealed class VmapOccluderBakeResult
{
    public static readonly VmapOccluderBakeResult Empty = new(
        Array.Empty<Vector3>(),
        Array.Empty<int>(),
        sourceBrushCount: 0,
        sourcePatchCount: 0,
        sourceBlockChunkCount: 0,
        skippedBrushCount: 0,
        skippedSurfaceCount: 0,
        droppedSliverCount: 0,
        rawVertexCount: 0);

    public VmapOccluderBakeResult(
        Vector3[] quakeVertices,
        int[] indices,
        int sourceBrushCount,
        int sourcePatchCount,
        int sourceBlockChunkCount,
        int skippedBrushCount,
        int skippedSurfaceCount,
        int droppedSliverCount,
        int rawVertexCount)
    {
        QuakeVertices = quakeVertices ?? Array.Empty<Vector3>();
        Indices = indices ?? Array.Empty<int>();
        SourceBrushCount = sourceBrushCount;
        SourcePatchCount = sourcePatchCount;
        SourceBlockChunkCount = sourceBlockChunkCount;
        SkippedBrushCount = skippedBrushCount;
        SkippedSurfaceCount = skippedSurfaceCount;
        DroppedSliverCount = droppedSliverCount;
        RawVertexCount = rawVertexCount;
    }

    /// <summary>Welded vertex positions in Quake world space (converted via <c>Coords.ToGodot</c> at runtime).</summary>
    public Vector3[] QuakeVertices { get; }

    /// <summary>Clockwise-from-outside Q3/Godot front-face triangle indices referencing <see cref="QuakeVertices"/>.</summary>
    public int[] Indices { get; }

    public int VertexCount => QuakeVertices.Length;
    public int TriangleCount => Indices.Length / 3;
    public bool IsEmpty => Indices.Length == 0 || QuakeVertices.Length == 0;

    public int SourceBrushCount { get; }
    public int SourcePatchCount { get; }
    public int SourceBlockChunkCount { get; }
    public int SkippedBrushCount { get; }
    public int SkippedSurfaceCount { get; }
    public int DroppedSliverCount { get; }
    public int RawVertexCount { get; }
    public int WeldedVertexCount => Math.Max(0, RawVertexCount - VertexCount);

    /// <summary>
    /// Encode into the canonical <c>VOCC</c> binary blob stored under <see cref="VmapBakedCache.OccludersBlob"/>.
    /// Returns an empty array when <see cref="IsEmpty"/> is true.
    /// </summary>
    public byte[] EncodeBlob()
        => IsEmpty
            ? Array.Empty<byte>()
            : VmapBuildCache.EncodeOccluderBlob(QuakeVertices, Indices);
}

/// <summary>
/// Godot-free conservative occluder baker for <see cref="VmapDocument"/> (backlog P4).
///
/// Extracts ONLY static, solid, opaque worldspawn geometry — worldspawn brushes (with buried interior faces
/// subtracted via <see cref="VmapFaceCulling"/>), optional opaque worldspawn bezier patches, and greedy-meshed
/// opaque solid blocks from <see cref="VmapDocument.Blocks"/>. Never includes moving/breakable/gametype-conditional
/// brush entities (submodel != 0 or owned by a non-worldspawn entity), tool/clip/trigger volumes, sky, nodraw,
/// nonsolid grates/fences, translucent glass, liquids, portals, or fog, so Godot's occlusion culler can never
/// hide visible geometry behind see-through or dynamic surfaces.
/// </summary>
public static class VmapOccluderBaker
{
    // Q3 content flags (mirrors VortexArena.Engine.Collision.Q3ContentFlags without creating a project cycle).
    private const int ContentsSolid       = 0x0000_0001;
    private const int ContentsLava        = 0x0000_0008;
    private const int ContentsSlime       = 0x0000_0010;
    private const int ContentsWater       = 0x0000_0020;
    private const int ContentsFog         = 0x0000_0040;
    private const int ContentsAreaPortal  = 0x0000_8000;
    private const int ContentsPlayerClip  = 0x0001_0000;
    private const int ContentsMonsterClip = 0x0002_0000;
    private const int ContentsBotClip     = 0x0040_0000;
    private const int ContentsTranslucent = 0x2000_0000;
    private const int ContentsTrigger     = 0x4000_0000;

    private const int NonOccluderContentsMask =
        ContentsLava | ContentsSlime | ContentsWater | ContentsFog
        | ContentsAreaPortal | ContentsPlayerClip | ContentsMonsterClip
        | ContentsBotClip | ContentsTranslucent | ContentsTrigger;

    // Q3 surface flags (mirrors Q3SurfaceFlags).
    private const int SurfaceSky         = VmapGeometryBuilder.SurfaceSky;
    private const int SurfaceNoDraw      = VmapGeometryBuilder.SurfaceNoDraw;
    private const int SurfaceHint        = 0x0100;
    private const int SurfaceSkip        = 0x0200;
    private const int SurfaceNonSolid    = 0x4000;
    private const int SurfaceAlphaShadow = 0x10000;

    private const int NonOccluderSurfaceMask =
        SurfaceSky | SurfaceNoDraw | SurfaceHint | SurfaceSkip | SurfaceNonSolid | SurfaceAlphaShadow;

    // Conservative headless shader/material substrings that indicate non-opaque, cutout, liquid, sky, or portal surfaces.
    private static readonly string[] NonOpaqueMaterialTokens =
    {
        "sky",
        "glass",
        "window",
        "water",
        "slime",
        "lava",
        "liquid",
        "fog",
        "grate",
        "fence",
        "mesh",
        "chainlink",
        "lattice",
        "railing",
        "ladder",
        "alpha",
        "trans",
        "translucent",
        "cutout",
        "plasma",
        "hull",
        "glow",
        "spark",
        "rail",
        "laser",
        "forcefield",
        "shield",
        "energy",
        "holo",
        "hologram",
        "wire",
        "chain",
        "effects",
        "beam",
        "flare",
        "corona",
        "decal",
        "sprite",
        "foliage",
        "leaves",
        "leaf",
        "vine",
        "ivy",
        "plant",
        "bush",
        "web",
        "smoke",
        "steam",
        "flame",
        "portal",
        "warp",
        "warpzone",
        "mirror",
        "camera",
        "nodraw",
        "caulk",
        "clip",
        "trigger",
        "hint",
        "skip",
        "origin",
        "noshader",
    };

    /// <summary>
    /// Bake conservative static occluder geometry from <paramref name="doc"/>.
    /// Completely deterministic: identical documents produce byte-identical vertices and indices.
    /// </summary>
    public static VmapOccluderBakeResult Bake(VmapDocument doc, VmapOccluderBakeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        options ??= new VmapOccluderBakeOptions();

        float minArea = float.IsFinite(options.MinTriangleArea) && options.MinTriangleArea > 0f
            ? options.MinTriangleArea
            : 0f;
        float minTwiceArea = minArea * 2f;
        float weldEps = float.IsFinite(options.WeldEpsilon) && options.WeldEpsilon > 0f
            ? options.WeldEpsilon
            : 0f;

        CollectEntityOwnedGeometry(doc, out HashSet<int> entityBrushes, out HashSet<int> entityPatches);

        bool IsEligibleBrush(VmapBrush brush)
        {
            if (brush.Faces.Count < 4)
                return false;
            if (brush.SubmodelIndex != 0)
                return false;
            if (entityBrushes.Contains(brush.Id))
                return false;
            if (brush.IsToolBrush || brush.IsFromDecoration)
                return false;
            if (!options.IncludeDetailBrushes && brush.IsDetail)
                return false;
            // Zero ContentFlags means "unset" (solid by default for editor-authored brushes) unless
            // a face is passable or carries liquid/translucent/non-occluder contents.
            if (brush.ContentFlags != 0)
            {
                if ((brush.ContentFlags & ContentsSolid) == 0)
                    return false;
                if ((brush.ContentFlags & NonOccluderContentsMask) != 0)
                    return false;
            }
            else
            {
                for (int i = 0; i < brush.Faces.Count; i++)
                {
                    VmapFace f = brush.Faces[i];
                    if (VmapBrush.IsPassable(f.SurfaceFlags, f.ContentFlags)
                        || (f.ContentFlags & NonOccluderContentsMask) != 0)
                        return false;
                }
            }
            if (brush.HasWarpzoneWindow())
                return false;
            return true;
        }

        var welder = new MeshWelder(weldEps, minTwiceArea);
        int sourceBrushes = 0;
        int skippedBrushes = 0;
        int skippedSurfaces = 0;

        // ---- 1. Worldspawn opaque solid brushes (with buried interior faces subtracted) ----
        var culling = new VmapFaceCulling(doc, IsEligibleBrush);

        for (int bi = 0; bi < doc.Brushes.Count; bi++)
        {
            VmapBrush brush = doc.Brushes[bi];
            if (!IsEligibleBrush(brush))
            {
                skippedBrushes++;
                continue;
            }

            Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
            bool contributed = false;

            for (int fi = 0; fi < windings.Length; fi++)
            {
                Vector3[] winding = windings[fi];
                if (winding.Length < 3)
                    continue;

                VmapFace face = brush.Faces[fi];
                if (!IsOpaqueFace(face, options.IsOpaqueMaterial))
                {
                    skippedSurfaces++;
                    continue;
                }

                List<List<Vector3>> fragments = culling.Subtract(brush, face.Plane, winding);
                for (int f = 0; f < fragments.Count; f++)
                {
                    List<Vector3> poly = fragments[f];
                    if (poly.Count < 3)
                        continue;

                    // Reverse fan winding to match VmapGeometryBuilder (clockwise seen from outside,
                    // Godot ArrayOccluder3D front-face convention under right-handed Coords.ToGodot).
                    Vector3 p0 = poly[0];
                    for (int v = 1; v + 1 < poly.Count; v++)
                    {
                        if (welder.AddTriangle(p0, poly[v + 1], poly[v]))
                            contributed = true;
                    }
                }
            }

            if (contributed)
                sourceBrushes++;
        }

        // ---- 2. Worldspawn opaque bezier patches ----
        int sourcePatches = 0;
        if (options.IncludePatches && doc.Patches.Count > 0)
        {
            var patchDoc = new VmapDocument();
            for (int pi = 0; pi < doc.Patches.Count; pi++)
            {
                VmapPatch patch = doc.Patches[pi];
                if (!IsOpaquePatch(patch, entityPatches, options.IsOpaqueMaterial))
                {
                    skippedSurfaces++;
                    continue;
                }
                patchDoc.Patches.Add(patch);
            }

            if (patchDoc.Patches.Count > 0)
            {
                IReadOnlyList<VmapSurface> patchSurfaces = VmapGeometryBuilder.BuildSurfaces(
                    patchDoc,
                    new VmapSurfaceOptions
                    {
                        IncludeSky = false,
                        IncludeToolBrushes = false,
                        CullOccludedFaces = false,
                        PatchSubdivisions = Math.Max(1, options.PatchSubdivisions),
                    });

                int trisBefore = welder.TriangleCount;
                for (int si = 0; si < patchSurfaces.Count; si++)
                {
                    VmapSurface surf = patchSurfaces[si];
                    if ((surf.SurfaceFlags & NonOccluderSurfaceMask) != 0
                        || !IsMaterialOpaque(surf.Material, options.IsOpaqueMaterial))
                    {
                        skippedSurfaces++;
                        continue;
                    }
                    AddSurfaceTriangles(welder, surf);
                }
                if (welder.TriangleCount > trisBefore)
                    sourcePatches = patchDoc.Patches.Count;
            }
        }

        // ---- 3. Phase 3 chunked block layer (greedy-meshed opaque solid blocks) ----
        int sourceBlockChunks = 0;
        if (options.IncludeBlocks && doc.Blocks.TotalBlockCount > 0)
        {
            var chunkCoords = new List<ChunkCoord>(doc.Blocks.Chunks.Keys);
            chunkCoords.Sort(static (a, b) => a.CompareTo(b));

            for (int ci = 0; ci < chunkCoords.Count; ci++)
            {
                VmapBlockChunkMesh chunkMesh = VmapBlockMesher.MeshChunk(doc.Blocks, chunkCoords[ci]);
                if (chunkMesh.IsEmpty)
                    continue;

                int trisBefore = welder.TriangleCount;
                for (int si = 0; si < chunkMesh.Surfaces.Count; si++)
                {
                    VmapSurface surf = chunkMesh.Surfaces[si];
                    if (!IsOpaqueBlockMaterial(surf.Material, options.IsOpaqueMaterial))
                    {
                        skippedSurfaces++;
                        continue;
                    }
                    AddSurfaceTriangles(welder, surf);
                }

                if (welder.TriangleCount > trisBefore)
                    sourceBlockChunks++;
            }
        }

        if (welder.TriangleCount == 0)
        {
            return new VmapOccluderBakeResult(
                Array.Empty<Vector3>(),
                Array.Empty<int>(),
                sourceBrushCount: 0,
                sourcePatchCount: 0,
                sourceBlockChunkCount: 0,
                skippedBrushCount: skippedBrushes,
                skippedSurfaceCount: skippedSurfaces,
                droppedSliverCount: welder.DroppedSliverCount,
                rawVertexCount: welder.RawVertexCount);
        }

        return new VmapOccluderBakeResult(
            welder.Vertices.ToArray(),
            welder.Indices.ToArray(),
            sourceBrushCount: sourceBrushes,
            sourcePatchCount: sourcePatches,
            sourceBlockChunkCount: sourceBlockChunks,
            skippedBrushCount: skippedBrushes,
            skippedSurfaceCount: skippedSurfaces,
            droppedSliverCount: welder.DroppedSliverCount,
            rawVertexCount: welder.RawVertexCount);
    }

    /// <summary>
    /// Bake conservative static occluder geometry into <paramref name="cache"/> under
    /// <see cref="VmapBakedCache.OccludersBlob"/>. If no occluder triangles are emitted,
    /// any stale <see cref="VmapBakedCache.OccludersBlob"/> entry on <paramref name="cache"/>
    /// is removed. Returns <c>true</c> if <paramref name="cache"/> was modified.
    /// </summary>
    public static bool TryBakeToCache(
        VmapDocument doc,
        VmapBakedCache cache,
        VmapOccluderBakeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(cache);

        VmapOccluderBakeResult result = Bake(doc, options);
        if (result.IsEmpty)
        {
            bool removed = cache.Blobs.Remove(VmapBakedCache.OccludersBlob);
            cache.BlobVersions.Remove(VmapBakedCache.OccludersBlob);
            return removed;
        }

        cache.SetBlob(VmapBakedCache.OccludersBlob, result.EncodeBlob(), VmapBuildCache.OccluderBlobVersion);
        return true;
    }

    /// <summary>
    /// Bake occluders for <paramref name="doc"/> and atomically save/merge the <c>"occluders"</c> blob into
    /// <c>&lt;cacheDir&gt;/baked.vcache</c> without clobbering existing sibling blobs (<c>"lightmaps"</c>, <c>"decor"</c>).
    /// </summary>
    public static VmapOccluderBakeResult BakeAndSave(
        VmapDocument doc,
        string cacheDir,
        string? documentHash = null,
        VmapOccluderBakeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);

        string docHash = string.IsNullOrEmpty(documentHash)
            ? VmapBuildCache.ComputeDocumentHash(doc)
            : documentHash;

        VmapOccluderBakeResult result = Bake(doc, options);
        if (!result.IsEmpty)
        {
            VmapBuildCache.SaveOrUpdateBakedBlob(
                cacheDir,
                docHash,
                VmapBakedCache.OccludersBlob,
                result.EncodeBlob(),
                VmapBuildCache.OccluderBlobVersion);
        }
        else
        {
            // Clear any stale same-hash occluder blob when an enabled bake yields zero geometry,
            // while preserving sibling blobs ("lightmaps", "decor").
            VmapBuildCache.RemoveBakedBlob(cacheDir, docHash, VmapBakedCache.OccludersBlob);
        }
        return result;
    }

    /// <summary>
    /// Authoritative shader-definition opacity check (backlog P4): rejects sky, nodraw, nonsolid, liquid,
    /// portal camera, polygon-offset decal, alpha-tested (<c>alphaFunc</c>, e.g. <c>electro_plasma_hull</c>),
    /// vertex-alpha, and blended (<c>blendFunc blend/add/filter</c>) shaders even when they omit
    /// <c>surfaceparm trans</c>.
    /// </summary>
    public static bool IsShaderOpaqueOccluder(Materials.ShaderDef def)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (def.IsSky || def.IsNoDraw || def.PolygonOffset || def.Dp.Camera)
            return false;
        if (def.SurfaceParms.Contains("trans")
            || def.SurfaceParms.Contains("alphashadow")
            || def.SurfaceParms.Contains("nonsolid")
            || def.SurfaceParms.Contains("water")
            || def.SurfaceParms.Contains("slime")
            || def.SurfaceParms.Contains("lava")
            || def.SurfaceParms.Contains("fog"))
        {
            return false;
        }
        Materials.DpMaterialPlan plan = Materials.DpMaterialRules.Plan(def);
        if (plan.Sky || plan.NoDraw || plan.AlphaTest || plan.Blended || plan.VertexAlpha)
            return false;
        for (int i = 0; i < def.Stages.Count; i++)
        {
            if (def.Stages[i].AlphaFunc is not null)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Conservative material-name opacity check used when no runtime shader table (<c>AssetSystem</c>) is
    /// available (for example during headless <c>./vx bake</c> or <c>./vx decorate</c>).
    /// </summary>
    public static bool IsLikelyOpaqueMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
            return false;

        string trimmed = material.Trim();
        if (VmapBrush.IsToolMaterial(trimmed))
            return false;

        // Strip optional leading "textures/" prefix before inspecting path segments and tokens.
        string lower = trimmed.Replace('\\', '/').ToLowerInvariant();
        if (lower.StartsWith("textures/", StringComparison.Ordinal))
            lower = lower["textures/".Length..];

        if (lower.StartsWith("common/", StringComparison.Ordinal)
            || lower.StartsWith("skies/", StringComparison.Ordinal)
            || lower.StartsWith("sky/", StringComparison.Ordinal)
            || lower.StartsWith("liquids/", StringComparison.Ordinal))
        {
            return false;
        }

        // Tokenize on '/', '_', '-', '.' so names like "stone_wall" pass while "metal_grate", "stained_glass",
        // "clear_water", "alpha_vine", "warpzone_cam", or "skybox" are conservatively rejected.
        int start = 0;
        for (int i = 0; i <= lower.Length; i++)
        {
            bool sep = i == lower.Length || lower[i] is '/' or '_' or '-' or '.' or ' ';
            if (!sep)
                continue;

            int len = i - start;
            if (len > 0)
            {
                ReadOnlySpan<char> tok = lower.AsSpan(start, len);
                for (int t = 0; t < NonOpaqueMaterialTokens.Length; t++)
                {
                    if (tok.SequenceEqual(NonOpaqueMaterialTokens[t]))
                        return false;
                }
                // Catch common compound tokens such as "glass01", "water2", "skybox", "grate3", "fence2", "portal01".
                if (tok.StartsWith("glass", StringComparison.Ordinal)
                    || tok.StartsWith("window", StringComparison.Ordinal)
                    || tok.StartsWith("water", StringComparison.Ordinal)
                    || tok.StartsWith("slime", StringComparison.Ordinal)
                    || tok.StartsWith("lava", StringComparison.Ordinal)
                    || tok.StartsWith("grate", StringComparison.Ordinal)
                    || tok.StartsWith("fence", StringComparison.Ordinal)
                    || tok.StartsWith("sky", StringComparison.Ordinal)
                    || tok.StartsWith("portal", StringComparison.Ordinal)
                    || tok.StartsWith("warpzone", StringComparison.Ordinal)
                    || tok.StartsWith("nodraw", StringComparison.Ordinal))
                {
                    return false;
                }
            }
            start = i + 1;
        }

        return true;
    }

    private static void CollectEntityOwnedGeometry(
        VmapDocument doc, out HashSet<int> entityBrushes, out HashSet<int> entityPatches)
    {
        entityBrushes = new HashSet<int>();
        entityPatches = new HashSet<int>();

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity ent = doc.Entities[i];
            if (string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ent.ClassName, "func_group", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            for (int b = 0; b < ent.BrushIds.Count; b++)
                entityBrushes.Add(ent.BrushIds[b]);
            for (int p = 0; p < ent.PatchIds.Count; p++)
                entityPatches.Add(ent.PatchIds[p]);
        }
    }

    private static bool IsOpaqueFace(VmapFace face, Func<string, bool>? isOpaqueMaterial)
    {
        if ((face.SurfaceFlags & NonOccluderSurfaceMask) != 0)
            return false;
        if ((face.ContentFlags & NonOccluderContentsMask) != 0)
            return false;
        if (VmapBrush.IsToolMaterial(face.Material) || VmapBrush.IsWarpzoneWindow(face.Material))
            return false;
        return IsMaterialOpaque(face.Material, isOpaqueMaterial);
    }

    private static bool IsOpaquePatch(
        VmapPatch patch, HashSet<int> entityPatches, Func<string, bool>? isOpaqueMaterial)
    {
        if (!patch.IsValid)
            return false;
        if (entityPatches.Contains(patch.Id))
            return false;
        if ((patch.SurfaceFlags & NonOccluderSurfaceMask) != 0)
            return false;
        if ((patch.ContentFlags & NonOccluderContentsMask) != 0)
            return false;
        if (VmapBrush.IsToolMaterial(patch.Material))
            return false;
        return IsMaterialOpaque(patch.Material, isOpaqueMaterial);
    }

    private static bool IsOpaqueBlockMaterial(string material, Func<string, bool>? isOpaqueMaterial)
    {
        BlockMaterialDef def = BlockMaterialCatalog.Resolve(material);
        if (def.IsTranslucent || def.IsLiquid)
            return false;
        if (def.Meaning is BlockMeaning.Window or BlockMeaning.Glass or BlockMeaning.Water
            or BlockMeaning.Foliage or BlockMeaning.Lamp)
        {
            return false;
        }
        return IsMaterialOpaque(def.TextureName, isOpaqueMaterial);
    }

    private static bool IsMaterialOpaque(string? material, Func<string, bool>? isOpaqueMaterial)
    {
        if (string.IsNullOrWhiteSpace(material) || VmapBrush.IsToolMaterial(material))
            return false;
        return isOpaqueMaterial is not null
            ? isOpaqueMaterial(material)
            : IsLikelyOpaqueMaterial(material);
    }

    private static void AddSurfaceTriangles(MeshWelder welder, VmapSurface surface)
    {
        IReadOnlyList<Vector3> pos = surface.Positions;
        IReadOnlyList<int> idx = surface.Indices;
        int triEnd = idx.Count - (idx.Count % 3);
        for (int i = 0; i < triEnd; i += 3)
            welder.AddTriangle(pos[idx[i]], pos[idx[i + 1]], pos[idx[i + 2]]);
    }

    private sealed class MeshWelder
    {
        private readonly float _invEps;
        private readonly float _minTwiceAreaSq;
        private readonly Dictionary<VertexKey, int> _lookup = new();

        public MeshWelder(float weldEpsilon, float minTwiceArea)
        {
            _invEps = weldEpsilon > 0f ? 1f / weldEpsilon : 0f;
            _minTwiceAreaSq = minTwiceArea * minTwiceArea;
        }

        public List<Vector3> Vertices { get; } = new();
        public List<int> Indices { get; } = new();
        public int TriangleCount => Indices.Count / 3;
        public int DroppedSliverCount { get; private set; }
        public int RawVertexCount { get; private set; }

        public bool AddTriangle(Vector3 p0, Vector3 p1, Vector3 p2)
        {
            if (!IsFinite(p0) || !IsFinite(p1) || !IsFinite(p2))
            {
                DroppedSliverCount++;
                return false;
            }

            Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
            float twiceAreaSq = cross.LengthSquared();
            if (!float.IsFinite(twiceAreaSq) || twiceAreaSq <= 1e-6f || twiceAreaSq < _minTwiceAreaSq)
            {
                DroppedSliverCount++;
                return false;
            }

            int i0 = AddVertex(p0);
            int i1 = AddVertex(p1);
            int i2 = AddVertex(p2);
            if (i0 == i1 || i1 == i2 || i2 == i0)
            {
                DroppedSliverCount++;
                return false;
            }

            Indices.Add(i0);
            Indices.Add(i1);
            Indices.Add(i2);
            return true;
        }

        private int AddVertex(Vector3 p)
        {
            RawVertexCount++;
            VertexKey key = _invEps > 0f
                ? new VertexKey(
                    (long)MathF.Round(p.X * _invEps),
                    (long)MathF.Round(p.Y * _invEps),
                    (long)MathF.Round(p.Z * _invEps))
                : new VertexKey(
                    BitConverter.SingleToInt32Bits(p.X == 0f ? 0f : p.X),
                    BitConverter.SingleToInt32Bits(p.Y == 0f ? 0f : p.Y),
                    BitConverter.SingleToInt32Bits(p.Z == 0f ? 0f : p.Z));

            if (_lookup.TryGetValue(key, out int existing))
                return existing;

            int id = Vertices.Count;
            Vertices.Add(p);
            _lookup[key] = id;
            return id;
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private readonly record struct VertexKey(long X, long Y, long Z);
    }
}
