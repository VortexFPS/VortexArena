using System.Globalization;
using System.Numerics;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One triangulated, single-material surface generated from the truth geometry — the engine-neutral hand-off
/// the Godot host turns into an <c>ArrayMesh</c>.
/// </summary>
public sealed class VmapSurface
{
    private const char LightmapPageSeparator = '\x1C';
    private const char PageSeparator = '\x1D';
    private const char LayerSeparator = '\x1E';
    private const char FieldSeparator = '\x1F';

    private string? _stackKey;

    /// <summary>Shader/texture name shared by every triangle in this surface — the BASE layer's.</summary>
    public string Material { get; init; } = string.Empty;

    /// <summary>
    /// Layers ABOVE the base, shared by every triangle here. Empty for an ordinary single-textured surface.
    ///
    /// Faces batch by their whole stack, not just by base material, so a wall textured <c>metal01</c> and a
    /// wall textured <c>metal01</c> with rust blended over it are different surfaces — they have to be, since
    /// they need different materials on the GPU.
    /// </summary>
    public IReadOnlyList<VmapFaceLayer> ExtraLayers { get; init; } = Array.Empty<VmapFaceLayer>();

    /// <summary>
    /// Blend-atlas page sampled by faces in this surface (backlog F2): <c>-1</c> when unpainted / no blend map,
    /// or <c>&gt;= 0</c> when <see cref="BlendUvs"/> carries per-vertex UV2 coordinates into that atlas page.
    /// </summary>
    public int BlendAtlasPage { get; init; } = -1;

    /// <summary>
    /// Lightmap-atlas page sampled by faces in this surface (backlog P3): <c>-1</c> when unmapped / vertex-baked,
    /// or <c>&gt;= 0</c> when <see cref="LightmapUvs"/> carries per-vertex UV2 coordinates into that atlas page.
    /// </summary>
    public int LightmapAtlasPage { get; init; } = -1;

    /// <summary>
    /// Canonical, collision-proof, culture-invariant grouping key for this surface's full material stack
    /// (<see cref="Material"/>, <see cref="ExtraLayers"/>, <see cref="BlendAtlasPage"/>, and
    /// <see cref="LightmapAtlasPage"/>). Plain single-layer unpainted unmapped surfaces return
    /// <see cref="Material"/> verbatim.
    /// </summary>
    public string StackKey
    {
        get => _stackKey ??= ComputeStackKey(Material, ExtraLayers, BlendAtlasPage, LightmapAtlasPage);
        init => _stackKey = value;
    }

    /// <summary>Q3 surface flags (union over the contributing faces).</summary>
    public int SurfaceFlags { get; init; }

    public List<Vector3> Positions { get; } = new();
    public List<Vector3> Normals { get; } = new();
    public List<Vector2> Uvs { get; } = new();

    /// <summary>
    /// Per-vertex UV2 coordinates into <see cref="VmapBlendAtlas"/> page <see cref="BlendAtlasPage"/>.
    /// Empty when <see cref="BlendAtlasPage"/> &lt; 0; same vertex count as <see cref="Positions"/> otherwise.
    /// </summary>
    public List<Vector2> BlendUvs { get; } = new();

    /// <summary>
    /// Per-vertex lightmap UV2 coordinates into <see cref="VmapLightmapAtlas"/> page
    /// <see cref="LightmapAtlasPage"/>. Empty when <see cref="LightmapAtlasPage"/> &lt; 0; same vertex count
    /// as <see cref="Positions"/> otherwise.
    /// </summary>
    public List<Vector2> LightmapUvs { get; } = new();

    /// <summary>
    /// Triangle indices in the same winding a compiled Q3 face uses — CLOCKWISE seen from outside the solid.
    /// That is what the renderer treats as front-facing, so it is the order both this builder and the BSP
    /// loader must emit; the opposite order silently turns the world inside out.
    /// </summary>
    public List<int> Indices { get; } = new();

    /// <summary>
    /// Which face each run of vertices came from, in vertex order: a brush and its face index, or 0 and the id of a
    /// patch. No vertex is shared by two faces, so this also tells the triangles apart. Meshes are (0, -1).
    /// </summary>
    public List<(int FirstVertex, int BrushId, int FaceIndex)> Sources { get; } = new();

    /// <summary>The face that <paramref name="vertex"/> belongs to, see <see cref="Sources"/>.</summary>
    public (int BrushId, int FaceIndex) SourceOf(int vertex) => SourceOf(Sources, vertex);

    public static (int BrushId, int FaceIndex) SourceOf(
        List<(int FirstVertex, int BrushId, int FaceIndex)> sources, int vertex)
    {
        int low = 0, high = sources.Count - 1;
        if (high < 0)
            return (0, -1);
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (sources[middle].FirstVertex <= vertex) low = middle;
            else high = middle - 1;
        }
        return (sources[low].BrushId, sources[low].FaceIndex);
    }

    public int VertexCount => Positions.Count;
    public int TriangleCount => Indices.Count / 3;

    /// <summary>
    /// Unit RGBA channel mask for a blend-map <see cref="VmapFaceLayer.WeightChannel"/> (<c>0..3</c> -&gt;
    /// R/G/B/A unit vector). Returns <see cref="Vector4.Zero"/> when <paramref name="channel"/> is outside
    /// <c>0..3</c> (the blend shader treats a zero mask as unweighted full <c>1.0</c>).
    /// </summary>
    public static Vector4 WeightChannelMask(int channel) => channel switch
    {
        0 => new Vector4(1f, 0f, 0f, 0f),
        1 => new Vector4(0f, 1f, 0f, 0f),
        2 => new Vector4(0f, 0f, 1f, 0f),
        3 => new Vector4(0f, 0f, 0f, 1f),
        _ => Vector4.Zero,
    };

    /// <summary>
    /// Compute the canonical grouping key for a base material, optional extra layers, optional blend-atlas
    /// page (<c>-1</c> when unpainted), and optional lightmap-atlas page (<c>-1</c> when vertex-lit / unmapped).
    ///
    /// Plain single-layer unpainted unmapped surfaces return <paramref name="material"/> (or empty string if null)
    /// verbatim with zero allocation. Layered stacks and atlased surfaces use non-printable ASCII separators
    /// (<c>\x1C</c>/<c>\x1D</c>/<c>\x1E</c>/<c>\x1F</c>) and <see cref="CultureInfo.InvariantCulture"/>
    /// round-trip formatting so shader names with spaces or punctuation never collide across layer boundaries
    /// and keys stay identical across locales.
    /// </summary>
    public static string ComputeStackKey(
        string material, IReadOnlyList<VmapFaceLayer>? extraLayers, int blendAtlasPage = -1,
        int lightmapAtlasPage = -1)
    {
        string baseMaterial = material ?? string.Empty;
        bool hasLayers = extraLayers is not null && extraLayers.Count > 0;
        bool hasBlendPage = blendAtlasPage >= 0;
        bool hasLightmapPage = lightmapAtlasPage >= 0;
        if (!hasLayers && !hasBlendPage && !hasLightmapPage)
            return baseMaterial;

        var sb = new StringBuilder(baseMaterial.Length + (hasLayers ? extraLayers!.Count * 64 : 16));
        sb.Append(baseMaterial);
        if (hasLayers)
        {
            for (int i = 0; i < extraLayers!.Count; i++)
            {
                VmapFaceLayer layer = extraLayers[i];
                VmapTexProjection p = layer.Projection;
                sb.Append(LayerSeparator).Append(layer.Material ?? string.Empty);
                sb.Append(CultureInfo.InvariantCulture,
                    $"{FieldSeparator}{(int)layer.Blend}{FieldSeparator}{layer.WeightChannel}");
                sb.Append(CultureInfo.InvariantCulture,
                    $"{FieldSeparator}{NormalizeZero(p.AxisU.X):R}{FieldSeparator}{NormalizeZero(p.AxisU.Y):R}{FieldSeparator}{NormalizeZero(p.AxisU.Z):R}");
                sb.Append(CultureInfo.InvariantCulture,
                    $"{FieldSeparator}{NormalizeZero(p.AxisV.X):R}{FieldSeparator}{NormalizeZero(p.AxisV.Y):R}{FieldSeparator}{NormalizeZero(p.AxisV.Z):R}");
                sb.Append(CultureInfo.InvariantCulture,
                    $"{FieldSeparator}{NormalizeZero(p.OffsetU):R}{FieldSeparator}{NormalizeZero(p.OffsetV):R}");
            }
        }
        if (hasBlendPage)
            sb.Append(CultureInfo.InvariantCulture, $"{PageSeparator}{blendAtlasPage}");
        if (hasLightmapPage)
            sb.Append(CultureInfo.InvariantCulture, $"{LightmapPageSeparator}{lightmapAtlasPage}");
        return sb.ToString();
    }

    private static float NormalizeZero(float v) => v == 0f ? 0f : v;
}

/// <summary>
/// What to include when generating geometry from a document. Different consumers want genuinely different
/// answers: the editor's view wants only the brushes belonging to the selected gametype and only their visible
/// skin, while collision wants every solid volume intact.
/// </summary>
public sealed record VmapSurfaceOptions
{
    /// <summary>Keep sky-flagged faces as drawable geometry (wireframe/Base render modes).</summary>
    public bool IncludeSky { get; init; }

    /// <summary>Bezier tessellation level.</summary>
    public int PatchSubdivisions { get; init; } = VmapGeometryBuilder.DefaultPatchSubdivisions;

    /// <summary>
    /// Inline-model indices to hide (see <see cref="VmapBrush.SubmodelIndex"/>). A compiled map carries every
    /// gametype's <c>func_wall</c> geometry at once; showing all of them at once fills the level with solid
    /// slabs belonging to modes that are not running.
    /// </summary>
    public IReadOnlySet<int>? HiddenSubmodels { get; init; }

    /// <summary>
    /// Patches to leave out by id. A patch carries no submodel index of its own (its entity lists it), so hiding
    /// a door's submodel needs this for the curved parts of the door.
    /// </summary>
    public IReadOnlySet<int>? HiddenPatches { get; init; }

    /// <summary>Draw caulk/hint/clip scaffolding volumes too (an explicit editor toggle).</summary>
    public bool IncludeToolBrushes { get; init; }

    /// <summary>
    /// Remove face area buried inside other opaque solids (see <see cref="VmapFaceCulling"/>). On for the
    /// editor's world view; off for collision, which needs whole volumes, and for single-brush picking, which
    /// has no neighbours to be buried in.
    /// </summary>
    public bool CullOccludedFaces { get; init; }

    /// <summary>
    /// The editor's live view filter — group visibility, ad-hoc hide, region (backlog F8, F9). Null for every
    /// non-editor consumer: collision wants whole volumes, and single-brush picking has no view to filter by.
    ///
    /// Kept alongside the two older fields rather than replacing them, so the fifteen callers that only ever
    /// wanted "hide these submodels" are untouched.
    /// </summary>
    public VmapVisibility? Visibility { get; init; }

    /// <summary>
    /// Blend-atlas page size in texels when packing painted faces (backlog F2). Defaults to
    /// <see cref="VmapBlendAtlas.DefaultPageSize"/>.
    /// </summary>
    public int BlendAtlasPageSize { get; init; } = VmapBlendAtlas.DefaultPageSize;

    /// <summary>
    /// Optional precomputed lightmap atlas (backlog P3). When supplied, drawable brush faces present in the
    /// atlas batch by <see cref="VmapSurface.LightmapAtlasPage"/> and emit half-texel-inset
    /// <see cref="VmapSurface.LightmapUvs"/>. Null keeps the default vertex-baked / unmapped pipeline unchanged.
    /// </summary>
    public VmapLightmapAtlas? LightmapAtlas { get; init; }

    /// <summary>Whether a brush belongs to the view these options describe.</summary>
    public bool IsBrushVisible(VmapBrush brush)
    {
        ArgumentNullException.ThrowIfNull(brush);
        if (brush.IsToolBrush && !IncludeToolBrushes)
            return false;
        if (brush.SubmodelIndex != 0 && HiddenSubmodels is not null
            && HiddenSubmodels.Contains(brush.SubmodelIndex))
            return false;
        return Visibility?.IsBrushVisible(brush) ?? true;
    }

    /// <summary>Whether a patch belongs to the view.</summary>
    public bool IsPatchVisible(VmapPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (HiddenPatches?.Contains(patch.Id) == true)
            return false;
        return Visibility?.IsPatchVisible(patch) ?? true;
    }

    /// <summary>Whether a compiled mesh belongs to the view.</summary>
    public bool IsMeshVisible(VmapMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (mesh.SubmodelIndex != 0 && HiddenSubmodels?.Contains(mesh.SubmodelIndex) == true)
            return false;
        return Visibility?.IsMeshVisible(mesh) ?? true;
    }
}

/// <summary>
/// Generates renderable geometry from a <see cref="VmapDocument"/> — the "live generation" half of the
/// truth/bake split (design doc §11.2). Brush faces become polygons via <see cref="VmapWinding"/> and are
/// triangulated and grouped by material; bezier patches are tessellated on the same grouping.
///
/// This is what makes the format self-sufficient: a <c>.map</c> import (or an edited brush) carries only
/// planes, and this turns them into something drawable without a compile step.
/// </summary>
public static class VmapGeometryBuilder
{
    /// <summary>Q3SURFACEFLAG_NODRAW — the face exists for collision/vis only and is never rendered.</summary>
    public const int SurfaceNoDraw = 0x0080;

    /// <summary>Q3SURFACEFLAG_SKY — drawn by the sky system rather than as world geometry.</summary>
    public const int SurfaceSky = 0x0004;

    /// <summary>
    /// Default bezier subdivision level, taken FROM the BSP tessellator rather than restated.
    ///
    /// The comment already claimed these matched while the numbers were 6 and 8, and the two paths draw the
    /// same patches in the same session: the compiled world at one level, the regenerated world at another.
    /// A quadratic's chords lie INSIDE its curve, so the coarser path pulls every curved surface inward —
    /// which reads as the patch being shifted or distorted next to geometry that was built against the true
    /// curve. Sharing the constant is what stops them drifting apart again.
    /// </summary>
    public const int DefaultPatchSubdivisions = Bsp.BezierPatch.Subdivisions;

    /// <summary>
    /// Build every drawable surface in the document, grouped by material.
    /// </summary>
    /// <param name="doc">The truth document.</param>
    /// <param name="includeSky">
    /// When false (the default) sky-flagged faces are dropped, because the sky is drawn by the skybox system;
    /// the editor's "Base"/wireframe render modes pass true so the sky brushes remain visible as geometry.
    /// </param>
    /// <param name="patchSubdivisions">Bezier tessellation level.</param>
    public static IReadOnlyList<VmapSurface> BuildSurfaces(
        VmapDocument doc,
        bool includeSky = false,
        int patchSubdivisions = DefaultPatchSubdivisions)
        => BuildSurfaces(doc, new VmapSurfaceOptions
        {
            IncludeSky = includeSky,
            PatchSubdivisions = patchSubdivisions,
        });

    /// <summary>
    /// Build every drawable surface, with control over which brushes participate and whether buried faces are
    /// removed. The render path wants both; collision and single-brush picking want neither.
    /// </summary>
    public static IReadOnlyList<VmapSurface> BuildSurfaces(VmapDocument doc, VmapSurfaceOptions options)
        => BuildSurfaces(doc, options, trace: false);

    // BSP overlays are drawable, but a sheet that one walks through, or a non-solid translucent surface with
    // SURF_NOLIGHTMAP, must not create an opaque wall in a static ray query.
    private static bool IsLightOverlay(int surfaceFlags, int contents)
        => VmapBrush.IsPassable(surfaceFlags, contents) || (surfaceFlags & 0x400) != 0 && (contents & 0x2000_0001) == 0x2000_0000;

    internal static IReadOnlyList<VmapSurface> BuildSurfaces(VmapDocument doc, VmapSurfaceOptions options, bool trace)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        var byMaterial = new Dictionary<string, Builder>(StringComparer.OrdinalIgnoreCase);
        bool Visible(VmapBrush b) => options.IsBrushVisible(b);

        // Faces are only hidden by solids that are themselves part of the view, so the occluder set is built
        // from the same visibility predicate the geometry is.
        VmapFaceCulling? culling = options.CullOccludedFaces ? new VmapFaceCulling(doc, Visible) : null;

        // Build the blend atlas once per surface build — zero cost when the document has no blend maps.
        VmapBlendAtlas? atlas = doc.BlendMaps.Count > 0
            ? VmapBlendAtlas.Build(doc, options.BlendAtlasPageSize > 0 ? options.BlendAtlasPageSize : VmapBlendAtlas.DefaultPageSize)
            : null;
        Dictionary<int, VmapBlendMap>? blendMapsById = null;
        if (atlas is { IsEmpty: false })
        {
            blendMapsById = new Dictionary<int, VmapBlendMap>(doc.BlendMaps.Count);
            for (int i = 0; i < doc.BlendMaps.Count; i++)
            {
                VmapBlendMap bm = doc.BlendMaps[i];
                if (bm.IsValid)
                    blendMapsById[bm.Id] = bm;
            }
        }

        VmapLightmapAtlas? lightmapAtlas = options.LightmapAtlas is { IsEmpty: false } lm ? lm : null;

        // Cutting the faces is nearly all of the work and independent per brush, so it runs on every core. The
        // pieces are then appended in document order, which keeps the output identical to a serial build.
        var brushes = new List<VmapBrush>(doc.Brushes.Count);
        foreach (VmapBrush brush in doc.Brushes)
            if (Visible(brush))
                brushes.Add(brush);
        var pieces = new List<(int Face, IReadOnlyList<Vector3> Polygon)>[brushes.Count];
        Parallel.For(0, brushes.Count, () => culling?.Fork(), (i, _, own) =>
        {
            pieces[i] = CutBrush(brushes[i], options.IncludeSky, own, trace);
            return own;
        }, static _ => { });
        for (int i = 0; i < brushes.Count; i++)
            foreach ((int face, IReadOnlyList<Vector3> polygon) in pieces[i])
                AppendPolygon(byMaterial, brushes[i].Id, face, brushes[i].Faces[face], polygon, atlas, blendMapsById,
                    lightmapAtlas);

        foreach (VmapPatch patch in doc.Patches)
        {
            // Patches had no visibility check at all: a gametype filter or a region that ignored curves would
            // look broken on any map with patch architecture, and there was nothing in a log to explain it.
            if (!options.IsPatchVisible(patch))
                continue;
            if (trace && IsLightOverlay(patch.SurfaceFlags, patch.ContentFlags)) continue;
            AppendPatch(patch, byMaterial, options.IncludeSky, options.PatchSubdivisions);
        }

        foreach (VmapMesh mesh in doc.Meshes)
        {
            if (!options.IsMeshVisible(mesh) || !mesh.IsValid || !IsDrawable(mesh.SurfaceFlags, options.IncludeSky))
                continue;
            // Leaves, glass and water let light through; terrain and crates do not.
            if (trace && (mesh.ContentFlags & 0x2000_0001) != 1)
                continue;
            AppendMesh(mesh, byMaterial);
        }

        var result = new List<VmapSurface>(byMaterial.Count);
        // Deterministic output order so two builds of the same document produce identical meshes.
        foreach (string key in byMaterial.Keys.OrderBy(k => k, StringComparer.Ordinal))
            result.Add(byMaterial[key].ToSurface());
        return result;
    }

    /// <summary>
    /// Build drawable surfaces restricted strictly to triangles whose centroids land in
    /// <paramref name="targetCells"/> at spatial grid size <paramref name="cellSize"/> (backlog P7).
    ///
    /// Pre-filters brushes and patches against the target cells' Quake-space bounds so untouched parts of the
    /// map pay zero winding or tessellation work, while scoping <see cref="VmapFaceCulling"/> to every opaque
    /// solid overlapping the candidate brushes so boundary faces cull identically to <see cref="BuildSurfaces"/>.
    /// </summary>
    public static IReadOnlyList<VmapSurface> BuildSurfacesForCells(
        VmapDocument doc,
        VmapSurfaceOptions options,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize,
        int maxParallelism = -1)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(targetCells);
        if (cellSize <= 0f || !float.IsFinite(cellSize))
            throw new ArgumentOutOfRangeException(nameof(cellSize), "Cell size must be positive and finite.");
        if (targetCells.Count == 0)
            return Array.Empty<VmapSurface>();

        // 1. Compute union AABB of targetCells (plus a small safety epsilon for boundary-flush faces).
        int minCx = int.MaxValue, minCy = int.MaxValue, minCz = int.MaxValue;
        int maxCx = int.MinValue, maxCy = int.MinValue, maxCz = int.MinValue;
        foreach ((int cx, int cy, int cz) in targetCells)
        {
            if (cx < minCx) minCx = cx;
            if (cy < minCy) minCy = cy;
            if (cz < minCz) minCz = cz;
            if (cx > maxCx) maxCx = cx;
            if (cy > maxCy) maxCy = cy;
            if (cz > maxCz) maxCz = cz;
        }

        const float candidatePad = 1f;
        var padVec = new Vector3(candidatePad);
        Vector3 unionMin = new Vector3(minCx * cellSize, minCy * cellSize, minCz * cellSize) - padVec;
        Vector3 unionMax = new Vector3((maxCx + 1) * cellSize, (maxCy + 1) * cellSize, (maxCz + 1) * cellSize) + padVec;
        Vector3 unionCenter = (unionMin + unionMax) * 0.5f;
        Vector3 unionExtent = (unionMax - unionMin) * 0.5f;

        // When targetCells has a small number of disjoint cells (e.g. a single brush moved across the map),
        // also keep individual cell boxes so brushes sitting in the gap between old and new cells are rejected
        // before building windings.
        (Vector3 Center, Vector3 Extent)[]? cellBoxes = null;
        if (targetCells.Count > 1 && targetCells.Count <= 32)
        {
            cellBoxes = new (Vector3 Center, Vector3 Extent)[targetCells.Count];
            float half = cellSize * 0.5f + candidatePad;
            var ext = new Vector3(half);
            int idx = 0;
            foreach ((int cx, int cy, int cz) in targetCells)
            {
                var c = new Vector3((cx + 0.5f) * cellSize, (cy + 0.5f) * cellSize, (cz + 0.5f) * cellSize);
                cellBoxes[idx++] = (c, ext);
            }
        }

        bool Visible(VmapBrush b) => options.IsBrushVisible(b);

        // 2. Pre-filter visible brushes overlapping targetCells and build their windings in parallel.
        var passedBox = new List<VmapBrush>();
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (!Visible(brush))
                continue;
            if (VmapIncrementalTracker.BoxIsOutsideBrush(brush, unionCenter, unionExtent, tolerance: 0.5f))
                continue;

            if (cellBoxes is not null)
            {
                bool hitsAnyCell = false;
                for (int c = 0; c < cellBoxes.Length; c++)
                {
                    if (!VmapIncrementalTracker.BoxIsOutsideBrush(brush, cellBoxes[c].Center, cellBoxes[c].Extent, tolerance: 0.5f))
                    {
                        hitsAnyCell = true;
                        break;
                    }
                }
                if (!hitsAnyCell)
                    continue;
            }

            passedBox.Add(brush);
        }

        var builtCandidates = new (bool Ok, Vector3[][] Windings, Vector3 Min, Vector3 Max, VmapDirtyRegion FaceRegion)[passedBox.Count];
        bool useParallel = passedBox.Count >= 32 && maxParallelism != 1;
        if (useParallel)
        {
            var pOpts = maxParallelism > 1 ? new ParallelOptions { MaxDegreeOfParallelism = maxParallelism } : new ParallelOptions();
            Parallel.For(0, passedBox.Count, pOpts, i =>
            {
                VmapBrush brush = passedBox[i];
                Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
                if (!TryGetWindingsBounds(windings, out Vector3 bMin, out Vector3 bMax))
                    return;
                if (!OverlapsAnyTargetCell(bMin, bMax, targetCells, cellSize, eps: 0.05f))
                    return;
                if (!TryGetTargetFacesBounds(brush, windings, options.IncludeSky, targetCells, cellSize, out Vector3 fMin, out Vector3 fMax))
                    return;
                builtCandidates[i] = (true, windings, bMin, bMax, new VmapDirtyRegion(fMin, fMax));
            });
        }
        else
        {
            for (int i = 0; i < passedBox.Count; i++)
            {
                VmapBrush brush = passedBox[i];
                Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
                if (!TryGetWindingsBounds(windings, out Vector3 bMin, out Vector3 bMax))
                    continue;
                if (!OverlapsAnyTargetCell(bMin, bMax, targetCells, cellSize, eps: 0.05f))
                    continue;
                if (!TryGetTargetFacesBounds(brush, windings, options.IncludeSky, targetCells, cellSize, out Vector3 fMin, out Vector3 fMax))
                    continue;
                builtCandidates[i] = (true, windings, bMin, bMax, new VmapDirtyRegion(fMin, fMax));
            }
        }

        var candidateBrushes = new List<(VmapBrush Brush, Vector3[][] Windings)>(passedBox.Count);
        var candidateBounds = new Dictionary<VmapBrush, (Vector3 Min, Vector3 Max)>(passedBox.Count, ReferenceEqualityComparer.Instance);
        var occluderRegions = new List<VmapDirtyRegion>(8);
        for (int i = 0; i < passedBox.Count; i++)
        {
            if (!builtCandidates[i].Ok)
                continue;
            VmapBrush brush = passedBox[i];
            candidateBrushes.Add((brush, builtCandidates[i].Windings));
            candidateBounds[brush] = (builtCandidates[i].Min, builtCandidates[i].Max);
            MergeOccluderRegion(occluderRegions, builtCandidates[i].FaceRegion);
        }

        // 3. Build occlusion culler scoped to all solids overlapping the candidate brushes' bounds,
        // reusing already-computed candidate bounds so those brushes are not wound a second time.
        VmapFaceCulling? culling = options.CullOccludedFaces && candidateBrushes.Count > 0
            ? new VmapFaceCulling(doc, Visible, occluderRegions, candidateBounds, maxParallelism)
            : null;

        // 4. Build the full blend atlas so atlas pages and UV2 slots match BuildSurfaces verbatim.
        VmapBlendAtlas? atlas = doc.BlendMaps.Count > 0
            ? VmapBlendAtlas.Build(doc, options.BlendAtlasPageSize > 0 ? options.BlendAtlasPageSize : VmapBlendAtlas.DefaultPageSize)
            : null;
        Dictionary<int, VmapBlendMap>? blendMapsById = null;
        if (atlas is { IsEmpty: false })
        {
            blendMapsById = new Dictionary<int, VmapBlendMap>(doc.BlendMaps.Count);
            for (int i = 0; i < doc.BlendMaps.Count; i++)
            {
                VmapBlendMap bm = doc.BlendMaps[i];
                if (bm.IsValid)
                    blendMapsById[bm.Id] = bm;
            }
        }

        var byMaterial = new Dictionary<string, Builder>(StringComparer.OrdinalIgnoreCase);

        // 5. Cut candidate brush faces in parallel (identical order to serial), skipping faces whose winding
        // AABB cannot reach targetCells, then emit those whose triangle centroids land in targetCells.
        if (culling is not null && candidateBrushes.Count >= 32 && maxParallelism != 1)
        {
            var cutPieces = new List<(int Face, IReadOnlyList<Vector3> Polygon)>[candidateBrushes.Count];
            var pOpts = maxParallelism > 1 ? new ParallelOptions { MaxDegreeOfParallelism = maxParallelism } : new ParallelOptions();
            Parallel.For(0, candidateBrushes.Count, pOpts, () => culling.Fork(), (bIdx, _, own) =>
            {
                (VmapBrush brush, Vector3[][] windings) = candidateBrushes[bIdx];
                cutPieces[bIdx] = CutBrushWindings(brush, windings, options.IncludeSky, own, targetCells, cellSize);
                return own;
            }, static _ => { });

            for (int bIdx = 0; bIdx < candidateBrushes.Count; bIdx++)
            {
                VmapBrush brush = candidateBrushes[bIdx].Brush;
                foreach ((int face, IReadOnlyList<Vector3> polygon) in cutPieces[bIdx])
                    AppendPolygonForCells(byMaterial, brush.Id, face, brush.Faces[face], polygon, atlas, blendMapsById,
                        targetCells, cellSize);
            }
        }
        else
        {
            for (int bIdx = 0; bIdx < candidateBrushes.Count; bIdx++)
            {
                (VmapBrush brush, Vector3[][] windings) = candidateBrushes[bIdx];
                AppendBrushWindingsForCells(
                    brush, windings, byMaterial, options.IncludeSky, culling, atlas, blendMapsById,
                    targetCells, cellSize);
            }
        }

        // 6. Pre-filter and emit visible patches overlapping targetCells.
        foreach (VmapPatch patch in doc.Patches)
        {
            if (!options.IsPatchVisible(patch))
                continue;
            if (!patch.IsValid || !IsDrawable(patch.SurfaceFlags, options.IncludeSky))
                continue;
            if (!VmapIncrementalTracker.TryGetPatchBounds(patch, out Vector3 pMin, out Vector3 pMax))
                continue;
            if (pMax.X < unionMin.X || pMin.X > unionMax.X
                || pMax.Y < unionMin.Y || pMin.Y > unionMax.Y
                || pMax.Z < unionMin.Z || pMin.Z > unionMax.Z)
                continue;
            if (!OverlapsAnyTargetCell(pMin, pMax, targetCells, cellSize, eps: 0.05f))
                continue;

            AppendPatchForCells(patch, byMaterial, options.PatchSubdivisions, targetCells, cellSize);
        }

        foreach (VmapMesh mesh in doc.Meshes)
        {
            if (!options.IsMeshVisible(mesh) || !mesh.IsValid || !IsDrawable(mesh.SurfaceFlags, options.IncludeSky)
                || !mesh.TryGetBounds(out Vector3 mMin, out Vector3 mMax)
                || !OverlapsAnyTargetCell(mMin, mMax, targetCells, cellSize, eps: 0.05f))
                continue;
            AppendMesh(mesh, byMaterial, targetCells, cellSize);
        }

        var result = new List<VmapSurface>(byMaterial.Count);
        foreach (string key in byMaterial.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            Builder builder = byMaterial[key];
            if (builder.Indices.Count > 0)
                result.Add(builder.ToSurface());
        }
        return result;
    }

    private static bool TryGetWindingsBounds(Vector3[][] windings, out Vector3 min, out Vector3 max)
    {
        bool any = false;
        Vector3 lo = default, hi = default;
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue;
            for (int v = 0; v < w.Length; v++)
            {
                Vector3 p = w[v];
                if (!any)
                {
                    lo = hi = p;
                    any = true;
                }
                else
                {
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
            }
        }
        min = lo;
        max = hi;
        return any;
    }

    private static bool OverlapsAnyTargetCell(
        Vector3 min, Vector3 max, IReadOnlySet<(int X, int Y, int Z)> targetCells, float cellSize, float eps)
    {
        var pad = new Vector3(eps);
        (int x0, int y0, int z0) = CellKey(min - pad, cellSize);
        (int x1, int y1, int z1) = CellKey(max + pad, cellSize);

        long nx = (long)x1 - x0 + 1;
        long ny = (long)y1 - y0 + 1;
        long nz = (long)z1 - z0 + 1;
        if (nx <= 0 || ny <= 0 || nz <= 0)
            return false;

        if (nx > targetCells.Count || ny > targetCells.Count || nz > targetCells.Count
            || nx * ny > targetCells.Count || nx * ny * nz > targetCells.Count)
        {
            foreach ((int tx, int ty, int tz) in targetCells)
                if (tx >= x0 && tx <= x1 && ty >= y0 && ty <= y1 && tz >= z0 && tz <= z1)
                    return true;
            return false;
        }

        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
            if (targetCells.Contains((x, y, z)))
                return true;
        return false;
    }

    /// <summary>Keep a compact set (at most 8) of merged AABB clusters covering every candidate brush.</summary>
    internal static void MergeOccluderRegion(List<VmapDirtyRegion> clusters, VmapDirtyRegion region)
    {
        const float clusterSlack = 4f;
        VmapDirtyRegion expanded = region.Expanded(clusterSlack);

        int firstHit = -1;
        for (int i = 0; i < clusters.Count; i++)
        {
            if (!clusters[i].Overlaps(expanded))
                continue;
            if (firstHit < 0)
            {
                clusters[i] = VmapDirtyRegion.Union(clusters[i], region);
                firstHit = i;
            }
            else
            {
                clusters[firstHit] = VmapDirtyRegion.Union(clusters[firstHit], clusters[i]);
                clusters.RemoveAt(i);
                i--;
            }
        }

        if (firstHit >= 0)
            return;

        if (clusters.Count < 8)
        {
            clusters.Add(region);
            return;
        }

        // Collapse into the single overall union once more than 8 disjoint clusters exist.
        VmapDirtyRegion all = region;
        for (int i = 0; i < clusters.Count; i++)
            all = VmapDirtyRegion.Union(all, clusters[i]);
        clusters.Clear();
        clusters.Add(all);
    }

    private static bool TryGetFaceBounds(Vector3[] winding, out Vector3 min, out Vector3 max)
    {
        if (winding.Length < 3)
        {
            min = max = Vector3.Zero;
            return false;
        }
        Vector3 lo = winding[0], hi = winding[0];
        for (int v = 1; v < winding.Length; v++)
        {
            Vector3 p = winding[v];
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }
        min = lo;
        max = hi;
        return true;
    }

    internal static bool TryGetTargetFacesBounds(
        VmapBrush brush,
        Vector3[][] windings,
        bool includeSky,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize,
        out Vector3 min,
        out Vector3 max)
    {
        bool any = false;
        Vector3 lo = default, hi = default;
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue;
            VmapFace face = brush.Faces[i];
            if (!IsDrawable(face.SurfaceFlags, includeSky) || VmapBrush.IsToolMaterial(face.Material))
                continue;
            if (!TryGetFaceBounds(w, out Vector3 fMin, out Vector3 fMax))
                continue;
            if (!OverlapsAnyTargetCell(fMin, fMax, targetCells, cellSize, eps: 0.05f))
                continue;
            if (!any)
            {
                lo = fMin;
                hi = fMax;
                any = true;
            }
            else
            {
                lo = Vector3.Min(lo, fMin);
                hi = Vector3.Max(hi, fMax);
            }
        }
        min = lo;
        max = hi;
        return any;
    }

    private static List<(int Face, IReadOnlyList<Vector3> Polygon)> CutBrushWindings(
        VmapBrush brush,
        Vector3[][] windings,
        bool includeSky,
        VmapFaceCulling culling,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize)
    {
        var result = new List<(int Face, IReadOnlyList<Vector3> Polygon)>(windings.Length);
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue;

            VmapFace face = brush.Faces[i];
            if (!IsDrawable(face.SurfaceFlags, includeSky))
                continue;
            if (VmapBrush.IsToolMaterial(face.Material))
                continue;
            if (TryGetFaceBounds(w, out Vector3 fMin, out Vector3 fMax)
                && !OverlapsAnyTargetCell(fMin, fMax, targetCells, cellSize, eps: 0.05f))
                continue;

            foreach (List<Vector3> fragment in culling.Subtract(brush, face.Plane, w))
                result.Add((i, fragment.ToArray()));
        }
        return result;
    }

    private static void AppendBrushWindingsForCells(
        VmapBrush brush,
        Vector3[][] windings,
        Dictionary<string, Builder> byMaterial,
        bool includeSky,
        VmapFaceCulling? culling,
        VmapBlendAtlas? atlas,
        Dictionary<int, VmapBlendMap>? blendMapsById,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize)
    {
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue;

            VmapFace face = brush.Faces[i];
            if (!IsDrawable(face.SurfaceFlags, includeSky))
                continue;
            if (VmapBrush.IsToolMaterial(face.Material))
                continue;
            if (TryGetFaceBounds(w, out Vector3 fMin, out Vector3 fMax)
                && !OverlapsAnyTargetCell(fMin, fMax, targetCells, cellSize, eps: 0.05f))
                continue;

            if (culling is null)
            {
                AppendPolygonForCells(byMaterial, brush.Id, i, face, w, atlas, blendMapsById, targetCells, cellSize);
                continue;
            }

            foreach (List<Vector3> fragment in culling.Subtract(brush, face.Plane, w))
                AppendPolygonForCells(byMaterial, brush.Id, i, face, fragment, atlas, blendMapsById, targetCells, cellSize);
        }
    }

    private static void AppendPolygonForCells(
        Dictionary<string, Builder> byMaterial,
        int brushId,
        int faceIndex,
        VmapFace face,
        IReadOnlyList<Vector3> polygon,
        VmapBlendAtlas? atlas,
        Dictionary<int, VmapBlendMap>? blendMapsById,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize)
    {
        int count = polygon.Count;
        if (count < 3)
            return;

        int triCount = count - 2;
        Span<bool> keep = triCount <= 64 ? stackalloc bool[triCount] : new bool[triCount];
        int keptCount = 0;
        Vector3 p0 = polygon[0];
        for (int v = 1; v + 1 < count; v++)
        {
            // Exact same addition order (p0 + p1 + p2) / 3f as BucketSurfaceTriangles.
            Vector3 centroid = (p0 + polygon[v + 1] + polygon[v]) / 3f;
            bool inside = targetCells.Contains(CellKey(centroid, cellSize));
            keep[v - 1] = inside;
            if (inside)
                keptCount++;
        }

        if (keptCount == 0)
            return;
        if (keptCount == triCount)
        {
            AppendPolygon(byMaterial, brushId, faceIndex, face, polygon, atlas, blendMapsById, lightmapAtlas: null);
            return;
        }

        VmapBlendMap? blendMap = null;
        int blendPage = -1;
        if (face.BlendMapId != 0
            && atlas is not null
            && blendMapsById is not null
            && blendMapsById.TryGetValue(face.BlendMapId, out VmapBlendMap? candidate)
            && candidate.IsValid
            && atlas.Slots.TryGetValue(candidate.Id, out VmapBlendAtlas.Slot slot))
        {
            blendMap = candidate;
            blendPage = slot.Page;
        }

        Builder b = Get(byMaterial, face.Material, face.SurfaceFlags,
            face.IsLayered ? face.Layers.Skip(1).ToArray() : null, blendPage, lightmapAtlasPage: -1);
        Vector3 n = face.Plane.Normal;
        VmapTexProjection proj = face.Projection.IsValid
            ? face.Projection
            : VmapTexProjection.AxialFor(n);

        b.From(brushId, faceIndex);
        Span<int> remap = count <= 64 ? stackalloc int[count] : new int[count];
        remap.Fill(-1);

        for (int v = 1; v + 1 < count; v++)
        {
            if (!keep[v - 1])
                continue;
            int i0 = EmitPolygonVertex(b, polygon, remap, 0, n, proj, blendMap, atlas);
            int i1 = EmitPolygonVertex(b, polygon, remap, v + 1, n, proj, blendMap, atlas);
            int i2 = EmitPolygonVertex(b, polygon, remap, v, n, proj, blendMap, atlas);
            b.Indices.Add(i0);
            b.Indices.Add(i1);
            b.Indices.Add(i2);
        }
    }

    private static int EmitPolygonVertex(
        Builder b,
        IReadOnlyList<Vector3> polygon,
        Span<int> remap,
        int srcIdx,
        Vector3 normal,
        VmapTexProjection proj,
        VmapBlendMap? blendMap,
        VmapBlendAtlas? atlas)
    {
        int dst = remap[srcIdx];
        if (dst >= 0)
            return dst;

        dst = b.Positions.Count;
        remap[srcIdx] = dst;
        Vector3 pos = polygon[srcIdx];
        b.Positions.Add(pos);
        b.Normals.Add(normal);
        b.Uvs.Add(proj.Evaluate(pos));
        if (blendMap is not null)
        {
            Vector2 faceUv = blendMap.Projection.Evaluate(pos);
            atlas!.TryToAtlasUv(blendMap.Id, faceUv, out _, out Vector2 atlasUv);
            b.BlendUvs.Add(atlasUv);
        }
        return dst;
    }

    private static void AppendPatchForCells(
        VmapPatch patch,
        Dictionary<string, Builder> byMaterial,
        int subdivisions,
        IReadOnlySet<(int X, int Y, int Z)> targetCells,
        float cellSize)
    {
        int patchesX = (patch.Width - 1) / 2;
        int patchesY = (patch.Height - 1) / 2;
        (int across, int down) = PatchSteps(patch, subdivisions);
        int stride = across + 1;
        int gridCount = stride * (down + 1);

        var gridPos = new Vector3[gridCount];
        var gridNorm = new Vector3[gridCount];
        var gridUv = new Vector2[gridCount];
        var remap = new int[gridCount];
        Builder? builder = null;

        for (int py = 0; py < patchesY; py++)
        for (int px = 0; px < patchesX; px++)
        {
            int col = px * 2;
            int row = py * 2;

            for (int i = 0; i <= down; i++)
            {
                float t = (float)i / down;
                for (int j = 0; j <= across; j++)
                {
                    float s = (float)j / across;

                    Vector3 pos = Vector3.Zero;
                    Vector2 uv = Vector2.Zero;
                    Vector3 dS = Vector3.Zero, dT = Vector3.Zero;

                    for (int cy = 0; cy < 3; cy++)
                    {
                        float bt = Bernstein(cy, t), dbt = BernsteinDerivative(cy, t);
                        for (int cx = 0; cx < 3; cx++)
                        {
                            int idx = (row + cy) * patch.Width + (col + cx);
                            Vector3 cp = patch.Controls[idx];
                            Vector2 cuv = patch.ControlUvs[idx];
                            float bs = Bernstein(cx, s), dbs = BernsteinDerivative(cx, s);

                            pos += cp * (bs * bt);
                            uv += cuv * (bs * bt);
                            dS += cp * (dbs * bt);
                            dT += cp * (bs * dbt);
                        }
                    }

                    Vector3 normal = Vector3.Cross(dS, dT);
                    float len = normal.Length();
                    normal = len > 1e-6f ? normal / len : Vector3.UnitZ;

                    int g = i * stride + j;
                    gridPos[g] = pos;
                    gridNorm[g] = normal;
                    gridUv[g] = uv;
                }
            }

            Array.Fill(remap, -1);

            for (int i = 0; i < down; i++)
            for (int j = 0; j < across; j++)
            {
                int v0 = i * stride + j;
                int v1 = v0 + 1;
                int v2 = v0 + stride;
                int v3 = v2 + 1;

                // Exact same triangle vertex order & centroid sum order as TessellateBiquadratic + BucketSurfaceTriangles.
                if (targetCells.Contains(CellKey((gridPos[v0] + gridPos[v2] + gridPos[v1]) / 3f, cellSize)))
                {
                    builder ??= Get(byMaterial, patch.Material, patch.SurfaceFlags);
                    builder.From(0, patch.Id);
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v0));
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v2));
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v1));
                }

                if (targetCells.Contains(CellKey((gridPos[v1] + gridPos[v2] + gridPos[v3]) / 3f, cellSize)))
                {
                    builder ??= Get(byMaterial, patch.Material, patch.SurfaceFlags);
                    builder.From(0, patch.Id);
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v1));
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v2));
                    builder.Indices.Add(EmitPatchVertex(builder, gridPos, gridNorm, gridUv, remap, v3));
                }
            }
        }
    }

    private static int EmitPatchVertex(
        Builder b, Vector3[] gridPos, Vector3[] gridNorm, Vector2[] gridUv, int[] remap, int srcIdx)
    {
        int dst = remap[srcIdx];
        if (dst >= 0)
            return dst;

        dst = b.Positions.Count;
        remap[srcIdx] = dst;
        b.Positions.Add(gridPos[srcIdx]);
        b.Normals.Add(gridNorm[srcIdx]);
        b.Uvs.Add(gridUv[srcIdx]);
        return dst;
    }

    /// <summary>The visible pieces of every drawable face of a brush, with the face each belongs to.</summary>
    private static List<(int Face, IReadOnlyList<Vector3> Polygon)> CutBrush(
        VmapBrush brush, bool includeSky, VmapFaceCulling? culling, bool trace)
    {
        var pieces = new List<(int, IReadOnlyList<Vector3>)>();
        // Light passes a brush that one walks through: a sheet of light, a grate, water.
        if (trace && brush.ContentFlags != 0 && (brush.ContentFlags & 1) == 0)
            return pieces;

        Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
        for (int i = 0; i < windings.Length; i++)
        {
            Vector3[] w = windings[i];
            if (w.Length < 3)
                continue; // bevel plane or fully-clipped face: contributes no surface

            VmapFace face = brush.Faces[i];
            if (trace && IsLightOverlay(face.SurfaceFlags, face.ContentFlags)) continue;
            if (!IsDrawable(face.SurfaceFlags, includeSky))
                continue;
            // Also skip the invisible shader families. A compiled map's brushes carry caulk, noshader and
            // common/* sides that q3map2 never emits as surfaces; drawing them buries the level inside its own
            // sealing shell and multiplies the draw count for geometry nobody can see.
            if (VmapBrush.IsToolMaterial(face.Material))
                continue;

            if (culling is null)
            {
                pieces.Add((i, w));
                continue;
            }

            // The culler reuses the list it returns, but not the polygons in it.
            foreach (List<Vector3> fragment in culling.Subtract(brush, face.Plane, w))
                pieces.Add((i, fragment));
        }
        return pieces;
    }

    /// <summary>Emit one convex polygon of a face as a fan-triangulated run of vertices.</summary>
    private static void AppendPolygon(
        Dictionary<string, Builder> byMaterial, int brushId, int faceIndex, VmapFace face,
        IReadOnlyList<Vector3> polygon, VmapBlendAtlas? atlas, Dictionary<int, VmapBlendMap>? blendMapsById,
        VmapLightmapAtlas? lightmapAtlas)
    {
        if (polygon.Count < 3)
            return;

        VmapBlendMap? blendMap = null;
        int blendPage = -1;
        if (face.BlendMapId != 0
            && atlas is not null
            && blendMapsById is not null
            && blendMapsById.TryGetValue(face.BlendMapId, out VmapBlendMap? candidate)
            && candidate.IsValid
            && atlas.Slots.TryGetValue(candidate.Id, out VmapBlendAtlas.Slot slot))
        {
            blendMap = candidate;
            blendPage = slot.Page;
        }

        int lightmapPage = -1;
        if (lightmapAtlas is not null
            && lightmapAtlas.Slots.TryGetValue((brushId, faceIndex), out VmapLightmapAtlas.Slot lmSlot)
            && lmSlot.Page >= 0
            && lmSlot.Page < lightmapAtlas.PageCount)
        {
            lightmapPage = lmSlot.Page;
        }

        Builder b = Get(byMaterial, face.Material, face.SurfaceFlags,
            face.IsLayered ? face.Layers.Skip(1).ToArray() : null, blendPage, lightmapPage);
        b.From(brushId, faceIndex);
        int baseIndex = b.Positions.Count;
        Vector3 n = face.Plane.Normal;
        VmapTexProjection proj = face.Projection.IsValid
            ? face.Projection
            : VmapTexProjection.AxialFor(n);

        for (int v = 0; v < polygon.Count; v++)
        {
            Vector3 pos = polygon[v];
            b.Positions.Add(pos);
            b.Normals.Add(n);
            b.Uvs.Add(proj.Evaluate(pos));
            if (blendMap is not null)
            {
                Vector2 faceUv = blendMap.Projection.Evaluate(pos);
                atlas!.TryToAtlasUv(blendMap.Id, faceUv, out _, out Vector2 atlasUv);
                b.BlendUvs.Add(atlasUv);
            }
            if (lightmapPage >= 0)
            {
                lightmapAtlas!.TryToAtlasUv(brushId, faceIndex, pos, out _, out Vector2 lmUv);
                b.LightmapUvs.Add(lmUv);
            }
        }

        // Fan-triangulate the convex polygon, REVERSING the winding. VmapWinding yields vertices
        // counter-clockwise seen from outside; compiled Q3 faces are the other way round, and that is the
        // order the renderer treats as front-facing (measured: stormkeep's BSP faces wind opposed to their
        // own vertex normals 19611 times against 52). Emitting the natural order instead makes every brush
        // face back-facing, so the level renders inside out — near walls vanish and you see through them to
        // whatever is behind, which is exactly what a hole in the floor looks like.
        for (int v = 1; v + 1 < polygon.Count; v++)
        {
            b.Indices.Add(baseIndex);
            b.Indices.Add(baseIndex + v + 1);
            b.Indices.Add(baseIndex + v);
        }
    }

    /// <summary>Copy a compiled mesh, whole or only the triangles whose centre lies in the wanted cells.</summary>
    private static void AppendMesh(VmapMesh mesh, Dictionary<string, Builder> byMaterial,
        IReadOnlySet<(int X, int Y, int Z)>? cells = null, float cellSize = 0f)
    {
        Builder b = Get(byMaterial, mesh.Material, mesh.SurfaceFlags);
        b.From(0, -1);
        int baseIndex = b.Positions.Count;
        b.Positions.AddRange(mesh.Positions);
        b.Normals.AddRange(mesh.Normals);
        b.Uvs.AddRange(mesh.Uvs);
        for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
        {
            int i0 = mesh.Indices[i], i1 = mesh.Indices[i + 1], i2 = mesh.Indices[i + 2];
            if (cells is not null
                && !cells.Contains(CellKey((mesh.Positions[i0] + mesh.Positions[i1] + mesh.Positions[i2]) / 3f, cellSize)))
                continue;
            b.Indices.Add(baseIndex + i0);
            b.Indices.Add(baseIndex + i1);
            b.Indices.Add(baseIndex + i2);
        }
    }

    private static void AppendPatch(VmapPatch patch, Dictionary<string, Builder> byMaterial, bool includeSky, int subdivisions)
    {
        if (!patch.IsValid || !IsDrawable(patch.SurfaceFlags, includeSky))
            return;

        Builder b = Get(byMaterial, patch.Material, patch.SurfaceFlags);
        b.From(0, patch.Id);
        int patchesX = (patch.Width - 1) / 2;
        int patchesY = (patch.Height - 1) / 2;
        (int across, int down) = PatchSteps(patch, subdivisions);

        for (int py = 0; py < patchesY; py++)
        for (int px = 0; px < patchesX; px++)
            TessellateBiquadratic(patch, px * 2, py * 2, across, down, b);
    }

    /// <summary>
    /// The steps each control block of <paramref name="patch"/> is cut into along its columns and its rows: one
    /// along a direction in which the surface runs straight, <paramref name="subdivisions"/> along one in which it
    /// bends. Most curves are pipes and arches, which bend one way only; cutting them both ways draws eight times
    /// the triangles for the same shape, normals and texture.
    /// </summary>
    public static (int Across, int Down) PatchSteps(VmapPatch patch, int subdivisions = DefaultPatchSubdivisions)
    {
        ArgumentNullException.ThrowIfNull(patch);
        int steps = Math.Max(1, subdivisions);
        return steps == 1 ? (1, 1) : (RunsStraight(patch, true) ? 1 : steps, RunsStraight(patch, false) ? 1 : steps);
    }

    private static bool RunsStraight(VmapPatch patch, bool across)
    {
        int count = across ? patch.Width : patch.Height, lines = across ? patch.Height : patch.Width;
        int Index(int along, int line) => across ? line * patch.Width + along : along * patch.Width + line;

        for (int line = 0; line < lines; line++)
            for (int i = 0; i + 2 < count; i += 2)
            {
                int a = Index(i, line), m = Index(i + 1, line), b = Index(i + 2, line);
                if (Vector3.DistanceSquared(patch.Controls[m], (patch.Controls[a] + patch.Controls[b]) * .5f) > 1e-4f
                    || Vector2.DistanceSquared(patch.ControlUvs[m], (patch.ControlUvs[a] + patch.ControlUvs[b]) * .5f) > 1e-6f)
                    return false;
            }

        // Straight lines can still turn from one end to the other, as the slats of a twisted ramp do.
        for (int line = 0; line + 2 < lines; line += 2)
            for (int i = 0; i + 2 < count; i += 2)
                for (int k = 0; k <= 4; k++)
                {
                    Vector3 from = Normal(i, line, 0, k * .25f), to = Normal(i, line, 1, k * .25f);
                    if (from != Vector3.Zero && to != Vector3.Zero && Vector3.Dot(from, to) < .9998f)
                        return false;
                }
        return true;

        Vector3 Normal(int along, int line, float s, float t)
        {
            Vector3 ds = Vector3.Zero, dt = Vector3.Zero;
            for (int j = 0; j < 3; j++)
                for (int i = 0; i < 3; i++)
                {
                    Vector3 p = patch.Controls[Index(along + i, line + j)];
                    ds += p * (BernsteinDerivative(i, s) * Bernstein(j, t));
                    dt += p * (Bernstein(i, s) * BernsteinDerivative(j, t));
                }
            Vector3 n = Vector3.Cross(ds, dt);
            float length = n.Length();
            return length > 1e-6f ? n / length : Vector3.Zero;
        }
    }

    /// <summary>
    /// Tessellate one 3x3 biquadratic bezier control block into a (down+1)x(across+1) vertex grid. Standard Quake 3
    /// patch evaluation: quadratic Bernstein basis in both parameters.
    /// </summary>
    private static void TessellateBiquadratic(VmapPatch patch, int col, int row, int across, int down, Builder b)
    {
        int baseIndex = b.Positions.Count;
        int stride = across + 1;

        for (int i = 0; i <= down; i++)
        {
            float t = (float)i / down;
            for (int j = 0; j <= across; j++)
            {
                float s = (float)j / across;

                Vector3 pos = Vector3.Zero;
                Vector2 uv = Vector2.Zero;
                Vector3 dS = Vector3.Zero, dT = Vector3.Zero;

                for (int cy = 0; cy < 3; cy++)
                {
                    float bt = Bernstein(cy, t), dbt = BernsteinDerivative(cy, t);
                    for (int cx = 0; cx < 3; cx++)
                    {
                        int idx = (row + cy) * patch.Width + (col + cx);
                        Vector3 cp = patch.Controls[idx];
                        Vector2 cuv = patch.ControlUvs[idx];
                        float bs = Bernstein(cx, s), dbs = BernsteinDerivative(cx, s);

                        pos += cp * (bs * bt);
                        uv += cuv * (bs * bt);
                        dS += cp * (dbs * bt);
                        dT += cp * (bs * dbt);
                    }
                }

                Vector3 normal = Vector3.Cross(dS, dT);
                float len = normal.Length();
                normal = len > 1e-6f ? normal / len : Vector3.UnitZ;

                b.Positions.Add(pos);
                b.Normals.Add(normal);
                b.Uvs.Add(uv);
            }
        }

        for (int i = 0; i < down; i++)
        for (int j = 0; j < across; j++)
        {
            int v0 = baseIndex + i * stride + j;
            int v1 = v0 + 1;
            int v2 = v0 + stride;
            int v3 = v2 + 1;
            b.Indices.Add(v0); b.Indices.Add(v2); b.Indices.Add(v1);
            b.Indices.Add(v1); b.Indices.Add(v2); b.Indices.Add(v3);
        }
    }

    /// <summary>Quadratic Bernstein basis B_i(x) for i in 0..2.</summary>
    private static float Bernstein(int i, float x) => i switch
    {
        0 => (1f - x) * (1f - x),
        1 => 2f * x * (1f - x),
        _ => x * x,
    };

    /// <summary>Derivative of <see cref="Bernstein"/>, for the patch surface normal.</summary>
    private static float BernsteinDerivative(int i, float x) => i switch
    {
        0 => 2f * x - 2f,
        1 => 2f - 4f * x,
        _ => 2f * x,
    };

    private static bool IsDrawable(int surfaceFlags, bool includeSky)
    {
        if ((surfaceFlags & SurfaceNoDraw) != 0)
            return false;
        if (!includeSky && (surfaceFlags & SurfaceSky) != 0)
            return false;
        return true;
    }

    /// <summary>
    /// Spatial cell coordinate for a Quake-space position at the given cell edge length.
    /// Shared by <c>VmapMapBuilder</c> and unit tests so spatial bucketing has one single definition.
    /// </summary>
    public static (int X, int Y, int Z) CellKey(Vector3 quakePosition, float cellSize) => (
        (int)MathF.Floor(quakePosition.X / cellSize),
        (int)MathF.Floor(quakePosition.Y / cellSize),
        (int)MathF.Floor(quakePosition.Z / cellSize));

    /// <summary>
    /// Partition every triangle of <paramref name="surface"/> into <paramref name="cells"/> by triangle
    /// centroid spatial cell (<see cref="CellKey"/>) and then by full material-stack key
    /// (<see cref="VmapSurface.StackKey"/>, case-insensitive).
    /// </summary>
    public static void BucketSurfaceTriangles<TBucket>(
        Dictionary<(int X, int Y, int Z), Dictionary<string, TBucket>> cells,
        VmapSurface surface,
        float cellSize,
        Func<VmapSurface, TBucket> createBucket,
        Action<TBucket, VmapSurface, int, int, int> addTriangle)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(createBucket);
        ArgumentNullException.ThrowIfNull(addTriangle);

        string stackKey = surface.StackKey;
        for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
        {
            int i0 = surface.Indices[i], i1 = surface.Indices[i + 1], i2 = surface.Indices[i + 2];
            Vector3 p0 = surface.Positions[i0], p1 = surface.Positions[i1], p2 = surface.Positions[i2];

            (int X, int Y, int Z) cellKey = CellKey((p0 + p1 + p2) / 3f, cellSize);
            if (!cells.TryGetValue(cellKey, out Dictionary<string, TBucket>? byStack))
            {
                byStack = new Dictionary<string, TBucket>(StringComparer.OrdinalIgnoreCase);
                cells[cellKey] = byStack;
            }
            if (!byStack.TryGetValue(stackKey, out TBucket? bucket))
            {
                bucket = createBucket(surface);
                byStack[stackKey] = bucket;
            }

            addTriangle(bucket, surface, i0, i1, i2);
        }
    }

    private static Builder Get(Dictionary<string, Builder> map, string material, int surfaceFlags)
        => Get(map, material, surfaceFlags, null, -1, -1);

    /// <summary>
    /// The accumulator for a material, or for a material PLUS a layer stack, optional blend-atlas page, and
    /// optional lightmap-atlas page.
    ///
    /// The key carries the stack and atlas pages because two faces sharing a base material but differing above
    /// it — or sampling different blend/lightmap pages — cannot share a mesh surface: they resolve to different
    /// GPU materials. Keying on the base alone would merge them and whichever face was seen first would decide
    /// how both looked.
    /// </summary>
    private static Builder Get(
        Dictionary<string, Builder> map, string material, int surfaceFlags,
        IReadOnlyList<VmapFaceLayer>? extra, int blendAtlasPage, int lightmapAtlasPage)
    {
        string baseMaterial = material ?? string.Empty;
        int bPage = blendAtlasPage >= 0 ? blendAtlasPage : -1;
        int lmPage = lightmapAtlasPage >= 0 ? lightmapAtlasPage : -1;
        string key = VmapSurface.ComputeStackKey(baseMaterial, extra, bPage, lmPage);
        if (!map.TryGetValue(key, out Builder? b))
        {
            b = new Builder(baseMaterial, key, extra, bPage, lmPage);
            map[key] = b;
        }
        b.SurfaceFlags |= surfaceFlags;
        return b;
    }

    /// <summary>Mutable accumulator behind the immutable <see cref="VmapSurface"/> hand-off.</summary>
    private sealed class Builder
    {
        public Builder(
            string material, string stackKey, IReadOnlyList<VmapFaceLayer>? extra = null,
            int blendAtlasPage = -1, int lightmapAtlasPage = -1)
        {
            Material = material;
            StackKey = stackKey;
            ExtraLayers = extra ?? Array.Empty<VmapFaceLayer>();
            BlendAtlasPage = blendAtlasPage;
            LightmapAtlasPage = lightmapAtlasPage;
        }

        public string Material { get; }
        public string StackKey { get; }
        public IReadOnlyList<VmapFaceLayer> ExtraLayers { get; }
        public int BlendAtlasPage { get; }
        public int LightmapAtlasPage { get; }
        public int SurfaceFlags { get; set; }
        public List<Vector3> Positions { get; } = new();
        public List<Vector3> Normals { get; } = new();
        public List<Vector2> Uvs { get; } = new();
        public List<Vector2> BlendUvs { get; } = new();
        public List<Vector2> LightmapUvs { get; } = new();
        public List<int> Indices { get; } = new();
        private readonly List<(int FirstVertex, int BrushId, int FaceIndex)> _sources = new();

        /// <summary>Name the face that the vertices added from here on belong to.</summary>
        public void From(int brushId, int faceIndex)
        {
            if (_sources.Count > 0)
            {
                var last = _sources[^1];
                if (last.BrushId == brushId && last.FaceIndex == faceIndex) return;
                if (last.FirstVertex == Positions.Count) _sources.RemoveAt(_sources.Count - 1);
            }
            _sources.Add((Positions.Count, brushId, faceIndex));
        }

        public VmapSurface ToSurface()
        {
            var s = new VmapSurface
            {
                Material = Material,
                ExtraLayers = ExtraLayers,
                BlendAtlasPage = BlendAtlasPage,
                LightmapAtlasPage = LightmapAtlasPage,
                StackKey = StackKey,
                SurfaceFlags = SurfaceFlags,
            };
            s.Positions.AddRange(Positions);
            s.Normals.AddRange(Normals);
            s.Uvs.AddRange(Uvs);
            if (BlendUvs.Count > 0)
                s.BlendUvs.AddRange(BlendUvs);
            if (LightmapUvs.Count > 0)
                s.LightmapUvs.AddRange(LightmapUvs);
            s.Indices.AddRange(Indices);
            s.Sources.AddRange(_sources);
            return s;
        }
    }
}
