using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;
using VortexArena.Engine.Collision;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game;

/// <summary>
/// Turns a parsed <see cref="BspData"/> (the Godot-free IBSP loader output) into Godot scene geometry
/// and an engine <see cref="CollisionWorld"/>. Four products:
///
///  * <see cref="BuildMap"/>       — render geometry: an <see cref="ArrayMesh"/> surface per material
///    (texture + lightmap page), textured via the <see cref="AssetSystem"/> material facade, with
///    bezier patches tessellated (<see cref="BezierPatch"/>) and lightmaps wired as UV2 + a lightmap
///    <see cref="ShaderMaterial"/>.
///  * <see cref="BuildCollision"/> — the brush set fed to the trace service (Quake coords, contentflags),
///    plus a secondary Godot <see cref="StaticBody3D"/> trimesh for engine-physics needs.
///  * <see cref="SpawnPoints"/>    — info_player_* spawn entities parsed from the entity lump.
///  * <see cref="BuildWorldspawn"/>— fog/gravity/sky keys from the worldspawn entity.
///
/// Render geometry is converted to Godot's Y-up space at the vertex level (<see cref="Coords.ToGodot"/>);
/// collision stays in Quake space because the whole sim/trace stack runs in Quake coords.
/// </summary>
public static class MapLoader
{
    /// <summary>(F3-A) <c>r_shadow_world_casts</c>: may world geometry cast into dynamic-light shadow
    /// maps? Read once per map build, not per frame — a change needs a map reload, which is the honest
    /// cost of flipping every world cell between caster and non-caster.</summary>
    /// <summary>(F9 wiring) <c>r_subdivisions_tolerance</c>: max allowed curve sag in world units (DP default
    /// 4; the menu offers 2..16). Read at map build - a change needs a map reload, and both the render and
    /// collision tessellations read it through here so they can never disagree.</summary>
    internal static float ReadSubdivisionTolerance() => SubdivisionTolerance();
    internal static float ReadCellSize(BspData bsp) => ResolveCellSize(bsp);

    private static float SubdivisionTolerance()
    {
        string s = VortexArena.Game.Menu.MenuState.Cvars.GetString("r_subdivisions_tolerance");
        if (string.IsNullOrWhiteSpace(s))
            return 4f;
        float v = VortexArena.Game.Menu.MenuState.Cvars.GetFloat("r_subdivisions_tolerance");
        return v <= 0f ? 4f : v;
    }

    private static bool WorldCastsShadows()
    {
        string s = VortexArena.Game.Menu.MenuState.Cvars.GetString("r_shadow_world_casts");
        return !string.IsNullOrWhiteSpace(s) && VortexArena.Game.Menu.MenuState.Cvars.GetFloat("r_shadow_world_casts") != 0f;
    }

    // -------------------------------------------------------------------------------------------------
    //  Render geometry
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Identifies one ArrayMesh surface. Faces are grouped by their texture (so each surface gets one
    /// material) AND their lightmap page (a lightmapped surface needs its page's texture baked into a
    /// per-page <see cref="ShaderMaterial"/>; faces that share a texture but land on different pages must
    /// therefore split). Keep water faces separate until WaterRenderer groups coplanar surfaces.
    /// Solarium uses the same texture at different heights within a single cell.
    /// </summary>
    internal readonly record struct SurfaceKey(int TextureIndex, int LightmapIndex, int WaterFace = -1)
    {
        public SurfaceKey MaterialKey => new(TextureIndex, LightmapIndex);
    }

    /// <summary>
    /// Sentinel <see cref="SurfaceKey.LightmapIndex"/> for a q3map2 <i>vertex-lit</i> surface — a face with a
    /// negative lightmap index (e.g. -3) and no <c>.shader</c> entry, which DP shades from the per-vertex RGB
    /// (MODE_VERTEXCOLOR) rather than a lightmap page. Kept distinct from -1 (truly unlit / shader-owned) so
    /// these faces bucket into their own vertex-color material with a packed COLOR array.
    /// </summary>
    private const int VertexLitKey = -2;

    /// <summary>
    /// Sentinel <see cref="SurfaceKey.LightmapIndex"/> for a lightmapped surface AFTER the atlas regroup
    /// (§12.5 R5b): every per-page bucket merges onto this one key per texture (UV2s already remapped into
    /// atlas space), so lightmapped materials/draw-surfaces no longer multiply by page count.
    /// </summary>
    private const int AtlasLitKey = -4;

    /// <summary>Base sentinel <see cref="SurfaceKey.TextureIndex"/> for <see cref="WorldMegaBatch"/> merged surfaces.</summary>
    private const int MegaKeyBase = -10000;

    /// <summary>
    /// World-space cell edge (Quake units) for the frustum-culling split (§12.5 R5a). 1024 qu ≈ a large room:
    /// big enough that cells×materials stays in the low hundreds of draw surfaces, small enough that looking
    /// at a wall culls most of the map. Triangles are binned by centroid; a tri spanning a border lands in
    /// exactly one cell (no seams — geometry is unchanged, only its mesh grouping).
    /// </summary>
    private const float WorldCellSizeDefault = 1024f;

    /// <summary>
    /// (§12.5) Resolve the spatial-cell edge length for this map. Default is the fixed
    /// <see cref="WorldCellSizeDefault"/> (1024) — today's behavior, unchanged. With <c>r_world_cell_adaptive 1</c>
    /// it scales to the map's size so the cell COUNT (and thus draw-call count) stays bounded: small/enclosed maps
    /// get finer cells (more PVS/frustum culling), large/open maps stay coarse (protecting draw calls — where a
    /// fixed small size would regress). <c>r_world_cell_div</c> is roughly "cells along the longest axis";
    /// <c>r_world_cell_min</c>/<c>_max</c> clamp it. Read once at map load (a build-time mesh parameter — changing
    /// it needs a map reload). Falls back to the default if the cvar store isn't up (e.g. a non-client build).
    /// </summary>
    internal static float ResolveStageCellSize(BspData bsp) => ResolveCellSize(bsp);

    private static float ResolveCellSize(BspData bsp)
    {
        var cv = VortexArena.Game.Menu.MenuState.Cvars;
        if (cv is null)
            return WorldCellSizeDefault;
        float fixedSize = cv.GetFloat("r_world_cell_size");
        if (fixedSize < 64f)
            fixedSize = WorldCellSizeDefault;        // unset / garbage → default
        if (cv.GetFloat("r_world_cell_adaptive") == 0f)
            return fixedSize;

        float div = cv.GetFloat("r_world_cell_div"); if (div < 1f) div = 8f;
        float lo = cv.GetFloat("r_world_cell_min");  if (lo < 64f) lo = 256f;
        float hi = cv.GetFloat("r_world_cell_max");  if (hi < lo) hi = 4096f;
        if (bsp.Models.Length == 0)
            return fixedSize;
        BspModel world = bsp.Models[0];               // worldspawn bounds (Quake; max-axis is swap-invariant)
        float ext = MathF.Max(world.Maxs.X - world.Mins.X,
                    MathF.Max(world.Maxs.Y - world.Mins.Y, world.Maxs.Z - world.Mins.Z));
        return ext > 0f ? Math.Clamp(ext / div, lo, hi) : fixedSize;
    }

    /// <summary>One spatial cell of the split world mesh, keyed by floor(centroid / cell size).</summary>
    /// <summary>A world cell. <paramref name="Level"/> 0 is the grid the map is split on; a cell of level n
    /// is 2^n grid cells on a side and holds the surfaces too small to be worth a draw call per grid cell
    /// (<see cref="CoalesceSmallSurfaces"/>).</summary>
    internal readonly record struct CellKey(int X, int Y, int Z, int Level = 0);

    /// <summary>
    /// The packed lightmap (+ deluxe) atlas (§12.5 R5b): one texture holding every USED page in a uniform
    /// grid with replicated-edge gutters (bilinear sampling at a page border reads the same texels the
    /// standalone page's CLAMP would — no bleed between unrelated pages), plus each page's UV2 transform.
    /// </summary>
    internal sealed class LightmapAtlas
    {
        public Texture2D Lightmap = null!;
        public Texture2D? Deluxe;
        public Texture2D? DeluxeTangent;
        public byte[]? DeluxeRawBytes;
        public int AtlasWidth;
        public int AtlasHeight;
        public readonly HashSet<int> TangentDeluxeBlocked = new();
        public readonly Dictionary<int, (Vector2 Offset, Vector2 Scale)> PageUv = new();
        public int PageCount => PageUv.Count;
        public bool CanUseTangentDeluxe(int textureIndex) => DeluxeTangent is not null && !TangentDeluxeBlocked.Contains(textureIndex);
    }

    /// <summary>Per-surface accumulation buffers (Quake-space positions; converted at pack time).</summary>
    internal sealed class SurfaceBuilder
    {
        public readonly List<Vector3> Positions = new();
        public readonly List<Vector3> Normals = new();
        public readonly List<Vector2> Uvs = new();
        public readonly List<Vector2> Uv2 = new();   // lightmap UVs (only meaningful for lightmapped surfaces)
        public readonly List<Color> Colors = new();  // per-vertex RGBA (only packed for vertex-lit surfaces)
        public readonly List<int> Indices = new();

        /// <summary>(§12.8) Source BSP face index per TRIANGLE (parallel to <see cref="Indices"/>/3, same order),
        /// so the cell regroup can union each triangle's face → PVS-cluster set (lump-5 leaffaces) into its cell.
        /// Appended one entry per complete triangle by the face/patch appenders.</summary>
        public readonly List<int> TriangleFaces = new();

        /// <summary>Optional precomputed tangents + per-vertex custom attributes for <see cref="WorldMegaBatch"/>.</summary>
        public List<float>? Tangents;
        public List<float>? Custom0;
        public List<float>? Custom1;
    }

    /// <summary>
    /// Build the map's render geometry. Renderable faces (polygon/mesh + tessellated bezier patches) are
    /// grouped into surfaces keyed by texture+lightmap; each surface becomes one <see cref="ArrayMesh"/>
    /// surface with its material assigned via the <paramref name="assets"/> facade. Faces flagged nodraw,
    /// sky-with-no-surface, or flares are skipped.
    ///
    /// <paramref name="mapName"/> (e.g. "maps/foo" or just "foo") is used only for the external-lightmap
    /// fallback (<c>lm_NNNN</c>) when the BSP carries no internal lightmap pages; pass empty to disable it.
    ///
    /// <paramref name="droppedSubmodels"/> (optional) names inline-model indices the active gametype filters
    /// out (see <see cref="VortexArena.Engine.Collision.MapEntityFilter.DroppedSubmodels"/>): the faces owned by
    /// those <c>"*N"</c> brush entities are skipped so a gametype-conditional barrier doesn't render in a
    /// gametype it doesn't belong to. Null/empty → render every face (prior behavior).
    /// </summary>
    /// <param name="separateSubmodels">Inline models already built as individual presentation nodes.</param>
    /// <summary>Pre-decoded external lightmap + deluxemap CPU images and GPU atlas prepared off-thread.</summary>
    public sealed class PreparedLightmapPages
    {
        internal readonly bool Deluxe;
        internal readonly Dictionary<int, Image> Pages;
        internal readonly Dictionary<int, Image> DeluxePages;
        internal readonly Image? PackedAtlasImage;
        internal readonly Image? PackedDeluxeImage;
        internal readonly ImageTexture? PackedAtlasTexture;
        internal readonly ImageTexture? PackedDeluxeTexture;
        internal readonly Dictionary<int, (Vector2 Offset, Vector2 Scale)>? PackedPageUv;
        internal PreparedLightmapPages(
            bool deluxe,
            Dictionary<int, Image> pages,
            Dictionary<int, Image> deluxePages,
            Image? packedAtlasImage = null,
            Image? packedDeluxeImage = null,
            Dictionary<int, (Vector2 Offset, Vector2 Scale)>? packedPageUv = null,
            ImageTexture? packedAtlasTexture = null,
            ImageTexture? packedDeluxeTexture = null)
        {
            Deluxe = deluxe;
            Pages = pages;
            DeluxePages = deluxePages;
            PackedAtlasImage = packedAtlasImage;
            PackedDeluxeImage = packedDeluxeImage;
            PackedPageUv = packedPageUv;
            PackedAtlasTexture = packedAtlasTexture;
            PackedDeluxeTexture = packedDeluxeTexture;
        }
    }

    /// <summary>
    /// Pure-C# + lightmap-atlas world geometry prepared off-thread (faces, bezier patch tessellations,
    /// conservative occluder vertex/index soup, lightmap atlas, PVS face-cluster sets, and spatial cell regroup)
    /// so <see cref="BuildMap"/> can jump straight to material resolution and <see cref="ArrayMesh"/> submission.
    /// </summary>
    public sealed class PreparedWorldGeometry
    {
        internal readonly bool Deluxe;
        internal readonly IReadOnlySet<int> SeparateSubmodels;
        internal readonly List<int> PortalFaces;
        internal readonly Dictionary<int, List<int>> CameraFaces;
        internal readonly List<int> DecorFaces;
        internal readonly Vector3[]? OccluderVerts;
        internal readonly int[]? OccluderIndices;
        internal readonly LightmapAtlas? Atlas;
        internal readonly VortexArena.Formats.Bsp.BspPvs Pvs;
        internal readonly int[][]? FaceClusters;
        internal readonly float CellSize;
        internal readonly Dictionary<CellKey, HashSet<int>> CellClusters;
        internal readonly Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> Cells;
        internal readonly bool Precoalesced;
        internal readonly int CoalescedCount;
        internal readonly int CoalescedMergeBelow;
        internal readonly List<(CellKey Cell, int StartJob, int JobCount)>? PrepackedCellOrder;
        internal readonly SurfaceKey[]? PrepackedKeys;
        internal readonly PackedSurfaceData[]? PrepackedSurfaces;
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<SurfaceKey, Material> PrebuiltMaterials = new();
        internal bool MegaBatchAttempted;
        internal WorldMegaBatch.Plan? PrebuiltMegaPlan;

        internal PreparedWorldGeometry(
            bool deluxe,
            IReadOnlySet<int> separateSubmodels,
            List<int> portalFaces,
            Dictionary<int, List<int>> cameraFaces,
            List<int> decorFaces,
            Vector3[]? occluderVerts,
            int[]? occluderIndices,
            LightmapAtlas? atlas,
            VortexArena.Formats.Bsp.BspPvs pvs,
            int[][]? faceClusters,
            float cellSize,
            Dictionary<CellKey, HashSet<int>> cellClusters,
            Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
            bool precoalesced = false,
            int coalescedCount = 0,
            int coalescedMergeBelow = 0,
            List<(CellKey Cell, int StartJob, int JobCount)>? prepackedCellOrder = null,
            SurfaceKey[]? prepackedKeys = null,
            PackedSurfaceData[]? prepackedSurfaces = null)
        {
            Deluxe = deluxe;
            SeparateSubmodels = separateSubmodels;
            PortalFaces = portalFaces;
            CameraFaces = cameraFaces;
            DecorFaces = decorFaces;
            OccluderVerts = occluderVerts;
            OccluderIndices = occluderIndices;
            Atlas = atlas;
            Pvs = pvs;
            FaceClusters = faceClusters;
            CellSize = cellSize;
            CellClusters = cellClusters;
            Cells = cells;
            Precoalesced = precoalesced;
            CoalescedCount = coalescedCount;
            CoalescedMergeBelow = coalescedMergeBelow;
            PrepackedCellOrder = prepackedCellOrder;
            PrepackedKeys = prepackedKeys;
            PrepackedSurfaces = prepackedSurfaces;
        }
    }

    /// <summary>
    /// Pre-decode all external <c>lm_NNNN</c> lightmap (and deluxe) pages in parallel off-thread right after
    /// BSP parse, pack + gutter-blit the combined atlas(es), and upload their GPU textures off-thread so
    /// <see cref="BuildMap"/> can skip file I/O, JPEG/TGA decoding, atlas blitting, and GPU upload during
    /// <c>map.lightmap-atlas</c>. Returns null for internal-lightmap maps or maps with no lightmapped faces.
    /// </summary>
    public static PreparedLightmapPages? PreloadExternalLightmaps(BspData bsp, AssetSystem assets, string mapName, int maxDop = -1)
    {
        if (bsp is null || assets is null || assets.LoadImageCache is not null || bsp.Lightmaps.Length > 0 || string.IsNullOrEmpty(mapName))
            return null;

        bool deluxe = EffectiveDeluxemapped(bsp, assets, mapName);
        var usedPages = new HashSet<int>();
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type is not (BspFaceType.Flat or BspFaceType.Mesh or BspFaceType.Patch))
                continue;
            int raw = face.LightmapIndex;
            if (raw < 0) continue;
            int idx = deluxe ? (raw >> 1) : raw;
            usedPages.Add(idx);
        }
        if (usedPages.Count == 0)
            return null;

        int[] pages = System.Linq.Enumerable.ToArray(usedPages);
        Array.Sort(pages);
        var lmArr = new Image?[pages.Length];
        var dlArr = deluxe ? new Image?[pages.Length] : null;
        string baseName = ExternalLightmapBaseName(mapName);

        var parallelOpts = new System.Threading.Tasks.ParallelOptions
        {
            MaxDegreeOfParallelism = maxDop > 0 ? maxDop : System.Environment.ProcessorCount,
        };
        System.Threading.Tasks.Parallel.For(0, pages.Length * (deluxe ? 2 : 1), parallelOpts, workIdx =>
        {
            int slot = deluxe ? (workIdx >> 1) : workIdx;
            int k = pages[slot];
            bool isDeluxe = deluxe && (workIdx & 1) == 1;
            int fileIndex = deluxe ? (k * 2 + (isDeluxe ? 1 : 0)) : k;
            Image? img = assets.LoadImage($"maps/{baseName}/lm_{fileIndex:0000}");
            if (img is null) return;
            if (img.IsCompressed()) img.Decompress();
            if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
            if (isDeluxe) dlArr![slot] = img;
            else lmArr[slot] = img;
        });

        var lmDict = new Dictionary<int, Image>(pages.Length);
        var dlDict = new Dictionary<int, Image>(deluxe ? pages.Length : 0);
        int maxW = 0, maxH = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            if (lmArr[i] is { } im)
            {
                lmDict[pages[i]] = im;
                maxW = Math.Max(maxW, im.GetWidth());
                maxH = Math.Max(maxH, im.GetHeight());
            }
            if (dlArr is not null && dlArr[i] is { } dm)
                dlDict[pages[i]] = dm;
        }

        // Pack, gutter-blit, and GPU-upload the combined atlas (and deluxe atlas) right here off-thread so
        // map.lightmap-atlas on the main thread is a ~0 ms pointer handoff.
        Image? packedAtlas = null;
        Image? packedDeluxe = null;
        ImageTexture? packedAtlasTex = null;
        ImageTexture? packedDeluxeTex = null;
        Dictionary<int, (Vector2 Offset, Vector2 Scale)>? packedUv = null;
        if (lmDict.Count > 0 && maxW > 0 && maxH > 0)
        {
            int cols = (int)Math.Ceiling(Math.Sqrt(lmDict.Count));
            int rows = (int)Math.Ceiling(lmDict.Count / (double)cols);
            int cellW = maxW + 2 * AtlasGutter, cellH = maxH + 2 * AtlasGutter;
            int atlasW = cols * cellW, atlasH = rows * cellH;
            packedUv = new Dictionary<int, (Vector2 Offset, Vector2 Scale)>(lmDict.Count);

            var slots = new List<(int Page, int X, int Y, int W, int H)>(lmDict.Count);
            int slot = 0;
            for (int i = 0; i < pages.Length; i++)
            {
                int k = pages[i];
                if (!lmDict.TryGetValue(k, out Image? img))
                    continue;
                int cx = slot % cols, cy = slot / cols;
                int x = cx * cellW + AtlasGutter, y = cy * cellH + AtlasGutter;
                int w = img.GetWidth(), h = img.GetHeight();
                slots.Add((k, x, y, w, h));
                packedUv[k] = (new Vector2((float)x / atlasW, (float)y / atlasH),
                               new Vector2((float)w / atlasW, (float)h / atlasH));
                slot++;
            }

            bool buildDeluxe = deluxe && dlDict.Count > 0;
            void BuildLm()
            {
                var img = Image.CreateEmpty(atlasW, atlasH, false, Image.Format.Rgb8);
                for (int i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    BlitWithGutter(img, lmDict[s.Page], s.X, s.Y, s.W, s.H);
                }
                packedAtlas = img;
                packedAtlasTex = ImageTexture.CreateFromImage(img);
            }
            void BuildDl()
            {
                var img = Image.CreateEmpty(atlasW, atlasH, false, Image.Format.Rgb8);
                img.Fill(new Color(128f / 255f, 128f / 255f, 1f));
                for (int i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    if (dlDict.TryGetValue(s.Page, out Image? dimg))
                        BlitWithGutter(img, dimg, s.X, s.Y, s.W, s.H);
                }
                packedDeluxe = img;
                packedDeluxeTex = ImageTexture.CreateFromImage(img);
            }

            if (buildDeluxe)
                System.Threading.Tasks.Parallel.Invoke(BuildLm, BuildDl);
            else
                BuildLm();
        }

        return new PreparedLightmapPages(deluxe, lmDict, dlDict, packedAtlas, packedDeluxe, packedUv,
            packedAtlasTex, packedDeluxeTex);
    }

    /// <summary>
    /// OFF-THREAD-SAFE: run all pure-CPU + lightmap-atlas world geometry stages (<c>map.faces</c>,
    /// <c>map.patches</c>, occluder soup extraction, <c>map.lightmap-atlas</c>, and <c>map.pvs+regroup</c>)
    /// on a background worker while <c>collision.build</c> / <c>world.boot</c> execute on the main thread.
    /// Produces byte-identical geometry and spatial cell buckets to the inline path in <see cref="BuildMap"/>.
    /// </summary>
    public static PreparedWorldGeometry PrepareWorldGeometry(
        BspData bsp, AssetSystem assets, string mapName, IReadOnlySet<int>? droppedSubmodels,
        bool includeEmbeddedMonitors, float tessTol, float cellSize,
        Func<PreparedLightmapPages?>? getPreloadedLightmaps, VortexArena.Formats.Bsp.BspPvs? prebuiltPvs = null,
        int maxDop = 2, int mergeBelow = -1, bool skipOccluder = false, bool skipPvs = false)
    {
        var surfaces = new Dictionary<SurfaceKey, SurfaceBuilder>();
        var portalFaces = new List<int>();
        Dictionary<int, int> cameraOwners = CameraFaceOwners(bsp, includeEmbeddedMonitors);
        var cameraFaces = new Dictionary<int, List<int>>();
        var decorFaces = new List<int>();
        // Keep entity-owned faces out of prepared cells and occluders just as in the inline path.
        var (excluded, separate) = MapEntityFilter.SplitEntitySubmodels(
            bsp, droppedSubmodels, VortexArena.Net.BrushSnapshot.UsesPose);
        bool[]? dropFace = BuildDroppedFaceMask(bsp, excluded);
        bool deluxe = EffectiveDeluxemapped(bsp, assets, mapName);

        var waterPlanes = new Dictionary<(int Tex, int Nx, int Ny, int Nz, int Dist), int>();
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Flat && face.Type != BspFaceType.Mesh)
                continue;
            if (face.IndexCount <= 0 || face.VertexCount <= 0)
                continue;
            if (dropFace?[fi] == true)
                continue;
            if (ShouldSkip(bsp, assets, face.TextureIndex))
                continue;

            if (IsPortalCameraShader(bsp, assets, face.TextureIndex))
            {
                if (cameraOwners.TryGetValue(fi, out int owner))
                {
                    if (!cameraFaces.TryGetValue(owner, out var faces))
                        cameraFaces.Add(owner, faces = new List<int>());
                    faces.Add(fi);
                }
                else
                    portalFaces.Add(fi);
                continue;
            }
            if (IsWarpzoneDecorShader(bsp, assets, face.TextureIndex))
            {
                decorFaces.Add(fi);
                continue;
            }

            int lm = LightmapKeyForFace(bsp, assets, face);
            int waterBucket = IsWater(bsp, assets, face.TextureIndex)
                ? WaterPlaneBucket(bsp, face, fi, waterPlanes)
                : -1;
            SurfaceBuilder sb = GetSurface(surfaces, face.TextureIndex, lm, waterBucket);
            AppendPolygonFace(sb, bsp, face, fi);
        }

        var patchJobs = new List<(int Fi, int TexIndex, int Lm)>();
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Patch)
                continue;
            if (dropFace?[fi] == true)
                continue;
            if (ShouldSkip(bsp, assets, face.TextureIndex))
                continue;
            patchJobs.Add((fi, face.TextureIndex, LightmapKeyForFace(bsp, assets, face)));
        }
        if (patchJobs.Count > 0)
        {
            var tessResults = new BezierPatch.Tessellation?[patchJobs.Count];
            var parallelOpts = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = maxDop > 0 ? maxDop : System.Environment.ProcessorCount,
            };
            System.Threading.Tasks.Parallel.For(0, patchJobs.Count, parallelOpts, j =>
            {
                ref readonly BspFace pf = ref bsp.Faces[patchJobs[j].Fi];
                (int su, int sv) = BezierPatch.SubdivisionsForUV(pf, bsp.Vertices, tessTol);
                tessResults[j] = BezierPatch.Tessellate(pf, bsp.Vertices, su, sv);
            });
            for (int j = 0; j < patchJobs.Count; j++)
            {
                BezierPatch.Tessellation? tess = tessResults[j];
                if (tess is null)
                    continue;
                SurfaceBuilder sb = GetSurface(surfaces, patchJobs[j].TexIndex, patchJobs[j].Lm,
                    IsWater(bsp, assets, patchJobs[j].TexIndex) ? patchJobs[j].Fi : -1);
                AppendTessellation(sb, tess, patchJobs[j].Fi);
            }
        }

        (Vector3[]? occVerts, int[]? occIndices) = skipOccluder ? (null, null) : BuildWorldOccluderArrays(bsp, assets, surfaces);
        VortexArena.Formats.Bsp.BspPvs pvs = prebuiltPvs ?? (skipPvs ? new VortexArena.Formats.Bsp.BspPvs(new BspData()) : new VortexArena.Formats.Bsp.BspPvs(bsp));
        int[][]? faceClusters = !skipPvs && pvs.HasVis ? pvs.BuildFaceClusterSets() : null;
        PreparedLightmapPages? preloadedLightmaps = getPreloadedLightmaps?.Invoke();
        LightmapAtlas? atlas = BuildLightmapAtlas(bsp, assets, mapName, deluxe, surfaces.Keys, preloadedLightmaps, useSharedAtlases: false);
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells =
            RegroupIntoCells(surfaces, atlas, faceClusters, cellSize, out Dictionary<CellKey, HashSet<int>> cellClusters);

        // Coalesce small opaque cell surfaces + pack vertex/normal/tangent/index arrays off-thread ONLY when
        // neither WorldMegaBatch nor BspPvsIndexWorld will transform/extract the opaque cells in BuildMap.
        bool willMegaOrPvsIndex = skipPvs || (atlas is not null && WorldMegaBatch.Enabled())
            || (pvs.HasVis && ResolveBspPvsIndexEnabled()
                && bsp.Nodes.Length > 0 && bsp.Leafs.Length > 0 && bsp.LeafFaces.Length > 0);
        bool precoalesced = false;
        int coalescedCount = 0;
        List<(CellKey Cell, int StartJob, int JobCount)>? prepackedCellOrder = null;
        SurfaceKey[]? prepackedKeys = null;
        PackedSurfaceData[]? prepackedSurfaces = null;
        if (!willMegaOrPvsIndex && mergeBelow >= 0 && assets.DarkPlacesRules)
        {
            var depthOrderedCache = new Dictionary<SurfaceKey, bool>();
            bool IsDepthOrderedOffThread(SurfaceKey key)
            {
                if (depthOrderedCache.TryGetValue(key, out bool cached))
                    return cached;
                bool ordered = IsDepthOrderedSurfaceKeyDp(bsp, assets, key);
                depthOrderedCache[key] = ordered;
                return ordered;
            }
            bool IsPolygonOffsetOffThread(SurfaceKey key)
                => key.WaterFace < 0 && key.TextureIndex >= 0 && key.TextureIndex < bsp.Textures.Length
                   && assets.GetShader(bsp.Textures[key.TextureIndex].ShaderName)?.PolygonOffset == true;
            if (mergeBelow > 0)
                coalescedCount = CoalesceSmallSurfaces(cells, cellClusters, mergeBelow, IsDepthOrderedOffThread, IsPolygonOffsetOffThread);
            precoalesced = true;

            var cellOrder = new List<(CellKey Cell, int StartJob, int JobCount)>(cells.Count);
            var surfaceJobs = new List<(SurfaceKey Key, SurfaceBuilder Sb, bool Lightmapped, bool WithTangents, bool WithColor)>(cells.Count * 4);
            foreach (var cellKv in cells)
            {
                int startJob = surfaceJobs.Count;
                foreach (var kv in cellKv.Value)
                {
                    SurfaceBuilder sb = kv.Value;
                    if (sb.Indices.Count == 0 || sb.Positions.Count == 0)
                        continue;
                    bool lightmapped = kv.Key.LightmapIndex >= 0 || kv.Key.LightmapIndex == AtlasLitKey;
                    bool vertexLit = kv.Key.LightmapIndex == VertexLitKey;
                    surfaceJobs.Add((kv.Key, sb, lightmapped, lightmapped || kv.Key.WaterFace >= 0, vertexLit || !lightmapped));
                }
                if (surfaceJobs.Count > startJob)
                    cellOrder.Add((cellKv.Key, startJob, surfaceJobs.Count - startJob));
            }
            prepackedKeys = new SurfaceKey[surfaceJobs.Count];
            prepackedSurfaces = new PackedSurfaceData[surfaceJobs.Count];
            if (maxDop != 1 && surfaceJobs.Count >= 8)
            {
                var pOpts = new System.Threading.Tasks.ParallelOptions
                {
                    MaxDegreeOfParallelism = maxDop > 0 ? maxDop : System.Environment.ProcessorCount,
                };
                System.Threading.Tasks.Parallel.For(0, surfaceJobs.Count, pOpts, j =>
                {
                    var job = surfaceJobs[j];
                    prepackedKeys[j] = job.Key;
                    prepackedSurfaces[j] = PreparePackedSurface(job.Sb, job.Lightmapped, job.WithTangents, job.WithColor);
                });
            }
            else
            {
                for (int j = 0; j < surfaceJobs.Count; j++)
                {
                    var job = surfaceJobs[j];
                    prepackedKeys[j] = job.Key;
                    prepackedSurfaces[j] = PreparePackedSurface(job.Sb, job.Lightmapped, job.WithTangents, job.WithColor);
                }
            }
            prepackedCellOrder = cellOrder;
        }

        return new PreparedWorldGeometry(
            deluxe, separate, portalFaces, cameraFaces, decorFaces,
            occVerts, occIndices, atlas, pvs, faceClusters, cellSize, cellClusters, cells,
            precoalesced, coalescedCount, Math.Max(0, mergeBelow),
            prepackedCellOrder, prepackedKeys, prepackedSurfaces);
    }

    /// <summary>
    /// OFF-THREAD-SAFE: build <see cref="WorldMegaBatch"/> Texture2DArray buckets and fold eligible atlas-lit
    /// cell surfaces into their mega-batch buckets once both <paramref name="geom"/> and map textures are ready,
    /// eliminating ~115-230 ms of main-thread <c>map.megabatch</c> work and skipping throwaway per-texture
    /// lightmap material builds for surfaces that get batched.
    /// </summary>
    internal static void PrebuildMegaBatchOffThread(BspData bsp, AssetSystem assets, PreparedWorldGeometry geom)
    {
        try
        {
            if (geom.Atlas is null || !WorldMegaBatch.Enabled())
                return;
            var atlasTexIndices = new HashSet<int>();
            foreach (var cellKv in geom.Cells)
                foreach (var kv in cellKv.Value)
                    if (kv.Key.LightmapIndex == AtlasLitKey && kv.Value.Indices.Count > 0)
                        atlasTexIndices.Add(kv.Key.TextureIndex);
            if (atlasTexIndices.Count >= 2)
            {
                WorldMegaBatch.Plan? plan = WorldMegaBatch.TryBuildPlan(bsp, assets, geom.Atlas.Lightmap, geom.Atlas.Deluxe, atlasTexIndices);
                if (plan is not null)
                {
                    ApplyMegaBatchToCells(geom.Cells, plan);
                    geom.PrebuiltMegaPlan = plan;
                }
            }
            geom.MegaBatchAttempted = true;
        }
        finally
        {
            assets.EndWorldTextureImageCache();
        }
    }

    /// <summary>
    /// OFF-THREAD-SAFE: collect every unique thread-safe <see cref="SurfaceKey"/> that <see cref="BuildMap"/>
    /// and <see cref="BuildPortalSurfaces"/> will resolve for <paramref name="geom"/> (lightmapped atlas,
    /// vertex-lit, plain, and portal/decor keys).
    /// </summary>
    internal static List<SurfaceKey> CollectUniqueWorldMaterialKeys(BspData bsp, AssetSystem assets, PreparedWorldGeometry geom)
    {
        var result = new List<SurfaceKey>();
        var seen = new HashSet<SurfaceKey>();
        foreach (var cellKv in geom.Cells)
            foreach (SurfaceKey key in cellKv.Value.Keys)
                if (key.LightmapIndex < 0 && key.TextureIndex > MegaKeyBase && seen.Add(key.MaterialKey))
                    result.Add(key.MaterialKey);

        void CollectPortalFaces(List<int> faces, bool decor)
        {
            for (int i = 0; i < faces.Count; i++)
            {
                BspFace face = bsp.Faces[faces[i]];
                int lm = decor ? LightmapKeyForFace(bsp, assets, face) : -1;
                SurfaceKey key = decor && geom.Atlas is not null && lm >= 0 && geom.Atlas.PageUv.ContainsKey(lm)
                    ? new SurfaceKey(face.TextureIndex, AtlasLitKey)
                    : new SurfaceKey(face.TextureIndex, decor ? lm : -1);
                if (key.LightmapIndex < 0 && seen.Add(key))
                    result.Add(key);
            }
        }
        CollectPortalFaces(geom.PortalFaces, decor: false);
        CollectPortalFaces(geom.DecorFaces, decor: true);
        foreach (var kv in geom.CameraFaces)
            CollectPortalFaces(kv.Value, decor: false);
        return result;
    }

    /// <summary>
    /// OFF-THREAD-SAFE: pre-warm the world textures and reflect cubemaps referenced by <paramref name="geom"/>'s
    /// unique surfaces without constructing Godot <see cref="Material"/> / <see cref="Shader"/> resources off-thread
    /// (which races on Godot 4.6's global MaterialStorage state under <c>thread_model=2</c>).
    /// </summary>
    internal static void WarmWorldSurfaceTexturesOffThread(
        BspData bsp,
        AssetSystem assets,
        PreparedWorldGeometry geom,
        bool skipReflectCubes = false,
        System.Threading.CancellationToken ct = default)
    {
        var textures = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        var cubes = skipReflectCubes ? null : new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (SurfaceKey key in CollectUniqueWorldMaterialKeys(bsp, assets, geom))
        {
            if (ct.IsCancellationRequested)
                return;
            if (key.TextureIndex < 0 || key.TextureIndex >= bsp.Textures.Length)
                continue;
            string shaderName = bsp.Textures[key.TextureIndex].ShaderName ?? string.Empty;
            bool lit = key.LightmapIndex >= 0 || key.LightmapIndex == AtlasLitKey;
            assets.CollectWorldSurfaceTextures(shaderName, lit, textures);
            if (cubes is not null)
                assets.CollectWorldSurfaceReflectCube(shaderName, cubes);
        }
        foreach (string tex in textures)
        {
            if (ct.IsCancellationRequested)
                return;
            assets.WarmTextureOffThread(tex);
        }
        if (cubes is not null)
        {
            foreach (string cube in cubes)
            {
                if (ct.IsCancellationRequested)
                    return;
                assets.LoadReflectCubemap(cube);
            }
        }
    }

    /// <summary>
    /// MAIN-THREAD ONLY: resolve one world <see cref="SurfaceKey"/> into <paramref name="geom"/>'s
    /// <see cref="PreparedWorldGeometry.PrebuiltMaterials"/> dictionary so background scene builders such as
    /// <see cref="Menu.Stage.MenuStage"/> can spread world material/shader construction across frames without ever
    /// constructing Godot materials off-thread.
    /// </summary>
    internal static int AtlasLitKeyValue => AtlasLitKey;
    internal static int VertexLitKeyValue => VertexLitKey;

    internal static PackedSurfaceData PrepareStageFallbackSurface(SurfaceBuilder sb, bool lightmapped, bool withTangents, bool withColor)
        => PreparePackedSurface(sb, lightmapped, withTangents, withColor);

    internal static void AddStageFallbackSurface(ArrayMesh mesh, in PackedSurfaceData data)
        => AddPackedSurface(mesh, in data);

    internal static bool IsStageDepthOrdered(Material mat) => DepthOrdered(mat);

    internal static void BuildStagePortals(Node3D root, BspData bsp, AssetSystem assets, string mapName, bool deluxe,
        LightmapAtlas? atlas, List<int> portalFaces, List<int> decorFaces, Dictionary<int, List<int>> cameraFaces)
        => BuildPortalSurfaces(root, bsp, assets, mapName, deluxe, atlas, portalFaces, decorFaces, cameraFaces,
            null, new List<(MeshInstance3D, int[])>());

    internal static Material ResolveStageFallbackMaterial(BspData bsp, AssetSystem assets, SurfaceKey key, string mapName, bool deluxe, LightmapAtlas? atlas)
        => key.LightmapIndex == AtlasLitKey && atlas is not null
            ? ResolveAtlasSurfaceMaterial(bsp, assets, key.TextureIndex, atlas)
            : ResolveSurfaceMaterial(bsp, assets, key, mapName, deluxe);

    internal static void PrebuildWorldMaterialOnMainThread(BspData bsp, AssetSystem assets, string mapName,
        PreparedWorldGeometry geom, SurfaceKey key)
    {
        if (key.LightmapIndex >= 0)
            return; // per-page fallback cache is populated in BuildMap
        Material mat = key.LightmapIndex == AtlasLitKey
            ? ResolveAtlasSurfaceMaterial(bsp, assets, key.TextureIndex, geom.Atlas!)
            : ResolveSurfaceMaterial(bsp, assets, key, mapName, geom.Deluxe);
        if (mat is StandardMaterial3D std
            && IsWarpzoneDecorShader(bsp, assets, key.TextureIndex)
            && (bsp.Textures[key.TextureIndex].ShaderName ?? "").Replace('\\', '/').ToLowerInvariant().Contains("edge"))
        {
            std.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            std.BlendMode = BaseMaterial3D.BlendModeEnum.Add;
            std.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
            std.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        }
        if (mat is BaseMaterial3D bm)
            _ = bm.GetRid();
        geom.PrebuiltMaterials.TryAdd(key, mat);
    }

    /// <summary>Pure-metadata mirror of <see cref="DepthOrdered"/> under <c>DarkPlacesRules</c>, safe to call
    /// off-thread before textures/materials are instantiated.</summary>
    private static bool IsDepthOrderedSurfaceKeyDp(BspData bsp, AssetSystem assets, SurfaceKey key)
    {
        if (key.WaterFace >= 0)
            return true;
        if (key.LightmapIndex == VertexLitKey)
            return true;

        string shaderName = (key.TextureIndex >= 0 && key.TextureIndex < bsp.Textures.Length)
            ? bsp.Textures[key.TextureIndex].ShaderName
            : string.Empty;
        ShaderDef? def = assets.GetShader(shaderName);

        if (key.LightmapIndex != AtlasLitKey && key.LightmapIndex < 0)
        {
            // Non-lightmapped DarkPlaces surfaces (DpSurfaceShader): commutative blend_add / blend_mul
            // (e.g. scorch/splatter filter decals, animated filter screens, additive trims) are order-independent.
            if (def is null)
                return false;
            DpMaterialPlan dpPlan = DpMaterialRules.Plan(def);
            return !dpPlan.Sky && !dpPlan.NoDraw && dpPlan.MaterialStage >= 0
                && DpMaterialRules.IsOrderIndependent(in dpPlan, def.Dp.Water is not null);
        }

        if (def is null)
            return true; // plain lightmapped surface -> opaque LightmapShader
        if (DpSurfaceShader.UsesLightmappedDpShader(def))
        {
            DpMaterialPlan dpPlan = DpMaterialRules.Plan(def);
            return DpMaterialRules.IsOrderIndependent(in dpPlan, def.Dp.Water is not null);
        }
        foreach (ShaderStage stage in def.Stages)
        {
            if (stage.Detail || stage.IsLightmap || stage.IsWhiteImage)
                continue;
            string image = !string.IsNullOrEmpty(stage.MapTexture) ? stage.MapTexture
                : (stage.AnimMap is { Frames.Length: > 0 } ? stage.AnimMap.Frames[0] : string.Empty);
            if (string.IsNullOrEmpty(image) || image == "-" || image.StartsWith('$'))
                continue;
            return stage.BlendMode != BlendMode.Blend;
        }
        return true;
    }

    public static Node3D BuildMap(BspData bsp, AssetSystem assets, string mapName = "",
        IReadOnlySet<int>? droppedSubmodels = null, IReadOnlySet<int>? separateSubmodels = null,
        bool includeEmbeddedMonitors = false, VortexArena.Formats.Bsp.BspPvs? prebuiltPvs = null,
        PreparedLightmapPages? preloadedLightmaps = null, Action? beforeMaterialResolve = null,
        PreparedWorldGeometry? preparedGeometry = null,
        Action<IReadOnlySet<ulong>>? onMegaBatchAbsorbed = null)
    {
        var root = new Node3D { Name = "Map" };

        bool usePrepared = preparedGeometry is not null && !PieceBuild && SharedLightmapAtlases is null
            && (separateSubmodels is null ? preparedGeometry.SeparateSubmodels.Count == 0
                : preparedGeometry.SeparateSubmodels.SetEquals(separateSubmodels));

        List<int> portalFaces;
        Dictionary<int, List<int>> cameraFaces;
        List<int> decorFaces;
        bool deluxe;
        Occluder3D? worldOccluder;
        LightmapAtlas? atlas;
        VortexArena.Formats.Bsp.BspPvs pvs;
        int[][]? faceClusters;
        float cellSize;
        Dictionary<CellKey, HashSet<int>> cellClusters;
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells;

        if (usePrepared)
        {
            deluxe = preparedGeometry!.Deluxe;
            portalFaces = preparedGeometry.PortalFaces;
            cameraFaces = preparedGeometry.CameraFaces;
            decorFaces = preparedGeometry.DecorFaces;
            atlas = preparedGeometry.Atlas;
            pvs = preparedGeometry.Pvs;
            faceClusters = preparedGeometry.FaceClusters;
            cellSize = preparedGeometry.CellSize;
            cellClusters = preparedGeometry.CellClusters;
            cells = preparedGeometry.Cells;

            using (LoadTimeline.Phase("map.occluder"))
            {
                if (preparedGeometry.OccluderVerts is { Length: > 0 } occVerts
                    && preparedGeometry.OccluderIndices is { Length: > 0 } occIndices)
                {
                    var occ = new ArrayOccluder3D();
                    occ.SetArrays(occVerts, occIndices);
                    GD.Print($"[MapLoader] occluder: {occVerts.Length} verts / {occIndices.Length / 3} tris (r_occlusion_cull A/B)");
                    worldOccluder = occ;
                }
                else
                {
                    worldOccluder = null;
                }
            }
        }
        else
        {
        var surfaces = new Dictionary<SurfaceKey, SurfaceBuilder>();

        // Warpzone/portal-shader faces are pulled OUT of the merged cell meshes and rebuilt as their own per-plane
        // MeshInstance3D nodes (the see-through portal "window" meshes); PortalRenderer turns matched ones into a
        // live SubViewport render. Empty on the vast majority of maps (no portals) → zero overhead.
        portalFaces = new List<int>();
        Dictionary<int, int> cameraOwners = CameraFaceOwners(bsp, includeEmbeddedMonitors);
        cameraFaces = new Dictionary<int, List<int>>();

        // Warpzone POCKET DECOR — the authored backdrop (`warpzone_backdrop`, the dark quad ~64qu behind each
        // window) and the additive rims (`blueedge`/`rededge`). They render normally for the player, but the
        // PORTAL CAMERA sits inside that pocket (behind the exit plane) and the backdrop otherwise fills the
        // whole exit view (the "portal shows black" report — the near-clip can't save it at viewing angles, when
        // the min-corner depth collapses). Pulled into their own nodes so PortalRenderer can layer them OFF the
        // portal cameras, exactly like the window quads themselves.
        decorFaces = new List<int>();

        // Faces belonging to a filtered-out "*N" brush model (resolved from the models lump's face ranges).
        bool[]? dropFace = BuildDroppedFaceMask(bsp, droppedSubmodels);
        bool[]? separateFace = BuildDroppedFaceMask(bsp, separateSubmodels);

        // Whether the map's lightmaps are paired with deluxe (light-direction) pages. BspReader can't resolve
        // this for an external-lightmap map (no VFS at parse time), so refine the decision here (see
        // EffectiveDeluxemapped). Computed once and threaded into the per-surface material build.
        deluxe = EffectiveDeluxemapped(bsp, assets, mapName);

        var waterPlanes = new Dictionary<(int Tex, int Nx, int Ny, int Nz, int Dist), int>();
        // --- bucket polygon/mesh faces ---
        using (LoadTimeline.Phase("map.faces"))
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];

            if (face.Type != BspFaceType.Flat && face.Type != BspFaceType.Mesh)
                continue; // patches handled below; flares have no geometry
            if (face.IndexCount <= 0 || face.VertexCount <= 0)
                continue;
            if (dropFace?[fi] == true || separateFace?[fi] == true)
                continue; // gametype-filtered brush entity
            if (ShouldSkip(bsp, assets, face.TextureIndex))
                continue;

            if (IsPortalCameraShader(bsp, assets, face.TextureIndex))
            {
                if (cameraOwners.TryGetValue(fi, out int owner))
                {
                    if (!cameraFaces.TryGetValue(owner, out var faces))
                        cameraFaces.Add(owner, faces = new List<int>());
                    faces.Add(fi);
                }
                else
                    portalFaces.Add(fi);
                continue;
            }
            if (IsWarpzoneDecorShader(bsp, assets, face.TextureIndex))
            {
                decorFaces.Add(fi); // warpzone pocket decor (backdrop/rims) — own node so portal cams can skip it
                continue;
            }

            int lm = LightmapKeyForFace(bsp, assets, face);
            int waterBucket = IsWater(bsp, assets, face.TextureIndex)
                ? WaterPlaneBucket(bsp, face, fi, waterPlanes)
                : -1;
            SurfaceBuilder sb = GetSurface(surfaces, face.TextureIndex, lm, waterBucket);
            AppendPolygonFace(sb, bsp, face, fi);
        }

        // --- bucket bezier patches (tessellated) into the same surface keys ---
        // S2: BezierPatch.Tessellate is pure CPU and independent per face (the patch-heavy load-time cost), so
        // tessellate the patches in PARALLEL, then append the results SEQUENTIALLY in face order — the append
        // touches the shared surface builders + the asset facade (not thread-safe), and the fixed order keeps the
        // packed mesh byte-identical to the old serial build. The skip / texture / lightmap-key decisions stay on
        // the main thread (they read the asset facade); only the math runs on the worker threads.
        var patchJobs = new List<(int Fi, int TexIndex, int Lm)>();
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Patch)
                continue;
            if (dropFace?[fi] == true || separateFace?[fi] == true)
                continue; // gametype-filtered brush entity
            if (ShouldSkip(bsp, assets, face.TextureIndex))
                continue;
            patchJobs.Add((fi, face.TextureIndex, LightmapKeyForFace(bsp, assets, face)));
        }
        if (patchJobs.Count > 0)
        using (LoadTimeline.Phase("map.patches"))
        {
            var tessResults = new BezierPatch.Tessellation?[patchJobs.Count];
            // (F9 wiring) r_subdivisions_tolerance: per-patch subdivision from the curve's measured flatness
            // (BezierPatch.SubdivisionsFor) instead of a fixed 8 everywhere. Lower tolerance = smoother
            // curves; flat patches (most floors/grates) stay cheap at any setting. Read ONCE for the whole
            // build, and the COLLISION tessellation below uses the same value - render and collision
            // disagreeing about where a curve is puts players at a visibly wrong height on it.
            float tessTol = SubdivisionTolerance();
            System.Threading.Tasks.Parallel.For(0, patchJobs.Count, j =>
            {
                ref readonly BspFace pf = ref bsp.Faces[patchJobs[j].Fi];
                (int su, int sv) = BezierPatch.SubdivisionsForUV(pf, bsp.Vertices, tessTol);
                tessResults[j] = BezierPatch.Tessellate(pf, bsp.Vertices, su, sv);
            });
            for (int j = 0; j < patchJobs.Count; j++)
            {
                BezierPatch.Tessellation? tess = tessResults[j];
                if (tess is null)
                    continue;
                SurfaceBuilder sb = GetSurface(surfaces, patchJobs[j].TexIndex, patchJobs[j].Lm,
                    IsWater(bsp, assets, patchJobs[j].TexIndex) ? patchJobs[j].Fi : -1);
                AppendTessellation(sb, tess, patchJobs[j].Fi);
            }
        }

        // --- (§12.8 A/B) build a conservative occluder from the OPAQUE world surfaces for Godot's native
        // occlusion culling (gated behind r_occlusion_cull; WorldOcclusion toggles it at runtime). Built from
        // the render mesh, NOT brushes — finalrage alone has ~17.6k bevel-padded solid brushes (hundreds of k
        // of tris) vs ~24k render tris, and the render surface is both lower-poly and guaranteed conservative.
        // Built unconditionally (cheap, load-time only) so the cvar can A/B-toggle without a map reload.
        using (LoadTimeline.Phase("map.occluder"))
            worldOccluder = PieceBuild ? null : BuildWorldOccluder(bsp, assets, surfaces);

        // --- (§12.5 R5b) lightmap atlas: pack every USED page (+ its deluxe pair) into one gutter-padded
        // texture so lightmapped surfaces no longer split per page — materials (and with the regroup below,
        // draw calls) collapse from textures × pages to just textures. Null when the map has no loadable
        // pages; lit keys then degrade exactly like today's null-lightmap path.
        using (LoadTimeline.Phase("map.lightmap-atlas"))
            atlas = BuildLightmapAtlas(bsp, assets, mapName, deluxe, surfaces.Keys, preloadedLightmaps);

        // --- (§12.5 R5a+b) regroup: split every triangle into a spatial CELL (frustum culling — the old
        // single MeshInstance3D drew the whole map every frame) and merge the per-page lightmap buckets onto
        // the atlas (UV2 remapped per page). Appends above stay byte-identical; this is a pure repack.
        // (§12.8) The regroup also records each cell's visibility clusters so the PVS culler below can hide
        // cells the map compiler PROVED can't be seen from the camera's cluster (occlusion the frustum can't).
        // Cluster labels are DP's EXACT per-surface vis — the union of clusters of every leaf that references a
        // face (lump-5 leaffaces) — not a sampled point, so no face is mislabeled into solid (the old bug).
        // pvs and cellSize are both read again further down (the PVS culler wiring, the cell-size log), so
        // they are declared out here rather than inside the timing scope.
        using (LoadTimeline.Phase("map.pvs+regroup"))
        {
            pvs = prebuiltPvs ?? new VortexArena.Formats.Bsp.BspPvs(bsp);
            faceClusters = pvs.HasVis && !PieceBuild ? pvs.BuildFaceClusterSets() : null;
            cellSize = ResolveCellSize(bsp);
            cells = RegroupIntoCells(surfaces, atlas, faceClusters, cellSize, out cellClusters);
        }
        }

        // Wait for any parallel map-texture + off-thread megabatch prewarm BEFORE touching `cells` on the main
        // thread (faces, patches, occluder, lightmap atlas, and PVS regroup above all overlapped with texture
        // warming and off-thread WorldMegaBatch construction).
        if (beforeMaterialResolve is not null)
            using (LoadTimeline.Phase("map.wait-tex"))
                beforeMaterialResolve();

        // Pre-transform the deluxemap atlas into tangent space ONLY when Tier 0 (software-GPU zero-dlight
        // shader split) is active; hardware GPUs stay permanently on Tier 1 which reads the model-space
        // deluxemap directly, so building the 2056x2056 tangent atlas would waste ~700 ms at map load.
        if (!PieceBuild && VortexArena.Game.Client.DpDynamicLightBuffer.UseTierSplit
            && atlas is { DeluxeRawBytes: not null, DeluxeTangent: null })
            using (LoadTimeline.Phase("map.deluxe-ts"))
                BuildTangentDeluxeAtlas(atlas, cells);

        // --- pack each cell into its own ArrayMesh + MeshInstance3D, sharing materials across cells ---
        int nLit = 0, nLitMissing = 0, nVtx = 0, nPlain = 0, nGlow = 0, nTrans = 0, nNormal = 0; // surface-material tally (logged below)
        var materialCache = new Dictionary<SurfaceKey, Material>();
        var pvsCells = new List<(MeshInstance3D Node, int[] Clusters)>();
        int cellCount = 0, drawSurfaces = 0;

        // Texture2DArray mega-batching: collapse eligible opaque/alpha-tested atlas-lightmapped surfaces
        // into shared array materials per PVS cell before small-surface coalescing. Consumes the off-thread
        // prebuilt plan when LoadPrewarmer already built + applied it.
        WorldMegaBatch.Plan? megaPlan = null;
        try
        {
            if (!PieceBuild && atlas is not null && WorldMegaBatch.Enabled())
            {
                using (LoadTimeline.Phase("map.megabatch"))
                {
                    if (usePrepared && preparedGeometry!.MegaBatchAttempted)
                    {
                        megaPlan = preparedGeometry.PrebuiltMegaPlan;
                        if (megaPlan is not null)
                        {
                            for (int b = 0; b < megaPlan.BucketMaterials.Count; b++)
                                materialCache[new SurfaceKey(MegaKeyBase - b, AtlasLitKey)] = megaPlan.BucketMaterials[b];
                            nLit += megaPlan.BatchedMaterials;
                            nGlow += megaPlan.BatchedGlow;
                            nNormal += megaPlan.BatchedNormal;
                        }
                    }
                    else
                    {
                        var atlasTexIndices = new HashSet<int>();
                        foreach (var cellKv in cells)
                            foreach (var kv in cellKv.Value)
                                if (kv.Key.LightmapIndex == AtlasLitKey && kv.Value.Indices.Count > 0)
                                    atlasTexIndices.Add(kv.Key.TextureIndex);
                        if (atlasTexIndices.Count >= 2)
                        {
                            megaPlan = WorldMegaBatch.TryBuildPlan(bsp, assets, atlas.Lightmap, atlas.Deluxe, atlasTexIndices);
                            if (megaPlan is not null)
                            {
                                for (int b = 0; b < megaPlan.BucketMaterials.Count; b++)
                                    materialCache[new SurfaceKey(MegaKeyBase - b, AtlasLitKey)] = megaPlan.BucketMaterials[b];
                                nLit += megaPlan.BatchedMaterials;
                                nGlow += megaPlan.BatchedGlow;
                                nNormal += megaPlan.BatchedNormal;
                                ApplyMegaBatchToCells(cells, megaPlan);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (megaPlan is { AbsorbedTextureIds.Count: > 0 })
                onMegaBatchAbsorbed?.Invoke(megaPlan.AbsorbedTextureIds);
            // Release transient CPU Image copies cached for WorldMegaBatch immediately after Texture2DArray upload.
            if (!PieceBuild)
                assets.EndWorldTextureImageCache();
        }

        // One material per MERGED key, shared across every cell (same instance → shared GPU state).
        Material MaterialFor(SurfaceKey key)
        {
            key = key.MaterialKey;
            if (materialCache.TryGetValue(key, out Material? mat))
                return mat;
            bool lightmapped = key.LightmapIndex >= 0 || key.LightmapIndex == AtlasLitKey;
            bool vertexLit = key.LightmapIndex == VertexLitKey;
            mat = key.LightmapIndex == AtlasLitKey
                ? ResolveAtlasSurfaceMaterial(bsp, assets, key.TextureIndex, atlas!)
                : ResolveSurfaceMaterial(bsp, assets, key, mapName, deluxe);
            materialCache[key] = mat;

            // Tally ONCE per unique material (the per-page split is gone, so this now counts the
            // user-meaningful number: distinct lightmapped/vertex-lit/plain material families).
            bool onLightmapShader = mat is ShaderMaterial sm && LightmapShader.IsLightmapShader(sm.Shader);
            if (vertexLit) nVtx++;
            else if (lightmapped) { if (onLightmapShader) nLit++; else nLitMissing++; }
            else nPlain++;
            if (onLightmapShader && mat is ShaderMaterial g && LightmapShader.HasGlowFlag(g)) nGlow++;
            // _norm-mapped surfaces (per-pixel relief under the deluxe light). A regression that drops the
            // LightmapDiffuse.Normal thread or the companion lookup takes this to 0 on a normal-mapped map.
            if (onLightmapShader && mat is ShaderMaterial nmm && LightmapShader.HasNormalFlag(nmm)) nNormal++;
            // Translucent (alpha-blended) lightmap surfaces — glass etc. (Q3 blendFunc blend). A regression
            // that re-opaques these (e.g. losing the LightmapDiffuse.Translucent thread) drops this to 0.
            if (mat is ShaderMaterial tr && LightmapShader.IsTranslucentShader(tr.Shader)) nTrans++;
            return mat;
        }

        // Pre-resolve every remaining unique cell surface material up front so LoadTimeline attributes
        // material construction separately from PVS index streaming / spatial cell coalescing. Consume
        // any materials already built off-thread by LoadPrewarmer; build any remaining keys in parallel.
        using (LoadTimeline.Phase("map.materials"))
        {
            var uniqueKeys = new List<SurfaceKey>();
            var seenKeys = new HashSet<SurfaceKey>();
            foreach (var cellKv in cells)
                foreach (SurfaceKey key in cellKv.Value.Keys)
                    if (!materialCache.ContainsKey(key.MaterialKey) && seenKeys.Add(key.MaterialKey))
                        uniqueKeys.Add(key.MaterialKey);

            var missingKeys = new List<SurfaceKey>(uniqueKeys.Count);
            void RegisterResolvedMaterial(SurfaceKey key, Material mat)
            {
                materialCache[key] = mat;
                bool lightmapped = key.LightmapIndex >= 0 || key.LightmapIndex == AtlasLitKey;
                bool vertexLit = key.LightmapIndex == VertexLitKey;
                bool onLightmapShader = mat is ShaderMaterial sm && LightmapShader.IsLightmapShader(sm.Shader);
                if (vertexLit) nVtx++;
                else if (lightmapped) { if (onLightmapShader) nLit++; else nLitMissing++; }
                else nPlain++;
                if (onLightmapShader && mat is ShaderMaterial g && LightmapShader.HasGlowFlag(g)) nGlow++;
                if (onLightmapShader && mat is ShaderMaterial nmm && LightmapShader.HasNormalFlag(nmm)) nNormal++;
                if (mat is ShaderMaterial tr && LightmapShader.IsTranslucentShader(tr.Shader)) nTrans++;
            }

            for (int i = 0; i < uniqueKeys.Count; i++)
            {
                SurfaceKey key = uniqueKeys[i];
                if (preparedGeometry is not null && preparedGeometry.PrebuiltMaterials.TryGetValue(key, out Material? prebuilt))
                    RegisterResolvedMaterial(key, prebuilt);
                else
                    missingKeys.Add(key);
            }

            // Prewarm missing surface textures and reflect cubemaps in parallel (pure CPU decode/compression +
            // upload-gated GPU transfer), then construct Godot Material/Shader resources sequentially on the main
            // thread. Creating BaseMaterial3D / ShaderMaterial concurrently across worker threads races on Godot
            // 4.6's global MaterialStorage / BaseMaterial3D::dirty_materials state under thread_model=2 and can
            // flood `RendererRD::MaterialStorage::material_set_shader: Parameter "material" is null.`
            if (missingKeys.Count >= 8 && assets.SupportsParallelTextureUploads)
            {
                var missingTextures = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                var missingCubes = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < missingKeys.Count; i++)
                {
                    SurfaceKey key = missingKeys[i];
                    if (key.TextureIndex < 0 || key.TextureIndex >= bsp.Textures.Length)
                        continue;
                    string shaderName = bsp.Textures[key.TextureIndex].ShaderName ?? string.Empty;
                    bool lit = key.LightmapIndex >= 0 || key.LightmapIndex == AtlasLitKey;
                    assets.CollectWorldSurfaceTextures(shaderName, lit, missingTextures);
                    assets.CollectWorldSurfaceReflectCube(shaderName, missingCubes);
                }
                if (missingTextures.Count > 0)
                {
                    if (AssetSystem.WorldScope)
                        assets.TagWorldTextures(missingTextures);
                    string[] texArr = System.Linq.Enumerable.ToArray(missingTextures);
                    System.Threading.Tasks.Parallel.For(0, texArr.Length, i => assets.WarmTextureForLoad(texArr[i]));
                }
                if (missingCubes.Count > 0)
                {
                    string[] cubeArr = System.Linq.Enumerable.ToArray(missingCubes);
                    System.Threading.Tasks.Parallel.For(0, cubeArr.Length, i => assets.LoadReflectCubemap(cubeArr[i]));
                }
            }
            for (int i = 0; i < missingKeys.Count; i++)
                _ = MaterialFor(missingKeys[i]);
        }

        // Per-leaf BSP PVS + frustum + front-to-back dynamic index streaming for opaque world surfaces:
        // collapses 137-584 cell surfaces into 6-35 consolidated streams while culling 75-88% of triangles
        // per leaf in exact front-to-back order (hardware Early-Z without a depth pre-pass).
        BspPvsIndexWorld? indexWorld = null;
        if (!PieceBuild && pvs.HasVis && ResolveBspPvsIndexEnabled()
            && bsp.Nodes.Length > 0 && bsp.Leafs.Length > 0 && bsp.LeafFaces.Length > 0)
        {
            using (LoadTimeline.Phase("map.pvs-index-world"))
                indexWorld = BuildBspPvsIndexWorld(root, bsp, pvs, assets, cells, MaterialFor, ref drawSurfaces);
        }

        // (perf 2026-11-19) Surfaces too small to be worth a draw call per grid cell move up into coarser
        // cells. Only surfaces the depth buffer orders: see CoalesceSmallSurfaces.
        int coalesced = 0;
        int mergeBelow = PieceBuild ? 0 : ResolveCellMergeTriangles();
        bool usePrepacked = usePrepared && megaPlan is null && indexWorld is null
            && preparedGeometry!.Precoalesced
            && preparedGeometry.CoalescedMergeBelow == mergeBelow
            && preparedGeometry.PrepackedCellOrder is not null
            && preparedGeometry.PrepackedKeys is not null
            && preparedGeometry.PrepackedSurfaces is not null;
        if (usePrepacked)
        {
            coalesced = preparedGeometry!.CoalescedCount;
        }
        else if (mergeBelow > 0)
        {
            using (LoadTimeline.Phase("map.cell-coalesce"))
                coalesced = CoalesceSmallSurfaces(cells, cellClusters, mergeBelow,
                    key => key.WaterFace >= 0 || DepthOrdered(MaterialFor(key)),
                    key => key.WaterFace < 0 && key.TextureIndex >= 0 && key.TextureIndex < bsp.Textures.Length
                           && assets.GetShader(bsp.Textures[key.TextureIndex].ShaderName)?.PolygonOffset == true);
        }
        // O5: the mesh-pack + material-resolve loop — compute per-surface tangents and flat vertex arrays
        // in parallel across CPU cores first (or consume pre-packed arrays built off-thread), then submit
        // ArrayMesh.AddSurfaceFromArrays + scene-tree adds on the main thread.
        using (LoadTimeline.Phase("map.cell-meshes"))
        {
            bool dpRules = assets.DarkPlacesRules;
            bool worldCasts = WorldCastsShadows() || VortexArena.Game.Client.ShadowSettings.WorldCasts;
            bool dfbActive = VortexArena.Game.Client.DisplayFramebuffer.Active;

            List<(CellKey Cell, int StartJob, int JobCount)> cellOrder;
            SurfaceKey[] jobKeys;
            PackedSurfaceData[] packed;
            if (usePrepacked)
            {
                cellOrder = preparedGeometry!.PrepackedCellOrder!;
                jobKeys = preparedGeometry.PrepackedKeys!;
                packed = preparedGeometry.PrepackedSurfaces!;
            }
            else
            {
                cellOrder = new List<(CellKey Cell, int StartJob, int JobCount)>(cells.Count);
                var surfaceJobs = new List<(SurfaceKey Key, SurfaceBuilder Sb, bool Lightmapped, bool WithTangents, bool WithColor)>(cells.Count * 4);
                foreach (var cellKv in cells)
                {
                    int startJob = surfaceJobs.Count;
                    foreach (var kv in cellKv.Value)
                    {
                        SurfaceBuilder sb = kv.Value;
                        if (sb.Indices.Count == 0 || sb.Positions.Count == 0)
                            continue;
                        bool lightmapped = kv.Key.LightmapIndex >= 0 || kv.Key.LightmapIndex == AtlasLitKey;
                        bool vertexLit = kv.Key.LightmapIndex == VertexLitKey;
                        surfaceJobs.Add((kv.Key, sb, lightmapped, lightmapped || kv.Key.WaterFace >= 0, vertexLit || (dpRules && !lightmapped)));
                    }
                    if (surfaceJobs.Count > startJob)
                        cellOrder.Add((cellKv.Key, startJob, surfaceJobs.Count - startJob));
                }

                jobKeys = new SurfaceKey[surfaceJobs.Count];
                packed = new PackedSurfaceData[surfaceJobs.Count];
                if (surfaceJobs.Count >= 8)
                {
                    System.Threading.Tasks.Parallel.For(0, surfaceJobs.Count, j =>
                    {
                        var job = surfaceJobs[j];
                        jobKeys[j] = job.Key;
                        packed[j] = PreparePackedSurface(job.Sb, job.Lightmapped, job.WithTangents, job.WithColor);
                    });
                }
                else
                {
                    for (int j = 0; j < surfaceJobs.Count; j++)
                    {
                        var job = surfaceJobs[j];
                        jobKeys[j] = job.Key;
                        packed[j] = PreparePackedSurface(job.Sb, job.Lightmapped, job.WithTangents, job.WithColor);
                    }
                }
            }

            foreach (var (cellKey, startJob, jobCount) in cellOrder)
            {
                var cellMesh = new ArrayMesh();
                List<(int SurfaceIndex, ShaderMaterial BaseMaterial)>? cellDlightSurfaces = PieceBuild ? null : new();
                for (int i = 0; i < jobCount; i++)
                {
                    int j = startJob + i;
                    AddPackedSurface(cellMesh, in packed[j]);
                    Material mat = MaterialFor(jobKeys[j]);
                    cellMesh.SurfaceSetMaterial(i, mat); // facade never returns null (checkerboard fallback)
                    if (cellDlightSurfaces is not null && mat is ShaderMaterial sm
                        && (LightmapShader.IsLightmapShader(sm.Shader) || WorldMegaBatch.IsMegaBatchShader(sm.Shader)))
                        cellDlightSurfaces.Add((i, sm));
                    drawSurfaces++;
                }

                // The world never casts realtime shadows: static shadowing is lightmap-authoritative (the
                // LightmapShader is unshaded, so the sun's cascades can't change the world's own look anyway), and
                // keeping the map out of the directional shadow pass saves re-rendering every surface into every
                // cascade each frame.
                var cellInstance = new MeshInstance3D
                {
                    Name = cellKey.Level == 0
                        ? $"Geometry_{cellKey.X}_{cellKey.Y}_{cellKey.Z}"
                        : $"Geometry_L{cellKey.Level}_{cellKey.X}_{cellKey.Y}_{cellKey.Z}",
                    Mesh = cellMesh,
                    CastShadow = worldCasts
                        ? GeometryInstance3D.ShadowCastingSetting.On
                        : GeometryInstance3D.ShadowCastingSetting.Off,
                };
                VortexArena.Game.Client.ShadowSettings.RegisterWorldCell(cellInstance);
                if (cellDlightSurfaces is { Count: > 0 })
                    VortexArena.Game.Client.DpDynamicLightBuffer.RegisterWorldCell(cellInstance, cellMesh.GetAabb(), cellDlightSurfaces.ToArray());
                if (dfbActive) cellInstance.Layers = VortexArena.Game.Client.ShadowSettings.WorldCellLayer;
                root.AddChild(cellInstance);
                cellClusters.TryGetValue(cellKey, out HashSet<int>? clusters);
                pvsCells.Add((cellInstance, clusters is { Count: > 0 } ? System.Linq.Enumerable.ToArray(clusters) : System.Array.Empty<int>()));
                cellCount++;
            }
        }

        // Build the warpzone/portal "window" meshes and pocket decor before adding WorldPvsCuller so pocket decor
        // nodes are PVS-culled when behind walls (saves transparent-pass draws on occluded portals).
        using (LoadTimeline.Phase("map.portals"))
            BuildPortalSurfaces(root, bsp, assets, mapName, deluxe, atlas, portalFaces, decorFaces, cameraFaces,
                faceClusters, pvsCells, preparedGeometry?.PrebuiltMaterials);

        // (§12.8) PVS-driven cell visibility: the map's own precomputed vis hides cells behind walls — true
        // occlusion culling, conservative by construction (q3map2 vis is a superset of real visibility),
        // exactly the data DP culls with. Only wired when the map actually carries vis.
        if (pvs.HasVis && (pvsCells.Count > 0 || indexWorld is not null) && !PieceBuild)
            root.AddChild(new WorldPvsCuller(pvs, pvsCells, indexWorld));

        // (§12.8 A/B) Godot-native occlusion culling — orthogonal to the PVS culler, off by default
        // (r_occlusion_cull 0). Present on every map (no vis dependency); WorldOcclusion self-gates on the cvar.
        if (worldOccluder is not null)
            root.AddChild(new WorldOcclusion(worldOccluder));

        if (System.Environment.GetEnvironmentVariable("VORTEX_MEGABATCH_DIAG") == "1")
        {
            var wcCounts = new Dictionary<string, (int Cells, int Tris)>();
            foreach (var cellKv in cells)
                foreach (var kv in cellKv.Value)
                {
                    if (kv.Value.Indices.Count == 0) continue;
                    int ti = kv.Key.TextureIndex;
                    string sn = ti >= 0 && ti < bsp.Textures.Length ? bsp.Textures[ti].ShaderName : $"key({ti},{kv.Key.LightmapIndex})";
                    string label = $"{sn} (lm={kv.Key.LightmapIndex},wf={kv.Key.WaterFace},mat={MaterialFor(kv.Key).GetType().Name})";
                    wcCounts.TryGetValue(label, out var cur);
                    wcCounts[label] = (cur.Cells + 1, cur.Tris + kv.Value.Indices.Count / 3);
                }
            foreach (var kv in wcCounts)
                GD.Print($"[WorldCellDiag] {kv.Value.Cells} cells, {kv.Value.Tris} tris: {kv.Key}");
        }

        // Surface-material summary — guards the external-lightmap wiring (lightmapped=0 or a non-zero
        // lightmapMissing on a stock map means lightmaps stopped binding; see LoadLightmap / the map-name thread).
        if (!PieceBuild)
        GD.Print($"[MapLoader] '{mapName}' materials: lightmapped={nLit} vertexLit={nVtx} plain={nPlain}" +
                 (nLitMissing > 0 ? $" lightmapMissing={nLitMissing}" : string.Empty) +
                 (nTrans > 0 ? $" translucent={nTrans}" : string.Empty) +
                 $" glow={nGlow} normalMapped={nNormal} (deluxe={deluxe}, internalPages={bsp.Lightmaps.Length}" +
                 $", atlas={(atlas is not null ? $"{atlas.PageCount}p" : "none")}, cellSize={cellSize:0}, cells={cellCount}, surfaces={drawSurfaces}, coalesced={coalesced} below {mergeBelow} tris" +
                 (indexWorld is not null ? $", pvsStreams={indexWorld.StreamCount}" : string.Empty) +
                 (megaPlan is not null ? $", megaBatch={megaPlan.BucketMaterials.Count}b/{megaPlan.BatchedMaterials}m" : string.Empty) + ")");

        // One line when a texture the map references will not render — run off-thread so the read-only VFS
        // audit never adds main-thread latency to map.build.
        if (!PieceBuild)
            _ = System.Threading.Tasks.Task.Run(() => MissingTextures.LogLoadSummary(bsp, assets, mapName));

        return root;
    }

    /// <summary>Shared mesh in the BSP model's local coordinates. Apply the entity pose exactly once.</summary>
    internal static ArrayMesh? BuildInlineMapModel(BspData bsp, AssetSystem assets, string mapName, int modelIndex)
    {
        BspModel model = bsp.Models[modelIndex];
        var surfaces = new Dictionary<SurfaceKey, SurfaceBuilder>();
        float tolerance = SubdivisionTolerance();
        int end = System.Math.Min(bsp.Faces.Length, model.FirstFace + model.FaceCount);
        for (int i = System.Math.Max(0, model.FirstFace); i < end; i++)
        {
            BspFace face = bsp.Faces[i];
            if (ShouldSkip(bsp, assets, face.TextureIndex))
                continue;
            if (face.Type is BspFaceType.Flat or BspFaceType.Mesh && face.IndexCount > 0 && face.VertexCount > 0)
                AppendPolygonFace(GetSurface(surfaces, face.TextureIndex, LightmapKeyForFace(bsp, assets, face)), bsp, face, i);
            else if (face.Type == BspFaceType.Patch)
            {
                var tessellation = BezierPatch.Tessellate(face, bsp.Vertices, BezierPatch.SubdivisionsFor(face, bsp.Vertices, tolerance));
                if (tessellation is not null)
                    AppendTessellation(GetSurface(surfaces, face.TextureIndex, LightmapKeyForFace(bsp, assets, face)), tessellation, i);
            }
        }

        bool deluxe = EffectiveDeluxemapped(bsp, assets, mapName);
        var mesh = new ArrayMesh();
        foreach (var (key, surface) in surfaces)
        {
            if (surface.Indices.Count == 0 || surface.Positions.Count == 0)
                continue;
            bool lightmapped = key.LightmapIndex >= 0;
            PackSurface(mesh, surface, lightmapped, withTangents: lightmapped || IsWater(bsp, assets, key.TextureIndex),
                withColor: key.LightmapIndex == VertexLitKey || (assets.DarkPlacesRules && !lightmapped));
            mesh.SurfaceSetMaterial(mesh.GetSurfaceCount() - 1, ResolveSurfaceMaterial(bsp, assets, key, mapName, deluxe));
        }
        return mesh.GetSurfaceCount() == 0 ? null : mesh;
    }

    internal static MeshInstance3D InlineInstance(ArrayMesh mesh) => new()
    {
        Mesh = mesh,
        CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
    };

    // ---- Warpzone / portal surfaces (the see-through portal "window" meshes) ----------------------------------

    /// <summary>True when the face's shader is a CAMERA/portal surface — Base only camera-renders a surface whose
    /// shader carries the <c>dpcamera</c> directive (DP's r_water portal pass; e.g. <c>effects_warpzone/wavy</c>),
    /// so consult the parsed <see cref="ShaderDef.Camera"/> first. The sibling warpzone decor — the additive
    /// <c>blueedge</c>/<c>rededge</c> rims and the opaque <c>warpzone_backdrop</c> — carries NO dpcamera and must
    /// stay in the normal merged-mesh pipeline with its authored material (previously the name test pulled ALL
    /// <c>effects_warpzone/</c> faces out as portal windows: the coplanar rim then z-fought the real window with a
    /// duplicate portal quad, and the interior backdrop rendered as a bogus third portal). The name patterns remain
    /// only as the fallback for a portal-ish shader with no parsed def (a mirror without a script).</summary>
    private static bool IsPortalCameraShader(BspData bsp, AssetSystem assets, int textureIndex)
    {
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;
        string name = (bsp.Textures[textureIndex].ShaderName ?? string.Empty).Replace('\\', '/');
        ShaderDef? def = assets.GetShader(name);
        if (def is not null)
            return def.Dp.Camera; // authoritative: dpcamera == a portal window; rims/backdrops stay normal faces
        string n = name.ToLowerInvariant();
        // A single downloaded map can lack the shared pack containing dp_camera.
        // Match only the window, never its coplanar edge art or backdrop.
        return n.EndsWith("/effects_warpzone/wavy", StringComparison.Ordinal)
            || n.Contains("/portals/") || n.StartsWith("portals/", StringComparison.Ordinal)
            || n.Contains("portals_") || n.Contains("mirror");
    }

    /// <summary>True for warpzone pocket DECOR — an <c>effects_warpzone/</c> shader WITHOUT <c>dpcamera</c> (the
    /// backdrop + blueedge/rededge rims). Rendered normally for the player, but pulled into its own node so the
    /// portal cameras (which sit inside the pocket, behind the exit plane) can cull it — the backdrop otherwise
    /// fills the portal view (see <see cref="VortexArena.Game.Client.PortalRenderer"/>).</summary>
    private static bool IsWarpzoneDecorShader(BspData bsp, AssetSystem assets, int textureIndex)
    {
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;
        string name = (bsp.Textures[textureIndex].ShaderName ?? string.Empty).Replace('\\', '/');
        if (!name.ToLowerInvariant().Contains("/effects_warpzone/"))
            return false;
        return assets.GetShader(name) is not { Dp.Camera: true }; // the camera window itself is NOT decor
    }

    /// <summary>
    /// Rebuild the warpzone/portal faces as their own <see cref="MeshInstance3D"/> nodes under a "Portals" child
    /// (one per coplanar group = one warpzone surface), each tagged via node metadata with its plane (QUAKE origin
    /// + normal) so <see cref="VortexArena.Game.Client.PortalRenderer"/> can match it to a warpzone and swap in a
    /// live see-through render. They carry the existing dark-mirror placeholder material, so a map with no
    /// PortalRenderer (or an unmatched surface) renders EXACTLY as before — this only adds addressable meshes.
    /// </summary>
    private static Dictionary<int, int> CameraFaceOwners(BspData bsp, bool includeEmbeddedMonitors)
    {
        var owners = new Dictionary<int, int>();
        // The server may replace map entities independently. Keep the embedded camera surfaces
        // addressable on remote clients even when their mounted .ent omits the camera class.
        var entities = includeEmbeddedMonitors && bsp.EmbeddedEntities is { } embedded
            ? bsp.Entities.Concat(embedded) : bsp.Entities;
        foreach (var entity in entities)
        {
            if (!entity.TryGetValue("classname", out string? classname)
                || classname is not ("func_camera" or "func_warpzone_camera")
                || !entity.TryGetValue("model", out string? model) || !model.StartsWith('*')
                || !int.TryParse(model.AsSpan(1), out int index) || index <= 0 || index >= bsp.Models.Length)
                continue;

            BspModel brush = bsp.Models[index];
            for (int i = brush.FirstFace; i < brush.FirstFace + brush.FaceCount; i++)
                owners[i] = index;
        }
        return owners;
    }

    private static void BuildPortalSurfaces(Node3D root, BspData bsp, AssetSystem assets, string mapName, bool deluxe,
        LightmapAtlas? atlas, List<int> portalFaces, List<int> decorFaces, Dictionary<int, List<int>> cameraFaces,
        int[][]? faceClusters, List<(MeshInstance3D Node, int[] Clusters)> pvsCells,
        System.Collections.Concurrent.ConcurrentDictionary<SurfaceKey, Material>? prebuiltMaterials = null)
    {
        if (portalFaces.Count == 0 && decorFaces.Count == 0 && cameraFaces.Count == 0)
            return;

        var portalsRoot = new Node3D { Name = "Portals" };
        int built = BuildPortalGroup(portalsRoot, bsp, assets, mapName, deluxe, atlas, portalFaces, decor: false, 0,
            faceClusters, pvsCells, prebuiltMaterials: prebuiltMaterials);
        int decor = BuildPortalGroup(portalsRoot, bsp, assets, mapName, deluxe, atlas, decorFaces, decor: true, built,
            faceClusters, pvsCells, prebuiltMaterials: prebuiltMaterials);
        int cameras = 0;
        foreach (var (model, faces) in cameraFaces)
            cameras += BuildPortalGroup(portalsRoot, bsp, assets, mapName, deluxe, atlas, faces, decor: false,
                built + cameras, faceClusters, pvsCells, cameraModel: model, prebuiltMaterials: prebuiltMaterials);
        if (built + decor + cameras > 0)
            root.AddChild(portalsRoot);
        if (!PieceBuild)
            GD.Print($"[MapLoader] '{mapName}' portal surfaces: {built} (from {portalFaces.Count} faces)"
                + (decor > 0 ? $", pocket decor: {decor} (from {decorFaces.Count} faces)" : "")
                + (cameras > 0 ? $", fixed camera surfaces: {cameras}" : ""));
    }

    /// <summary>One coplanar-grouped build pass for <see cref="BuildPortalSurfaces"/>: window faces get the
    /// <c>wz_origin</c>/<c>wz_normal</c> plane metas (PortalRenderer matches + swaps in the live render); DECOR
    /// faces (backdrop/rims) get <c>wz_decor</c> and keep their authored material — PortalRenderer only moves
    /// them onto the portal-excluded render layer. Returns the number of nodes built.</summary>
    private static int BuildPortalGroup(Node3D portalsRoot, BspData bsp, AssetSystem assets, string mapName,
        bool deluxe, LightmapAtlas? atlas, List<int> faces, bool decor, int nameBase,
        int[][]? faceClusters, List<(MeshInstance3D Node, int[] Clusters)> pvsCells, int cameraModel = 0,
        System.Collections.Concurrent.ConcurrentDictionary<SurfaceKey, Material>? prebuiltMaterials = null)
    {
        if (faces.Count == 0)
            return 0;

        // Coplanar grouping: quantize each face's plane (Quake normal direction + plane distance) so the (often
        // several) faces of one warpzone surface collapse into a single window mesh. Decor also groups by texture
        // (a rim and a backdrop must not merge even if somehow coplanar).
        // Two moving windows can be coplanar at load and separate later. Keep each
        // inline model's mesh independent and retain its identity for late joins.
        var groupFaces = new Dictionary<(long, long, long, long, int, int Brush), List<int>>();
        var groupPlane = new Dictionary<(long, long, long, long, int, int), (NVec3 NSum, NVec3 OSum, int N, int Lm)>();
        foreach (int fi in faces)
        {
            BspFace face = bsp.Faces[fi];
            FacePlaneQuake(bsp, face, out NVec3 nq, out NVec3 oq);
            NVec3 nn = nq.LengthSquared() > 1e-9f ? NVec3.Normalize(nq) : new NVec3(0f, 0f, 1f);
            int brush = 0;
            for (int m = 1; m < bsp.Models.Length; m++)
            {
                var model = bsp.Models[m];
                if (fi < model.FirstFace || fi >= model.FirstFace + model.FaceCount) continue;
                brush = m;
                break;
            }
            var key = (
                (long)MathF.Round(nn.X * 32f), (long)MathF.Round(nn.Y * 32f), (long)MathF.Round(nn.Z * 32f),
                (long)MathF.Round(NVec3.Dot(oq, nn) / 8f), // 8-unit plane-distance buckets
                decor ? face.TextureIndex : 0, brush);
            if (!groupFaces.TryGetValue(key, out List<int>? list))
            {
                list = new List<int>();
                groupFaces[key] = list;
                groupPlane[key] = (NVec3.Zero, NVec3.Zero, 0, LightmapKeyForFace(bsp, assets, face));
            }
            list.Add(fi);
            (NVec3 NSum, NVec3 OSum, int N, int Lm) acc = groupPlane[key];
            groupPlane[key] = (acc.NSum + nn, acc.OSum + oq, acc.N + 1, acc.Lm);
        }

        int built = 0;
        foreach (var kv in groupFaces)
        {
            var sb = new SurfaceBuilder();
            int tex = bsp.Faces[kv.Value[0]].TextureIndex;
            foreach (int fi in kv.Value)
                AppendPolygonFace(sb, bsp, bsp.Faces[fi], fi);
            if (sb.Indices.Count == 0 || sb.Positions.Count == 0)
                continue;

            (NVec3 NSum, NVec3 OSum, int N, int Lm) acc = groupPlane[kv.Key];
            (Vector2 Offset, Vector2 Scale) pageUv = default;
            bool useAtlas = decor && atlas is not null && acc.Lm >= 0 && atlas.PageUv.TryGetValue(acc.Lm, out pageUv);
            if (useAtlas)
            {
                for (int i = 0; i < sb.Uv2.Count; i++)
                {
                    Vector2 u = sb.Uv2[i];
                    sb.Uv2[i] = new Vector2(pageUv.Offset.X + u.X * pageUv.Scale.X, pageUv.Offset.Y + u.Y * pageUv.Scale.Y);
                }
            }
            var mesh = new ArrayMesh();
            // Decor keeps its authored (potentially lightmapped) look; the window gets the placeholder that the
            // PortalRenderer material override replaces. Reuse the packed lightmap atlas when present instead
            // of re-decoding/uploading standalone 2048x2048 lm_NNNN/deluxemap pages on the main thread.
            PackSurface(mesh, sb, lightmapped: decor && acc.Lm >= 0, withTangents: false, withColor: false);
            SurfaceKey portalMatKey = useAtlas
                ? new SurfaceKey(tex, AtlasLitKey)
                : new SurfaceKey(tex, decor ? acc.Lm : -1);
            Material? cachedPortalMat = null;
            bool hitPre = prebuiltMaterials is not null && prebuiltMaterials.TryGetValue(portalMatKey, out cachedPortalMat);
            Material decorMat = hitPre
                ? cachedPortalMat!
                : useAtlas
                    ? ResolveAtlasSurfaceMaterial(bsp, assets, tex, atlas!)
                    : ResolveSurfaceMaterial(bsp, assets, portalMatKey, mapName, deluxe);
            // The blueedge/rededge RIM is an ADDITIVE glow decal (Q3 `blendfunc GL_SRC_ALPHA GL_ONE`) sitting a
            // hair IN FRONT of the window plane, spanning the whole window. When its blend is lost it compiles
            // to an OPAQUE StandardMaterial3D — a solid near-black quad that covers the portal entirely (THE
            // original "portal shows black" — it predates the portal renderer). Re-impose the authored additive
            // blend on the standard-material fallback path.
            if (decor)
                KeepRimAdditive(decorMat, bsp.Textures[tex].ShaderName);
            mesh.SurfaceSetMaterial(0, decorMat);

            NVec3 planeN = acc.NSum.LengthSquared() > 1e-9f ? NVec3.Normalize(acc.NSum) : new NVec3(0f, 0f, 1f);
            NVec3 planeO = acc.OSum / MathF.Max(1, acc.N);

            var mi = new MeshInstance3D
            {
                Name = decor ? $"PortalDecor_{nameBase + built}" : $"Portal_{nameBase + built}",
                Mesh = mesh,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            if (decor)
            {
                mi.SetMeta("wz_decor", true);
                if (faceClusters is not null)
                {
                    var clusters = new HashSet<int>();
                    foreach (int fi in kv.Value)
                        if (fi >= 0 && fi < faceClusters.Length)
                            foreach (int c in faceClusters[fi])
                                clusters.Add(c);
                    if (clusters.Count > 0)
                        pvsCells.Add((mi, System.Linq.Enumerable.ToArray(clusters)));
                }
            }
            else
            {
                // QUAKE-space plane (stored raw in a Vector3 holder), for PortalRenderer to match against the
                // WarpzoneManager zones (also Quake). NOT Coords-converted — the renderer reads them back as Quake.
                mi.SetMeta("wz_origin", new Vector3(planeO.X, planeO.Y, planeO.Z));
                mi.SetMeta("wz_normal", new Vector3(planeN.X, planeN.Y, planeN.Z));
                // The camera override replaces the whole material. Carry the authored
                // refraction stage over to it, leaving plain monitors untouched.
                if (cameraModel == 0)
                    SetWindowRefraction(mi, assets, bsp.Textures[tex].ShaderName);
            }
            if (cameraModel != 0)
                mi.SetMeta("wz_camera_model", cameraModel);
            else if (kv.Key.Brush > 0)
            {
                string brushModel = "*" + kv.Key.Brush;
                mi.SetMeta("wz_brush", brushModel);
                // Carry authored warpzone_fadestart / warpzone_fadeend keys (e.g. space-elevator 800/1200,
                // geoplanetary 1400/1600, runningman 1000/1200) so PortalRenderer skips distant portal renders.
                if (bsp.Entities is { Count: > 0 })
                {
                    for (int ei = 0; ei < bsp.Entities.Count; ei++)
                    {
                        var ent = bsp.Entities[ei];
                        if (ent.TryGetValue("model", out string? em) && em == brushModel
                            && ent.TryGetValue("classname", out string? cn) && cn == "trigger_warpzone")
                        {
                            SetWindowFade(mi, ent);
                            break;
                        }
                    }
                }
            }
            portalsRoot.AddChild(mi);
            built++;
        }
        return built;
    }

    /// <summary>Give a warpzone rim (<c>blueedge</c>, <c>rededge</c>) back its additive blend when it was lost, so it
    /// does not cover the window with an opaque sheet.</summary>
    private static void KeepRimAdditive(Material? material, string? shaderName)
    {
        if (material is not StandardMaterial3D std
            || !(shaderName ?? "").Replace('\\', '/').Contains("edge", System.StringComparison.OrdinalIgnoreCase)
            || (std.BlendMode == BaseMaterial3D.BlendModeEnum.Add && std.ShadingMode == BaseMaterial3D.ShadingModeEnum.Unshaded))
            return;
        std.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        std.BlendMode = BaseMaterial3D.BlendModeEnum.Add;
        std.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
        std.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
    }

    /// <summary>Carry a window shader's waves (<c>dp_refract</c>) on its node, for the renderer that replaces the
    /// material with the live view.</summary>
    internal static void SetWindowRefraction(MeshInstance3D window, AssetSystem assets, string? shaderName)
    {
        if (string.IsNullOrEmpty(shaderName) || assets.GetShader(shaderName) is not { Dp.Refract: { } refract } def)
            return;
        foreach (var stage in def.Stages)
        {
            if (stage.IsLightmap || string.IsNullOrEmpty(stage.MapTexture)) continue;
            var normal = assets.LoadTexture(AssetPaths.StripImageExtension(stage.MapTexture) + "_norm");
            // Generic linked windows (Glowplant) have only a transparent
            // stage. Use the shared warpzone waves when no normal was authored.
            Vector2 scroll = Vector2.Zero;
            if (normal is null)
            {
                normal = assets.LoadTexture("textures/effects_warpzone/wavy_norm");
                if (normal is null) continue;
                scroll = new Vector2(0.06f, 0.06f);
            }
            foreach (var mod in stage.TcMods)
                if (mod.Type == TcModType.Scroll) scroll += new Vector2(mod.P(0), mod.P(1));
            window.SetMeta("wz_normal_map", normal);
            window.SetMeta("wz_scroll", scroll);
            window.SetMeta("wz_refract", refract.Factor);
            break;
        }
    }

    /// <summary>Carry a warpzone's authored fade distances on its window, so distant ones are not rendered.</summary>
    internal static void SetWindowFade(MeshInstance3D window, IReadOnlyDictionary<string, string> warpzone)
    {
        Set("warpzone_fadestart", "wz_fadestart");
        Set("warpzone_fadeend", "wz_fadeend");

        void Set(string key, string meta)
        {
            if (warpzone.TryGetValue(key, out string? text)
                && float.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float distance)
                && distance > 0f)
                window.SetMeta(meta, distance);
        }
    }

    /// <summary>Area-unweighted plane of a BSP face in QUAKE space (centroid + averaged vertex normal).</summary>
    private static void FacePlaneQuake(BspData bsp, BspFace face, out NVec3 normalQuake, out NVec3 originQuake)
    {
        NVec3 nSum = NVec3.Zero, oSum = NVec3.Zero;
        int c = 0;
        for (int v = 0; v < face.VertexCount; v++)
        {
            int src = face.FirstVertex + v;
            if (src < 0 || src >= bsp.Vertices.Length)
                continue;
            BspVertex bv = bsp.Vertices[src];
            nSum += bv.Normal;
            oSum += bv.Position;
            c++;
        }
        normalQuake = c > 0 ? nSum : new NVec3(0f, 0f, 1f);
        originQuake = c > 0 ? oSum / c : NVec3.Zero;
    }

    /// <summary>
    /// Mark every render face that belongs to a filtered-out inline brush model. The BSP models lump gives each
    /// <c>"*N"</c> model a contiguous face range <c>[FirstFace, FirstFace+FaceCount)</c>; a face index in a
    /// dropped model's range is masked so <see cref="BuildMap"/> skips it. Returns null when nothing is dropped
    /// (the common case) so the per-face check is free. Model 0 (worldspawn) is never dropped.
    /// </summary>
    private static bool[]? BuildDroppedFaceMask(BspData bsp, IReadOnlySet<int>? droppedSubmodels)
    {
        if (droppedSubmodels is null || droppedSubmodels.Count == 0 || bsp.Models.Length == 0)
            return null;

        var mask = new bool[bsp.Faces.Length];
        bool any = false;
        foreach (int mi in droppedSubmodels)
        {
            if (mi < 1 || mi >= bsp.Models.Length)
                continue;
            BspModel m = bsp.Models[mi];
            int end = m.FirstFace + m.FaceCount;
            for (int fi = m.FirstFace; fi < end; fi++)
                if (fi >= 0 && fi < mask.Length)
                {
                    mask[fi] = true;
                    any = true;
                }
        }
        return any ? mask : null;
    }

    private static bool IsWater(BspData bsp, AssetSystem assets, int texture)
        => assets.DarkPlacesRules && (uint)texture < (uint)bsp.Textures.Length
            && assets.GetShader(bsp.Textures[texture].ShaderName)?.Dp.Water is not null;

    private static SurfaceBuilder GetSurface(Dictionary<SurfaceKey, SurfaceBuilder> surfaces, int texture, int lightmap, int waterFace = -1)
    {
        // LightmapKeyForFace already returns the canonical key (>=0 page slot, -1 unlit, or VertexLitKey),
        // so pass it through verbatim — do NOT collapse negatives, that would merge vertex-lit with unlit.
        var key = new SurfaceKey(texture, lightmap, waterFace);
        if (!surfaces.TryGetValue(key, out var sb))
        {
            sb = new SurfaceBuilder();
            surfaces[key] = sb;
        }
        return sb;
    }

    /// <summary>Append one polygon/mesh face's vertex window + index window into a surface (Quake->Godot).
    /// <paramref name="faceIndex"/> tags each appended triangle for the §12.8 cell→cluster regroup.</summary>
    private static void AppendPolygonFace(SurfaceBuilder sb, BspData bsp, BspFace face, int faceIndex)
    {
        int baseIndex = sb.Positions.Count;
        int indexBase = sb.Indices.Count;

        // Copy this face's vertex range [FirstVertex, FirstVertex+VertexCount).
        for (int v = 0; v < face.VertexCount; v++)
        {
            int src = face.FirstVertex + v;
            if (src < 0 || src >= bsp.Vertices.Length)
            {
                sb.Positions.Add(Vector3.Zero);
                sb.Normals.Add(Vector3.Up);
                sb.Uvs.Add(Vector2.Zero);
                sb.Uv2.Add(Vector2.Zero);
                sb.Colors.Add(Colors.White); // keep COLOR aligned with the other channels
                continue;
            }
            BspVertex bv = bsp.Vertices[src];
            sb.Positions.Add(Coords.ToGodot(bv.Position));
            sb.Normals.Add(Coords.ToGodot(bv.Normal));
            sb.Uvs.Add(new Vector2(bv.TexCoord.X, bv.TexCoord.Y));
            sb.Uv2.Add(new Vector2(bv.LightmapCoord.X, bv.LightmapCoord.Y));
            sb.Colors.Add(new Color(bv.Color.R / 255f, bv.Color.G / 255f, bv.Color.B / 255f, bv.Color.A / 255f));
        }

        // Indices are mesh-local into Triangles, relative to FirstVertex; rebase onto baseIndex.
        int end = face.FirstIndex + face.IndexCount;
        for (int e = face.FirstIndex; e < end; e++)
        {
            if (e < 0 || e >= bsp.Triangles.Length)
                continue;
            int local = bsp.Triangles[e]; // 0-based within this face's vertex window
            if (local < 0 || local >= face.VertexCount)
                local = 0;
            sb.Indices.Add(baseIndex + local);
        }

        // Tag each complete triangle just appended with its source face (parallel to Indices/3).
        for (int t = (sb.Indices.Count - indexBase) / 3; t > 0; t--)
            sb.TriangleFaces.Add(faceIndex);
    }

    /// <summary>Append a tessellated bezier patch (Quake-space vertices) into a surface (Quake->Godot).
    /// <paramref name="faceIndex"/> tags each appended triangle for the §12.8 cell→cluster regroup.</summary>
    private static void AppendTessellation(SurfaceBuilder sb, BezierPatch.Tessellation tess, int faceIndex)
    {
        int baseIndex = sb.Positions.Count;
        int indexBase = sb.Indices.Count;

        for (int i = 0; i < tess.Vertices.Count; i++)
        {
            BezierPatch.PatchVertex pv = tess.Vertices[i];
            sb.Positions.Add(Coords.ToGodot(pv.Position));
            sb.Normals.Add(Coords.ToGodot(pv.Normal));
            sb.Uvs.Add(new Vector2(pv.TexCoord.X, pv.TexCoord.Y));
            sb.Uv2.Add(new Vector2(pv.LightmapCoord.X, pv.LightmapCoord.Y));
            sb.Colors.Add(Colors.White); // patches carry no per-vertex color; a vertex-lit patch renders fullbright
        }

        for (int i = 0; i < tess.Indices.Count; i++)
            sb.Indices.Add(baseIndex + tess.Indices[i]);

        // Tag each complete triangle just appended with its source patch face (parallel to Indices/3).
        for (int t = (sb.Indices.Count - indexBase) / 3; t > 0; t--)
            sb.TriangleFaces.Add(faceIndex);
    }

    /// <summary>
    /// Add the accumulated buffers as one ArrayMesh surface (UV2 only when lightmapped). When
    /// <paramref name="withTangents"/> is set, a per-vertex tangent array is generated and attached so the
    /// lightmap shader can rotate the deluxe light direction into the surface tangent frame (DP
    /// MODE_LIGHTDIRECTIONMAP_MODELSPACE); every lightmapped surface requests it, and the deluxe diffuse
    /// path is its only consumer.
    /// </summary>
    private const uint MegaCustomFormatFlags =
        ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
        | (uint)Mesh.ArrayFormat.FormatCustom0
        | ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
        | (uint)Mesh.ArrayFormat.FormatCustom1;

    private static Godot.Collections.Array BuildSurfaceArrays(SurfaceBuilder sb, bool lightmapped,
        bool withTangents, bool withColor, out Mesh.ArrayFormat extraFlags)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = sb.Positions.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = sb.Normals.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = sb.Uvs.ToArray();
        if (lightmapped)
            arrays[(int)Mesh.ArrayType.TexUV2] = sb.Uv2.ToArray();
        if (withTangents)
            arrays[(int)Mesh.ArrayType.Tangent] = sb.Tangents is { Count: > 0 } ? sb.Tangents.ToArray() : BuildTangents(sb);
        if (withColor)
            arrays[(int)Mesh.ArrayType.Color] = sb.Colors.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = sb.Indices.ToArray();

        if (sb.Custom0 is { Count: > 0 } && sb.Custom1 is { Count: > 0 })
        {
            arrays[(int)Mesh.ArrayType.Custom0] = sb.Custom0.ToArray();
            arrays[(int)Mesh.ArrayType.Custom1] = sb.Custom1.ToArray();
            extraFlags = (Mesh.ArrayFormat)MegaCustomFormatFlags;
        }
        else
        {
            extraFlags = 0;
        }
        return arrays;
    }

    internal readonly struct PackedSurfaceData
    {
        public readonly Vector3[] Positions;
        public readonly Vector3[] Normals;
        public readonly Vector2[] Uvs;
        public readonly Vector2[]? Uv2;
        public readonly float[]? Tangents;
        public readonly Color[]? Colors;
        public readonly float[]? Custom0;
        public readonly float[]? Custom1;
        public readonly int[] Indices;

        public PackedSurfaceData(Vector3[] positions, Vector3[] normals, Vector2[] uvs,
            Vector2[]? uv2, float[]? tangents, Color[]? colors, float[]? custom0, float[]? custom1, int[] indices)
        {
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            Uv2 = uv2;
            Tangents = tangents;
            Colors = colors;
            Custom0 = custom0;
            Custom1 = custom1;
            Indices = indices;
        }
    }

    private static PackedSurfaceData PreparePackedSurface(SurfaceBuilder sb, bool lightmapped,
        bool withTangents, bool withColor)
    {
        bool hasCustom = sb.Custom0 is { Count: > 0 } && sb.Custom1 is { Count: > 0 };
        return new PackedSurfaceData(
            sb.Positions.ToArray(),
            sb.Normals.ToArray(),
            sb.Uvs.ToArray(),
            lightmapped ? sb.Uv2.ToArray() : null,
            withTangents ? (sb.Tangents is { Count: > 0 } ? sb.Tangents.ToArray() : BuildTangents(sb)) : null,
            withColor ? sb.Colors.ToArray() : null,
            hasCustom ? sb.Custom0!.ToArray() : null,
            hasCustom ? sb.Custom1!.ToArray() : null,
            sb.Indices.ToArray());
    }

    private static void AddPackedSurface(ArrayMesh mesh, in PackedSurfaceData data)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = data.Positions;
        arrays[(int)Mesh.ArrayType.Normal] = data.Normals;
        arrays[(int)Mesh.ArrayType.TexUV] = data.Uvs;
        if (data.Uv2 is not null)
            arrays[(int)Mesh.ArrayType.TexUV2] = data.Uv2;
        if (data.Tangents is not null)
            arrays[(int)Mesh.ArrayType.Tangent] = data.Tangents;
        if (data.Colors is not null)
            arrays[(int)Mesh.ArrayType.Color] = data.Colors;
        arrays[(int)Mesh.ArrayType.Index] = data.Indices;

        if (data.Custom0 is not null && data.Custom1 is not null)
        {
            arrays[(int)Mesh.ArrayType.Custom0] = data.Custom0;
            arrays[(int)Mesh.ArrayType.Custom1] = data.Custom1;
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, (Mesh.ArrayFormat)MegaCustomFormatFlags);
        }
        else
        {
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        }
    }

    private static void PackSurface(ArrayMesh mesh, SurfaceBuilder sb, bool lightmapped,
        bool withTangents = false, bool withColor = false)
    {
        PackedSurfaceData data = PreparePackedSurface(sb, lightmapped, withTangents, withColor);
        AddPackedSurface(mesh, in data);
    }

    /// <summary>
    /// Build Godot's packed per-vertex tangent array (4 floats/vertex: xyz tangent + handedness w) for a
    /// lightmapped surface. The lightmap shader needs the tangent frame (DP VectorS/T/R =
    /// tangent/binormal/normal) to rotate the modelspace deluxe light direction into tangentspace and apply
    /// the <c>dot(N, lightdir)</c> diffuse term (<c>shader_glsl.h</c> MODE_LIGHTDIRECTIONMAP_MODELSPACE).
    ///
    /// Tangents are accumulated per triangle from the albedo-UV gradient (Lengyel's method) and then
    /// Gram-Schmidt orthonormalized against the vertex normal, so {tangent, binormal, normal} is an
    /// orthonormal basis. For a flat surface (no per-surface normalmap) only the normal axis affects the
    /// shaded result, so the in-plane tangent direction is not critical — but a valid, orthonormal frame is.
    /// All inputs are already Godot-space (positions/normals were converted at append time).
    /// </summary>
    private static float[] BuildTangents(SurfaceBuilder sb)
    {
        int n = sb.Positions.Count;
        var tangentAccum = new Vector3[n];   // ∂P/∂u direction, summed over adjacent triangles
        var bitangentAccum = new Vector3[n]; // ∂P/∂v direction, summed (used only for the handedness sign)

        for (int i = 0; i + 2 < sb.Indices.Count; i += 3)
        {
            int i0 = sb.Indices[i], i1 = sb.Indices[i + 1], i2 = sb.Indices[i + 2];
            Vector3 e1 = sb.Positions[i1] - sb.Positions[i0];
            Vector3 e2 = sb.Positions[i2] - sb.Positions[i0];
            Vector2 du1 = sb.Uvs[i1] - sb.Uvs[i0];
            Vector2 du2 = sb.Uvs[i2] - sb.Uvs[i0];

            float det = du1.X * du2.Y - du2.X * du1.Y;
            if (Mathf.Abs(det) < 1e-12f)
                continue; // degenerate UV mapping on this triangle; neighbors define the vertex tangent
            float r = 1.0f / det;
            Vector3 t = (e1 * du2.Y - e2 * du1.Y) * r;
            Vector3 b = (e2 * du1.X - e1 * du2.X) * r;

            tangentAccum[i0] += t; tangentAccum[i1] += t; tangentAccum[i2] += t;
            bitangentAccum[i0] += b; bitangentAccum[i1] += b; bitangentAccum[i2] += b;
        }

        var tangents = new float[n * 4];
        for (int v = 0; v < n; v++)
        {
            Vector3 nrm = sb.Normals[v];
            // Gram-Schmidt: project the accumulated tangent onto the plane perpendicular to the normal.
            Vector3 t = tangentAccum[v] - nrm * nrm.Dot(tangentAccum[v]);
            if (t.LengthSquared() < 1e-12f)
            {
                // No usable UV gradient here (flat-shaded/degenerate): synthesize any in-plane tangent so the
                // frame stays orthonormal. The shaded result for a flat surface does not depend on which one.
                Vector3 axis = Mathf.Abs(nrm.Z) < 0.99f ? Vector3.Back : Vector3.Right;
                t = nrm.Cross(axis);
            }
            t = t.Normalized();
            // Handedness w so Godot reconstructs BINORMAL = cross(NORMAL, TANGENT) * w in the UV-v direction.
            float w = nrm.Cross(t).Dot(bitangentAccum[v]) < 0.0f ? -1.0f : 1.0f;
            tangents[v * 4 + 0] = t.X;
            tangents[v * 4 + 1] = t.Y;
            tangents[v * 4 + 2] = t.Z;
            tangents[v * 4 + 3] = w;
        }
        return tangents;
    }

    /// <summary>
    /// Resolve the material for a surface. Lightmapped surfaces get a lightmap shader material built from
    /// the page texture (internal page uploaded as an <see cref="ImageTexture"/>, or an external
    /// <c>lm_NNNN</c> image) combined with the shader's albedo. Non-lightmapped surfaces resolve straight
    /// from the shader name. Falls back to a plain shader-name material if a lightmap texture is missing.
    ///
    /// On a deluxemapped map the matching deluxe page is also bound so the lightmap shader can apply the
    /// directional re-modulation (DP MODE_LIGHTDIRECTIONMAP_MODELSPACE). A static <c>tcMod scale</c> on the
    /// albedo stage (e.g. <c>map_catharsis/chain</c> — <c>tcMod scale 2 2</c>) is folded into the albedo UV
    /// scale (DP Q3TCMOD_SCALE), leaving the baked lightmap UV2 untouched.
    /// </summary>
    private static Material ResolveSurfaceMaterial(BspData bsp, AssetSystem assets, SurfaceKey key, string mapName, bool deluxe)
    {
        string shaderName = (key.TextureIndex >= 0 && key.TextureIndex < bsp.Textures.Length)
            ? bsp.Textures[key.TextureIndex].ShaderName
            : string.Empty;

        if (key.LightmapIndex == VertexLitKey)
        {
            // q3map2 vertex-lit surface (negative lightmap index, no .shader entry): modulate the diffuse by
            // the per-vertex COLOR, unshaded (DP MODE_VERTEXCOLOR). No shader exists for this name — that is
            // what classified it vertex-lit — so the albedo is the texture of that name; a null albedo falls
            // back to white (pure vertex lighting, the same as a missing diffuse on the lightmap path).
            if (assets.DarkPlacesRules)
            {
                // DarkPlaces adds the texture's _glow companion to a vertex-lit surface as to any other.
                AssetSystem.LightmapDiffuse plain = assets.ResolveLightmapDiffuse(shaderName);
                return LightmapShader.MakeMaterial(plain.Texture, null, glow: plain.Glow, vertexLit: true, worldCellScoped: !PieceBuild);
            }
            return LightmapShader.MakeMaterial(assets.LoadTexture(shaderName), null, vertexLit: true, worldCellScoped: !PieceBuild);
        }

        if (key.LightmapIndex >= 0)
        {
            Texture2D? lightmapTex = LoadLightmap(bsp, assets, key.LightmapIndex, mapName, deluxe);
            if (lightmapTex is not null)
            {
                // Albedo resolves through the shader's DIFFUSE STAGE, not a bare LoadTexture(shaderName): a Q3
                // shader's color image lives in a stage, so a shadered surface would otherwise come back white
                // (untextured). This also carries the diffuse stage's alpha-test cutoff (masked grates/foliage)
                // and static tcMod scale (DP Q3TCMOD_SCALE). A pure-shader/$lightmap surface yields a null
                // texture → the lightmap shader falls back to white (lighting only, no diffuse).
                if (assets.DarkPlacesRules && assets.GetShader(shaderName) is { } def
                    && DpSurfaceShader.CompileLightmapped(def, assets, lightmapTex) is { } faithful)
                    return faithful;   // a blended, animated or terrain-blended lit surface, by DarkPlaces' rules
                AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);

                // Deluxemapped maps: bind the matching light-direction page so the lightmap shader applies
                // the 1/max(0.25, lightnormal.z) directional rescale (DP shader_glsl.h). Faces address the
                // de-interleaved Deluxemaps array with the same (already-halved) index as Lightmaps.
                Texture2D? deluxeTex = LoadDeluxemap(bsp, assets, key.LightmapIndex, mapName, deluxe);

                // Built directly (not via the AssetSystem facade) so the deluxe page / UV scale / alpha cutoff
                // / glow page / translucency reach the lightmap shader without widening the facade signature.
                // A blendFunc-blend diffuse (glass) routes to the translucent variant so it renders see-through.
                return WithDarkPlacesGloss(assets, shaderName, LightmapShader.MakeMaterial(diffuse.Texture, lightmapTex, deluxemap: deluxeTex,
                    albedoUvScale: diffuse.UvScale, alphaCutoff: diffuse.AlphaCutoff, glow: diffuse.Glow,
                    translucent: diffuse.Translucent, normal: diffuse.Normal, gloss: diffuse.Gloss,
                    reflectMask: diffuse.ReflectMask, reflectCube: diffuse.ReflectCube, worldCellScoped: !PieceBuild));
            }
            // No lightmap available — degrade to the plain material rather than dropping the surface.
        }

        return assets.ResolveMaterial(shaderName);
    }

    // =================================================================================================
    //  (§12.5 R5) Lightmap atlas + spatial regroup
    // =================================================================================================

    /// <summary>Gutter width (px) around each atlas cell, filled with replicated page edges.</summary>
    private const int AtlasGutter = 2;

    /// <summary>
    /// Pack every lightmap page the bucketed surfaces actually reference (plus, on a deluxemapped map, the
    /// paired light-direction pages into a SECOND atlas with the identical layout) and record each page's
    /// UV2 offset+scale. Returns null when no page loads (the caller then keeps today's degrade path).
    /// </summary>
    /// <summary>
    /// Main-thread only, and null by default (every build packs its own atlas; the native game never sets it).
    /// While an owner has a list here, a build whose surfaces touch only pages that an atlas already in the
    /// list holds draws from that atlas, and an atlas a build has to pack is added to the list. For a caller
    /// that builds one map as many pieces - legacy compatibility mode builds the world and then each door and
    /// platform as its own mesh, and every one of those packed and uploaded its own copy of the two or three
    /// 2048 x 2048 pages it touches (25 to 110 ms and tens of megabytes of video memory a door). The entries
    /// are opaque to the owner, which clears the list when the level is over.
    /// </summary>
    public static List<object>? SharedLightmapAtlases { get; set; }

    /// <summary>
    /// Main-thread only, and false by default (the native game never sets it). True while an owner builds one
    /// PIECE of a map that it will move about as an entity (legacy compatibility mode's doors and platforms,
    /// each built from a view of the level in which only that piece's faces have geometry): the work that
    /// belongs to a level as a whole is left out - the occluder, the visibility clusters and their culler
    /// (the owner removed both nodes again anyway), the audit of every texture the level names, and the
    /// summary line. Measured on stormkeep, a door cost 12 to 53 ms with them and the shared atlas, most of it
    /// the per-level work done again for every door.
    /// </summary>
    public static bool PieceBuild { get; set; }

    private static LightmapAtlas? BuildLightmapAtlas(BspData bsp, AssetSystem assets, string mapName,
        bool deluxe, IEnumerable<SurfaceKey> usedKeys, PreparedLightmapPages? preloaded = null,
        bool useSharedAtlases = true)
    {
        // Distinct used pages, ordered for a deterministic layout.
        var pages = new List<int>();
        foreach (SurfaceKey key in usedKeys)
            if (key.LightmapIndex >= 0 && !pages.Contains(key.LightmapIndex))
                pages.Add(key.LightmapIndex);
        if (pages.Count == 0)
            return null;
        pages.Sort();

        if (useSharedAtlases && SharedLightmapAtlases is { } shared)
        {
            foreach (object candidate in shared)
            {
                if (candidate is not LightmapAtlas held)
                    continue;
                bool covers = true;
                foreach (int k in pages)
                    if (!held.PageUv.ContainsKey(k)) { covers = false; break; }
                if (covers)
                    return held;
            }
        }

        // Fast path: if PreloadExternalLightmaps already packed, gutter-blitted, and uploaded the exact atlas
        // off-thread (and covers every page used by this build), reuse the finished GPU textures directly.
        if (preloaded is not null && preloaded.Deluxe == deluxe
            && (preloaded.PackedAtlasTexture is not null || preloaded.PackedAtlasImage is not null)
            && preloaded.PackedPageUv is not null)
        {
            bool covers = true;
            for (int i = 0; i < pages.Count; i++)
                if (!preloaded.PackedPageUv.ContainsKey(pages[i])) { covers = false; break; }
            if (covers)
            {
                var fastAtlas = new LightmapAtlas();
                foreach (var kv in preloaded.PackedPageUv)
                    fastAtlas.PageUv[kv.Key] = kv.Value;
                fastAtlas.Lightmap = preloaded.PackedAtlasTexture ?? ImageTexture.CreateFromImage(preloaded.PackedAtlasImage!);
                if (preloaded.PackedAtlasImage is { } paImg)
                {
                    fastAtlas.AtlasWidth = paImg.GetWidth();
                    fastAtlas.AtlasHeight = paImg.GetHeight();
                }
                else
                {
                    fastAtlas.AtlasWidth = fastAtlas.Lightmap.GetWidth();
                    fastAtlas.AtlasHeight = fastAtlas.Lightmap.GetHeight();
                }
                if (preloaded.PackedDeluxeTexture is not null || preloaded.PackedDeluxeImage is not null)
                {
                    fastAtlas.Deluxe = preloaded.PackedDeluxeTexture ?? ImageTexture.CreateFromImage(preloaded.PackedDeluxeImage!);
                    if (VortexArena.Game.Client.DpDynamicLightBuffer.UseTierSplit && preloaded.PackedDeluxeImage is { } pdImg)
                        fastAtlas.DeluxeRawBytes = pdImg.GetData();
                }
                if (useSharedAtlases)
                    SharedLightmapAtlases?.Add(fastAtlas);
                return fastAtlas;
            }
        }

        // Load every page as a CPU Image (reusing preloaded pages if supplied, else decoding in parallel
        // across CPU cores when LoadImageCache isn't active).
        var pageImages = new Dictionary<int, Image>(pages.Count);
        var deluxeImages = new Dictionary<int, Image>(deluxe ? pages.Count : 0);
        int maxW = 0, maxH = 0;

        bool canParallel = assets.LoadImageCache is null && pages.Count >= 2;
        var loadedPages = new Image?[pages.Count];
        var loadedDeluxe = deluxe ? new Image?[pages.Count] : null;
        bool usePreloaded = preloaded is not null && preloaded.Deluxe == deluxe;

        void LoadPageSlot(int slot)
        {
            int k = pages[slot];
            Image? img = null;
            if (usePreloaded)
                preloaded!.Pages.TryGetValue(k, out img);
            if (img is null)
            {
                img = LoadLightmapImage(bsp, assets, k, mapName, deluxe);
                if (img is not null)
                {
                    if (img.IsCompressed()) img.Decompress();
                    if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
                }
            }
            loadedPages[slot] = img;

            if (img is not null && deluxe)
            {
                Image? dimg = null;
                if (usePreloaded)
                    preloaded!.DeluxePages.TryGetValue(k, out dimg);
                if (dimg is null)
                {
                    dimg = LoadDeluxemapImage(bsp, assets, k, mapName);
                    if (dimg is not null)
                    {
                        if (dimg.IsCompressed()) dimg.Decompress();
                        if (dimg.GetFormat() != Image.Format.Rgb8) dimg.Convert(Image.Format.Rgb8);
                    }
                }
                loadedDeluxe![slot] = dimg;
            }
        }

        if (canParallel)
            System.Threading.Tasks.Parallel.For(0, pages.Count, LoadPageSlot);
        else
            for (int i = 0; i < pages.Count; i++) LoadPageSlot(i);

        for (int i = 0; i < pages.Count; i++)
        {
            Image? img = loadedPages[i];
            if (img is null) continue;
            int k = pages[i];
            pageImages[k] = img;
            maxW = Math.Max(maxW, img.GetWidth());
            maxH = Math.Max(maxH, img.GetHeight());
            if (loadedDeluxe is not null && loadedDeluxe[i] is { } dimg)
                deluxeImages[k] = dimg;
        }
        if (pageImages.Count == 0)
            return null;

        int cols = (int)Math.Ceiling(Math.Sqrt(pageImages.Count));
        int rows = (int)Math.Ceiling(pageImages.Count / (double)cols);
        int cellW = maxW + 2 * AtlasGutter, cellH = maxH + 2 * AtlasGutter;
        int atlasW = cols * cellW, atlasH = rows * cellH;

        Image atlasImg = Image.CreateEmpty(atlasW, atlasH, false, Image.Format.Rgb8);
        // Deluxe atlas (same layout). Cells with no deluxe page stay at the NEUTRAL "straight up" direction
        // (128,128,255 → unit +Z) so the shader's 1/max(0.25, z) rescale is exactly 1 there — a defensively
        // missing deluxe page must not brighten or darken its surfaces.
        Image? deluxeImg = null;
        if (deluxe && deluxeImages.Count > 0)
        {
            deluxeImg = Image.CreateEmpty(atlasW, atlasH, false, Image.Format.Rgb8);
            deluxeImg.Fill(new Color(128f / 255f, 128f / 255f, 1f));
        }

        var atlas = new LightmapAtlas();
        int slot = 0;
        foreach (int k in pages)
        {
            if (!pageImages.TryGetValue(k, out Image? img))
                continue;
            int cx = slot % cols, cy = slot / cols;
            int x = cx * cellW + AtlasGutter, y = cy * cellH + AtlasGutter;
            int w = img.GetWidth(), h = img.GetHeight();

            BlitWithGutter(atlasImg, img, x, y, w, h);
            if (deluxeImg is not null && deluxeImages.TryGetValue(k, out Image? dimg))
                BlitWithGutter(deluxeImg, dimg, x, y, w, h);

            atlas.PageUv[k] = (new Vector2((float)x / atlasW, (float)y / atlasH),
                               new Vector2((float)w / atlasW, (float)h / atlasH));
            slot++;
        }

        atlas.Lightmap = ImageTexture.CreateFromImage(atlasImg);
        atlas.AtlasWidth = atlasW;
        atlas.AtlasHeight = atlasH;
        if (deluxeImg is not null)
        {
            atlas.Deluxe = ImageTexture.CreateFromImage(deluxeImg);
            if (VortexArena.Game.Client.DpDynamicLightBuffer.UseTierSplit)
                atlas.DeluxeRawBytes = deluxeImg.GetData();
        }
        if (useSharedAtlases)
            SharedLightmapAtlases?.Add(atlas);
        return atlas;
    }

    /// <summary>
    /// Pre-transform model-space deluxemap atlas texels into per-surface tangent space (DarkPlaces
    /// <c>dp_exact</c> handedness: <c>vs = TANGENT</c>, <c>vt = -BINORMAL</c>, <c>vr = NORMAL</c>) for every
    /// lightmap texel covered by the world's atlas-lit triangles. Materials whose triangles touch any texel with
    /// conflicting tangent bases (e.g. mirrored or seam-bleeding lightmap charts) are recorded in
    /// <see cref="LightmapAtlas.TangentDeluxeBlocked"/> and safely stay on model-space deluxemaps.
    /// </summary>
    private static void BuildTangentDeluxeAtlas(
        LightmapAtlas atlas,
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells)
    {
        byte[]? srcBytes = atlas.DeluxeRawBytes;
        atlas.DeluxeRawBytes = null;
        int w = atlas.AtlasWidth, h = atlas.AtlasHeight;
        if (srcBytes is null || w <= 0 || h <= 0 || srcBytes.Length < w * h * 3)
            return;

        int total = w * h;
        var owner = new byte[total]; // 0 = empty, 1 = 1px border dilation, 2 = interior, 3 = conflict
        var basisS = new Vector3[total];
        var basisT = new Vector3[total];
        var basisR = new Vector3[total];
        var tangentCache = new Dictionary<SurfaceBuilder, float[]>();
        var seenTextures = new HashSet<int>();

        // Pass 1: build tangents (cached onto each SurfaceBuilder for PackSurface) and rasterize UV2 triangles.
        foreach (var cellKv in cells)
        {
            foreach (var kv in cellKv.Value)
            {
                if (kv.Key.LightmapIndex != AtlasLitKey)
                    continue;
                SurfaceBuilder sb = kv.Value;
                if (sb.Indices.Count < 3 || sb.Uv2.Count != sb.Positions.Count)
                    continue;
                seenTextures.Add(kv.Key.TextureIndex);

                float[] tangents = sb.Tangents is { Count: > 0 } ? sb.Tangents.ToArray() : BuildTangents(sb);
                if (sb.Tangents is null)
                    sb.Tangents = new List<float>(tangents);
                tangentCache[sb] = tangents;

                for (int i = 0; i + 2 < sb.Indices.Count; i += 3)
                {
                    int i0 = sb.Indices[i], i1 = sb.Indices[i + 1], i2 = sb.Indices[i + 2];
                    Vector2 p0 = new(sb.Uv2[i0].X * w, sb.Uv2[i0].Y * h);
                    Vector2 p1 = new(sb.Uv2[i1].X * w, sb.Uv2[i1].Y * h);
                    Vector2 p2 = new(sb.Uv2[i2].X * w, sb.Uv2[i2].Y * h);

                    GetBasis(sb, tangents, i0, out Vector3 s0, out Vector3 t0, out Vector3 r0);
                    GetBasis(sb, tangents, i1, out Vector3 s1, out Vector3 t1, out Vector3 r1);
                    GetBasis(sb, tangents, i2, out Vector3 s2, out Vector3 t2, out Vector3 r2);
                    bool flatBasis = r0.Dot(r1) > 0.9999f && r0.Dot(r2) > 0.9999f
                                  && s0.Dot(s1) > 0.9999f && s0.Dot(s2) > 0.9999f
                                  && t0.Dot(t1) > 0.9999f && t0.Dot(t2) > 0.9999f;

                    int minX = Math.Clamp((int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X))) - 1, 0, w - 1);
                    int maxX = Math.Clamp((int)MathF.Floor(MathF.Max(p0.X, MathF.Max(p1.X, p2.X))) + 1, 0, w - 1);
                    int minY = Math.Clamp((int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y))) - 1, 0, h - 1);
                    int maxY = Math.Clamp((int)MathF.Floor(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y))) + 1, 0, h - 1);

                    float denom = (p1.Y - p2.Y) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Y - p2.Y);
                    bool degen = MathF.Abs(denom) < 1e-6f;
                    float invDenom = degen ? 0f : 1f / denom;

                    for (int py = minY; py <= maxY; py++)
                    {
                        float cy = py + 0.5f;
                        int row = py * w;
                        for (int px = minX; px <= maxX; px++)
                        {
                            float cx = px + 0.5f;
                            float b0, b1, b2;
                            bool interior;
                            if (degen)
                            {
                                b0 = b1 = b2 = 1f / 3f;
                                interior = DistSqToTriangle(cx, cy, p0, p1, p2) <= 0.30f;
                            }
                            else
                            {
                                b0 = ((p1.Y - p2.Y) * (cx - p2.X) + (p2.X - p1.X) * (cy - p2.Y)) * invDenom;
                                b1 = ((p2.Y - p0.Y) * (cx - p2.X) + (p0.X - p2.X) * (cy - p2.Y)) * invDenom;
                                b2 = 1f - b0 - b1;
                                interior = b0 >= -1e-3f && b1 >= -1e-3f && b2 >= -1e-3f;
                            }

                            if (!interior && DistSqToTriangle(cx, cy, p0, p1, p2) > 1.5625f) // 1.25^2
                                continue;

                            Vector3 vs, vt, vr;
                            if (flatBasis)
                            {
                                vs = s0; vt = t0; vr = r0;
                            }
                            else
                            {
                                float cb0 = MathF.Max(b0, 0f), cb1 = MathF.Max(b1, 0f), cb2 = MathF.Max(b2, 0f);
                                float bsum = cb0 + cb1 + cb2;
                                if (bsum > 1e-6f) { float ib = 1f / bsum; cb0 *= ib; cb1 *= ib; cb2 *= ib; }
                                else { cb0 = cb1 = cb2 = 1f / 3f; }
                                vs = (s0 * cb0 + s1 * cb1 + s2 * cb2).Normalized();
                                vt = (t0 * cb0 + t1 * cb1 + t2 * cb2).Normalized();
                                vr = (r0 * cb0 + r1 * cb1 + r2 * cb2).Normalized();
                            }

                            int idx = row + px;
                            byte cur = owner[idx];
                            if (interior)
                            {
                                if (cur < 2)
                                {
                                    owner[idx] = 2;
                                    basisS[idx] = vs; basisT[idx] = vt; basisR[idx] = vr;
                                }
                                else if (cur == 2)
                                {
                                    if (vr.Dot(basisR[idx]) < 0.95f || vs.Dot(basisS[idx]) < 0.95f || vt.Dot(basisT[idx]) < 0.95f)
                                        owner[idx] = 3;
                                }
                            }
                            else if (cur == 0)
                            {
                                owner[idx] = 1;
                                basisS[idx] = vs; basisT[idx] = vt; basisR[idx] = vr;
                            }
                        }
                    }
                }
            }
        }

        // Pass 2: verify every material's bilinear footprint agrees with the rasterized basis.
        foreach (var cellKv in cells)
        {
            foreach (var kv in cellKv.Value)
            {
                if (kv.Key.LightmapIndex != AtlasLitKey || atlas.TangentDeluxeBlocked.Contains(kv.Key.TextureIndex))
                    continue;
                SurfaceBuilder sb = kv.Value;
                if (!tangentCache.TryGetValue(sb, out float[]? tangents))
                    continue;
                bool blocked = false;
                for (int i = 0; i + 2 < sb.Indices.Count && !blocked; i += 3)
                {
                    int i0 = sb.Indices[i], i1 = sb.Indices[i + 1], i2 = sb.Indices[i + 2];
                    Vector2 p0 = new(sb.Uv2[i0].X * w, sb.Uv2[i0].Y * h);
                    Vector2 p1 = new(sb.Uv2[i1].X * w, sb.Uv2[i1].Y * h);
                    Vector2 p2 = new(sb.Uv2[i2].X * w, sb.Uv2[i2].Y * h);

                    GetBasis(sb, tangents, i0, out Vector3 s0, out Vector3 t0, out Vector3 r0);
                    GetBasis(sb, tangents, i1, out Vector3 s1, out Vector3 t1, out Vector3 r1);
                    GetBasis(sb, tangents, i2, out Vector3 s2, out Vector3 t2, out Vector3 r2);
                    bool flatBasis = r0.Dot(r1) > 0.9999f && r0.Dot(r2) > 0.9999f
                                  && s0.Dot(s1) > 0.9999f && s0.Dot(s2) > 0.9999f
                                  && t0.Dot(t1) > 0.9999f && t0.Dot(t2) > 0.9999f;

                    int minX = Math.Clamp((int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X)) - 0.5f), 0, w - 1);
                    int maxX = Math.Clamp((int)MathF.Floor(MathF.Max(p0.X, MathF.Max(p1.X, p2.X)) - 0.5f) + 1, 0, w - 1);
                    int minY = Math.Clamp((int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)) - 0.5f), 0, h - 1);
                    int maxY = Math.Clamp((int)MathF.Floor(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y)) - 0.5f) + 1, 0, h - 1);

                    float denom = (p1.Y - p2.Y) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Y - p2.Y);
                    bool degen = MathF.Abs(denom) < 1e-6f;
                    float invDenom = degen ? 0f : 1f / denom;

                    for (int py = minY; py <= maxY && !blocked; py++)
                    {
                        float cy = py + 0.5f;
                        int row = py * w;
                        for (int px = minX; px <= maxX; px++)
                        {
                            float cx = px + 0.5f;
                            float b0 = 1f / 3f, b1 = 1f / 3f, b2 = 1f / 3f;
                            bool interior = false;
                            if (!degen)
                            {
                                b0 = ((p1.Y - p2.Y) * (cx - p2.X) + (p2.X - p1.X) * (cy - p2.Y)) * invDenom;
                                b1 = ((p2.Y - p0.Y) * (cx - p2.X) + (p0.X - p2.X) * (cy - p2.Y)) * invDenom;
                                b2 = 1f - b0 - b1;
                                interior = b0 >= -1e-3f && b1 >= -1e-3f && b2 >= -1e-3f;
                            }
                            if (!interior && DistSqToTriangle(cx, cy, p0, p1, p2) > 0.5625f) // 0.75^2
                                continue;
                            int idx = row + px;
                            byte cur = owner[idx];
                            if (cur == 0 || cur == 3)
                            {
                                blocked = true;
                                break;
                            }
                            Vector3 vs, vt, vr;
                            if (flatBasis)
                            {
                                vs = s0; vt = t0; vr = r0;
                            }
                            else
                            {
                                float cb0 = MathF.Max(b0, 0f), cb1 = MathF.Max(b1, 0f), cb2 = MathF.Max(b2, 0f);
                                float bsum = cb0 + cb1 + cb2;
                                if (bsum > 1e-6f) { float ib = 1f / bsum; cb0 *= ib; cb1 *= ib; cb2 *= ib; }
                                else { cb0 = cb1 = cb2 = 1f / 3f; }
                                vs = (s0 * cb0 + s1 * cb1 + s2 * cb2).Normalized();
                                vt = (t0 * cb0 + t1 * cb1 + t2 * cb2).Normalized();
                                vr = (r0 * cb0 + r1 * cb1 + r2 * cb2).Normalized();
                            }
                            if (vr.Dot(basisR[idx]) < 0.90f || vs.Dot(basisS[idx]) < 0.90f || vt.Dot(basisT[idx]) < 0.90f)
                            {
                                blocked = true;
                                break;
                            }
                        }
                    }
                }
                if (blocked)
                    atlas.TangentDeluxeBlocked.Add(kv.Key.TextureIndex);
            }
        }

        // Pass 3: transform valid texels into tangent space.
        var dstBytes = new byte[total * 3];
        for (int idx = 0; idx < total; idx++)
        {
            int o = idx * 3;
            byte cur = owner[idx];
            if (cur is 1 or 2)
            {
                float dx = srcBytes[o + 0] * (2f / 255f) - 1f;
                float dy = srcBytes[o + 1] * (2f / 255f) - 1f;
                float dz = srcBytes[o + 2] * (2f / 255f) - 1f;
                var lmMs = new Vector3(dx, dz, -dy); // Coords.ToGodot
                float lx = lmMs.Dot(basisS[idx]);
                float ly = lmMs.Dot(basisT[idx]);
                float lz = lmMs.Dot(basisR[idx]);
                float len = MathF.Sqrt(lx * lx + ly * ly + lz * lz);
                if (len > 1e-6f) { float inv = 1f / len; lx *= inv; ly *= inv; lz *= inv; }
                else { lx = 0f; ly = 0f; lz = 1f; }
                dstBytes[o + 0] = (byte)Math.Clamp((int)MathF.Round((lx * 0.5f + 0.5f) * 255f), 0, 255);
                dstBytes[o + 1] = (byte)Math.Clamp((int)MathF.Round((ly * 0.5f + 0.5f) * 255f), 0, 255);
                dstBytes[o + 2] = (byte)Math.Clamp((int)MathF.Round((lz * 0.5f + 0.5f) * 255f), 0, 255);
            }
            else
            {
                dstBytes[o + 0] = 128;
                dstBytes[o + 1] = 128;
                dstBytes[o + 2] = 255;
            }
        }

        atlas.DeluxeTangent = ImageTexture.CreateFromImage(Image.CreateFromData(w, h, false, Image.Format.Rgb8, dstBytes));
        int blockedCount = atlas.TangentDeluxeBlocked.Count;
        int allowedCount = Math.Max(0, seenTextures.Count - blockedCount);
        GD.Print($"[MapLoader] deluxe-ts: {allowedCount}/{seenTextures.Count} materials tangent-space ({blockedCount} fallback), {w}x{h}");
    }

    private static void GetBasis(SurfaceBuilder sb, float[] tangents, int v, out Vector3 vs, out Vector3 vt, out Vector3 vr)
    {
        vr = sb.Normals[v].Normalized();
        int ti = v * 4;
        vs = new Vector3(tangents[ti], tangents[ti + 1], tangents[ti + 2]);
        float tw = tangents[ti + 3];
        // Godot BINORMAL = cross(NORMAL, TANGENT) * w; DP dp_exact uses vt = -BINORMAL.
        vt = -vr.Cross(vs) * tw;
    }

    private static float DistSqToTriangle(float px, float py, Vector2 a, Vector2 b, Vector2 c)
    {
        float d0 = DistSqToSeg(px, py, a, b);
        float d1 = DistSqToSeg(px, py, b, c);
        float d2 = DistSqToSeg(px, py, c, a);
        return MathF.Min(d0, MathF.Min(d1, d2));
    }

    private static float DistSqToSeg(float px, float py, Vector2 a, Vector2 b)
    {
        float abx = b.X - a.X, aby = b.Y - a.Y;
        float apx = px - a.X, apy = py - a.Y;
        float lenSq = abx * abx + aby * aby;
        float t = lenSq > 1e-12f ? Math.Clamp((apx * abx + apy * aby) / lenSq, 0f, 1f) : 0f;
        float dx = apx - abx * t, dy = apy - aby * t;
        return dx * dx + dy * dy;
    }

    /// <summary>Blit a page at (x, y) and fill the <see cref="AtlasGutter"/> ring around it with replicated
    /// edge texels (rows/columns/corners) — bilinear CLAMP semantics across cell borders.</summary>
    private static void BlitWithGutter(Image atlas, Image page, int x, int y, int w, int h)
    {
        atlas.BlitRect(page, new Rect2I(0, 0, w, h), new Vector2I(x, y));
        for (int g = 1; g <= AtlasGutter; g++)
        {
            atlas.BlitRect(page, new Rect2I(0, 0, w, 1), new Vector2I(x, y - g));          // top edge
            atlas.BlitRect(page, new Rect2I(0, h - 1, w, 1), new Vector2I(x, y + h + g - 1)); // bottom
            atlas.BlitRect(page, new Rect2I(0, 0, 1, h), new Vector2I(x - g, y));          // left
            atlas.BlitRect(page, new Rect2I(w - 1, 0, 1, h), new Vector2I(x + w + g - 1, y)); // right
        }
        for (int gy = 1; gy <= AtlasGutter; gy++)
            for (int gx = 1; gx <= AtlasGutter; gx++)
            {
                atlas.BlitRect(page, new Rect2I(0, 0, 1, 1), new Vector2I(x - gx, y - gy));                  // corners
                atlas.BlitRect(page, new Rect2I(w - 1, 0, 1, 1), new Vector2I(x + w + gx - 1, y - gy));
                atlas.BlitRect(page, new Rect2I(0, h - 1, 1, 1), new Vector2I(x - gx, y + h + gy - 1));
                atlas.BlitRect(page, new Rect2I(w - 1, h - 1, 1, 1), new Vector2I(x + w + gx - 1, y + h + gy - 1));
            }
    }

    /// <summary>The CPU <see cref="Image"/> for a de-interleaved lightmap slot (internal bytes or the
    /// external <c>lm_NNNN</c> file) — the atlas-side mirror of <see cref="LoadLightmap"/>.</summary>
    private static Image? LoadLightmapImage(BspData bsp, AssetSystem assets, int lightmapIndex, string mapName, bool deluxe)
    {
        if (bsp.Lightmaps.Length > 0)
        {
            if (lightmapIndex < 0 || lightmapIndex >= bsp.Lightmaps.Length)
                return null;
            return PageToImage(bsp.Lightmaps[lightmapIndex], bsp.LightmapWidth, bsp.LightmapHeight);
        }
        if (!string.IsNullOrEmpty(mapName))
        {
            int fileIndex = deluxe ? lightmapIndex * 2 : lightmapIndex;
            return assets.LoadImage($"maps/{ExternalLightmapBaseName(mapName)}/lm_{fileIndex:0000}");
        }
        return null;
    }

    /// <summary>The CPU <see cref="Image"/> for a slot's deluxe pair — the atlas-side mirror of
    /// <see cref="LoadDeluxemap"/> (call only on a deluxemapped map).</summary>
    private static Image? LoadDeluxemapImage(BspData bsp, AssetSystem assets, int lightmapIndex, string mapName)
    {
        if (bsp.Deluxemaps.Length > 0)
        {
            if (lightmapIndex < 0 || lightmapIndex >= bsp.Deluxemaps.Length)
                return null;
            byte[]? page = bsp.Deluxemaps[lightmapIndex];
            return page is null ? null : PageToImage(page, bsp.LightmapWidth, bsp.LightmapHeight);
        }
        if (!string.IsNullOrEmpty(mapName))
            return assets.LoadImage($"maps/{ExternalLightmapBaseName(mapName)}/lm_{lightmapIndex * 2 + 1:0000}");
        return null;
    }

    /// <summary>Raw tightly-packed RGB page bytes → an <see cref="Image"/> (pad/clip defensively).</summary>
    private static Image PageToImage(byte[] page, int width, int height)
    {
        int needed = width * height * 3;
        byte[] data = page;
        if (page.Length != needed)
        {
            data = new byte[needed];
            Array.Copy(page, data, Math.Min(page.Length, needed));
        }
        return Image.CreateFromData(width, height, false, Image.Format.Rgb8, data);
    }

    /// <summary>
    /// Repack the bucketed surfaces into spatial cells (R5a) while merging per-page lightmap buckets onto the
    /// atlas key (R5b, UV2 remapped per page). Pure data movement — appends upstream are untouched, geometry
    /// is unchanged; triangles bin by centroid; vertex sharing is preserved per (source, target) pair.
    /// Surfaces whose page missed the atlas (or when there is no atlas) keep their original key/UVs.
    /// </summary>
    private static Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> RegroupIntoCells(
        Dictionary<SurfaceKey, SurfaceBuilder> surfaces, LightmapAtlas? atlas,
        int[][]? faceClusters, float cellSize, out Dictionary<CellKey, HashSet<int>> cellClusters)
    {
        var cells = new Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>>();
        cellClusters = new Dictionary<CellKey, HashSet<int>>();

        // Bucket triangles per cell for each source surface, then remap vertices with a reusable O(1) stamp
        // array instead of hashing (CellKey, int) tuples into a Dictionary on every vertex reference.
        var cellTriLists = new Dictionary<CellKey, List<int>>(32);
        var triListPool = new Stack<List<int>>(32);
        int[] remapStamp = Array.Empty<int>();
        int[] remapIndex = Array.Empty<int>();
        int stamp = 0;
        float invCell = 1f / cellSize;

        foreach (var kv in surfaces)
        {
            SurfaceBuilder src = kv.Value;
            int idxCount = src.Indices.Count;
            if (idxCount == 0)
                continue;

            // Merge lightmapped pages onto the atlas key when this page made it into the atlas.
            SurfaceKey targetKey = kv.Key;
            (Vector2 Offset, Vector2 Scale) uv = (Vector2.Zero, Vector2.One);
            if (atlas is not null && kv.Key.LightmapIndex >= 0
                && atlas.PageUv.TryGetValue(kv.Key.LightmapIndex, out var pageUv))
            {
                targetKey = kv.Key with { LightmapIndex = AtlasLitKey };
                uv = pageUv;
            }

            // Pass 1: bin this surface's triangles by spatial cell (preserving exact triangle order per cell).
            List<Vector3> srcPos = src.Positions;
            List<int> srcIdx = src.Indices;
            for (int i = 0; i + 2 < idxCount; i += 3)
            {
                int a = srcIdx[i], b = srcIdx[i + 1], c = srcIdx[i + 2];
                Vector3 pa = srcPos[a], pb = srcPos[b], pc = srcPos[c];
                const float third = 1f / 3f;
                var cell = new CellKey(
                    (int)MathF.Floor((pa.X + pb.X + pc.X) * third * invCell),
                    (int)MathF.Floor((pa.Y + pb.Y + pc.Y) * third * invCell),
                    (int)MathF.Floor((pa.Z + pb.Z + pc.Z) * third * invCell));

                if (!cellTriLists.TryGetValue(cell, out List<int>? list))
                {
                    list = triListPool.Count > 0 ? triListPool.Pop() : new List<int>(64);
                    cellTriLists[cell] = list;
                }
                list.Add(i);
            }

            // Ensure flat O(1) vertex-remap buffers cover this surface's vertex count.
            int vertCount = srcPos.Count;
            if (remapStamp.Length < vertCount)
            {
                int newLen = Math.Max(vertCount, remapStamp.Length * 2);
                remapStamp = new int[newLen];
                remapIndex = new int[newLen];
                stamp = 0;
            }

            bool hasColor = src.Colors.Count > 0;
            bool hasUv2 = src.Uv2.Count > 0;
            List<Vector3> srcNorm = src.Normals;
            List<Vector2> srcUv = src.Uvs;
            List<Vector2> srcUv2 = src.Uv2;
            List<Color> srcCol = src.Colors;
            List<int> srcTriFaces = src.TriangleFaces;

            // Pass 2: emit each touched cell's triangles with O(1) vertex deduplication.
            foreach (var cellEntry in cellTriLists)
            {
                CellKey cell = cellEntry.Key;
                List<int> triOffsets = cellEntry.Value;

                if (!cells.TryGetValue(cell, out Dictionary<SurfaceKey, SurfaceBuilder>? cellSurfaces))
                    cells[cell] = cellSurfaces = new Dictionary<SurfaceKey, SurfaceBuilder>();
                if (!cellSurfaces.TryGetValue(targetKey, out SurfaceBuilder? dst))
                    cellSurfaces[targetKey] = dst = new SurfaceBuilder();

                HashSet<int>? clusterSet = null;
                if (faceClusters is not null)
                    cellClusters.TryGetValue(cell, out clusterSet);

                if (++stamp == 0)
                {
                    Array.Clear(remapStamp, 0, remapStamp.Length);
                    stamp = 1;
                }

                int lastFace = -1;
                for (int t = 0; t < triOffsets.Count; t++)
                {
                    int i = triOffsets[t];
                    int tri = i / 3;
                    int triFace = tri < srcTriFaces.Count ? srcTriFaces[tri] : -1;
                    if (faceClusters is not null && triFace != lastFace && triFace >= 0 && triFace < faceClusters.Length)
                    {
                        lastFace = triFace;
                        int[] clusters = faceClusters[triFace];
                        if (clusters.Length > 0)
                        {
                            clusterSet ??= cellClusters[cell] = new HashSet<int>();
                            for (int ci = 0; ci < clusters.Length; ci++)
                                clusterSet.Add(clusters[ci]);
                        }
                    }

                    for (int corner = 0; corner < 3; corner++)
                    {
                        int v = srcIdx[i + corner];
                        int mapped;
                        if (remapStamp[v] == stamp)
                        {
                            mapped = remapIndex[v];
                        }
                        else
                        {
                            mapped = dst.Positions.Count;
                            dst.Positions.Add(srcPos[v]);
                            dst.Normals.Add(srcNorm[v]);
                            dst.Uvs.Add(srcUv[v]);
                            if (hasUv2 && v < srcUv2.Count)
                            {
                                Vector2 u = srcUv2[v];
                                dst.Uv2.Add(new Vector2(uv.Offset.X + u.X * uv.Scale.X, uv.Offset.Y + u.Y * uv.Scale.Y));
                            }
                            if (hasColor && v < srcCol.Count)
                                dst.Colors.Add(srcCol[v]);
                            remapStamp[v] = stamp;
                            remapIndex[v] = mapped;
                        }
                        dst.Indices.Add(mapped);
                    }
                    dst.TriangleFaces.Add(triFace);
                }

                triOffsets.Clear();
                triListPool.Push(triOffsets);
            }
            cellTriLists.Clear();
        }
        return cells;
    }

    /// <summary>How many grid cells on a side the coarsest coalesced cell spans: 2^<see cref="MaxCellLevel"/>.</summary>
    private const int MaxCellLevel = 3;

    /// <summary>
    /// <c>r_world_cell_merge</c>: a surface with fewer triangles than this in its cell is drawn as part of a
    /// coarser cell instead (0 = off: every material gets a surface in every grid cell it touches, the
    /// behaviour before 2026-11-19). Read at map load, like the cell size.
    /// </summary>
    internal static int ReadCellMergeTriangles() => ResolveCellMergeTriangles();

    private static int ResolveCellMergeTriangles()
    {
        const int fallback = 256;
        var cv = VortexArena.Game.Menu.MenuState.Cvars;
        if (cv is null || string.IsNullOrWhiteSpace(cv.GetString("r_world_cell_merge")))
            return fallback;
        return (int)Math.Clamp(cv.GetFloat("r_world_cell_merge"), 0f, 100000f);
    }

    /// <summary>True for a world material whose pixels the depth buffer puts in order, so that it does not
    /// matter which object they are drawn as part of: the opaque and alpha-tested lightmap shaders, opaque
    /// DarkPlaces surface shaders, and opaque/alpha-scissored standard materials. Everything blended is drawn
    /// back to front by the centre of its object, and stays in its grid cell.</summary>
    /// <summary>Group coplanar <c>dp_water</c> faces sharing a texture onto one water-plane bucket (matching
    /// <see cref="DpWaterModel.SamePlane"/>) so multi-face pools draw in 1 surface instead of N, while keeping
    /// distinct water heights/normals separate for <see cref="VortexArena.Game.Client.WaterRenderer"/>.</summary>
    private static int WaterPlaneBucket(
        BspData bsp,
        in BspFace face,
        int fallbackFaceIndex,
        Dictionary<(int Tex, int Nx, int Ny, int Nz, int Dist), int> buckets)
    {
        if (face.VertexCount <= 0 || face.FirstVertex < 0 || face.FirstVertex >= bsp.Vertices.Length)
            return fallbackFaceIndex;
        System.Numerics.Vector3 nSum = System.Numerics.Vector3.Zero;
        System.Numerics.Vector3 pSum = System.Numerics.Vector3.Zero;
        int end = System.Math.Min(face.FirstVertex + face.VertexCount, bsp.Vertices.Length);
        int count = end - face.FirstVertex;
        for (int i = face.FirstVertex; i < end; i++)
        {
            nSum += bsp.Vertices[i].Normal;
            pSum += bsp.Vertices[i].Position;
        }
        float lenSq = nSum.LengthSquared();
        if (lenSq < 1e-6f || count <= 0)
            return fallbackFaceIndex;
        System.Numerics.Vector3 n = nSum / MathF.Sqrt(lenSq);
        System.Numerics.Vector3 center = pSum / count;
        float dist = System.Numerics.Vector3.Dot(n, center);
        var key = (
            face.TextureIndex,
            (int)MathF.Round(n.X * 64f),
            (int)MathF.Round(n.Y * 64f),
            (int)MathF.Round(n.Z * 64f),
            (int)MathF.Round(dist * 0.5f));
        if (!buckets.TryGetValue(key, out int id))
        {
            id = buckets.Count;
            buckets[key] = id;
        }
        return id;
    }

    private static bool DepthOrdered(Material material) => material switch
    {
        ShaderMaterial sm => WorldMegaBatch.IsMegaBatchShader(sm.Shader)
                             || (LightmapShader.IsLightmapShader(sm.Shader) && !LightmapShader.IsTranslucentShader(sm.Shader))
                             || DpSurfaceShader.IsDepthOrdered(sm.Shader),
        BaseMaterial3D bm => !bm.NoDepthTest && (
                             (bm.Transparency is BaseMaterial3D.TransparencyEnum.Disabled or BaseMaterial3D.TransparencyEnum.AlphaScissor
                              && bm.BlendMode == BaseMaterial3D.BlendModeEnum.Mix)
                             || bm.BlendMode == BaseMaterial3D.BlendModeEnum.Add),
        _ => false,
    };

    /// <summary>Merge per-texture atlas surfaces inside each cell into their assigned <see cref="WorldMegaBatch"/>
    /// bucket surfaces, building tangents on unscaled UVs first and then baking UV scale + layer metadata.</summary>
    private static void ApplyMegaBatchToCells(
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
        WorldMegaBatch.Plan plan)
    {
        var allMoves = new List<(Dictionary<SurfaceKey, SurfaceBuilder> Map, SurfaceKey Key, SurfaceBuilder Src, WorldMegaBatch.Slot Slot)>();
        foreach (var cellKv in cells)
        {
            Dictionary<SurfaceKey, SurfaceBuilder> map = cellKv.Value;
            foreach (var kv in map)
            {
                if (kv.Key.LightmapIndex == AtlasLitKey && kv.Value.Indices.Count > 0
                    && plan.Slots.TryGetValue(kv.Key.TextureIndex, out WorldMegaBatch.Slot slot))
                {
                    allMoves.Add((map, kv.Key, kv.Value, slot));
                }
            }
        }
        if (allMoves.Count == 0)
            return;

        // Compute tangents from unscaled UVs in parallel across CPU cores so negative tcMod scale preserves
        // exact handedness without burning main-thread time during map load.
        var tangentsArr = new float[allMoves.Count][];
        if (allMoves.Count >= 4)
        {
            System.Threading.Tasks.Parallel.For(0, allMoves.Count, m =>
                tangentsArr[m] = BuildTangents(allMoves[m].Src));
        }
        else
        {
            for (int m = 0; m < allMoves.Count; m++)
                tangentsArr[m] = BuildTangents(allMoves[m].Src);
        }

        for (int m = 0; m < allMoves.Count; m++)
        {
            var (map, oldKey, src, slot) = allMoves[m];
            map.Remove(oldKey);
            var megaKey = new SurfaceKey(MegaKeyBase - slot.BucketId, AtlasLitKey);
            if (!map.TryGetValue(megaKey, out SurfaceBuilder? dst))
            {
                dst = new SurfaceBuilder
                {
                    Tangents = new List<float>(),
                    Custom0 = new List<float>(),
                    Custom1 = new List<float>(),
                };
                map[megaKey] = dst;
            }

            float[] tangents = tangentsArr[m];
            int vertexBase = dst.Positions.Count;
            int vCount = src.Positions.Count;
            dst.Positions.AddRange(src.Positions);
            dst.Normals.AddRange(src.Normals);
            Vector2 uvScale = slot.UvScale;
            if (uvScale == Vector2.One)
            {
                dst.Uvs.AddRange(src.Uvs);
            }
            else
            {
                for (int i = 0; i < src.Uvs.Count; i++)
                    dst.Uvs.Add(src.Uvs[i] * uvScale);
            }
            dst.Uv2.AddRange(src.Uv2);
            dst.Tangents!.AddRange(tangents);

            List<float> c0 = dst.Custom0!;
            List<float> c1 = dst.Custom1!;
            float lA = slot.AlbedoLayer, lN = slot.NormalLayer, lG = slot.GlossLayer, lGw = slot.GlowLayer;
            float expMod = slot.DpGlossExponentMod, intMod = slot.DpGlossIntensityMod;
            float lRm = slot.ReflectMaskLayer, cutoff = slot.AlphaCutoff;
            for (int i = 0; i < vCount; i++)
            {
                c0.Add(lA); c0.Add(lN); c0.Add(lG); c0.Add(lGw);
                c1.Add(expMod); c1.Add(intMod); c1.Add(lRm); c1.Add(cutoff);
            }
            foreach (int idx in src.Indices)
                dst.Indices.Add(vertexBase + idx);
            dst.TriangleFaces.AddRange(src.TriangleFaces);
        }
    }

    private static bool ResolveBspPvsIndexEnabled()
    {
        var cv = VortexArena.Game.Menu.MenuState.Cvars;
        if (cv is null || string.IsNullOrWhiteSpace(cv.GetString("r_bsp_pvs_index")))
            return true;
        return cv.GetFloat("r_bsp_pvs_index") != 0f;
    }

    /// <summary>
    /// Extract all opaque (<see cref="DepthOrdered"/>) world surfaces from <paramref name="cells"/> into
    /// consolidated per-material / per-mega-bucket streams driven by <see cref="BspPvsIndexWorld"/>.
    /// Splits any stream exceeding 60,000 vertices so every stream stays on 16-bit indices.
    /// </summary>
    private static BspPvsIndexWorld? BuildBspPvsIndexWorld(
        Node3D root,
        BspData bsp,
        BspPvs pvs,
        AssetSystem assets,
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
        Func<SurfaceKey, Material> materialFor,
        ref int drawSurfaces)
    {
        const int MaxChunkVerts = 60000;
        var grouped = new Dictionary<SurfaceKey, List<SurfaceBuilder>>();
        var depthOrderedCache = new Dictionary<SurfaceKey, bool>();
        var emptyCells = new List<CellKey>();
        var removeKeys = new List<SurfaceKey>();

        foreach (var cellKv in cells)
        {
            removeKeys.Clear();
            foreach (var kv in cellKv.Value)
            {
                if (kv.Value.Indices.Count == 0 || kv.Value.Positions.Count == 0)
                    continue;
                if (!depthOrderedCache.TryGetValue(kv.Key, out bool ok))
                {
                    ok = DepthOrdered(materialFor(kv.Key));
                    depthOrderedCache[kv.Key] = ok;
                }
                if (!ok)
                    continue;
                if (!grouped.TryGetValue(kv.Key, out List<SurfaceBuilder>? list))
                    grouped[kv.Key] = list = new List<SurfaceBuilder>();
                list.Add(kv.Value);
                removeKeys.Add(kv.Key);
            }
            for (int i = 0; i < removeKeys.Count; i++)
                cellKv.Value.Remove(removeKeys[i]);
            if (cellKv.Value.Count == 0)
                emptyCells.Add(cellKv.Key);
        }
        for (int i = 0; i < emptyCells.Count; i++)
            cells.Remove(emptyCells[i]);

        if (grouped.Count == 0)
            return null;

        int faceCount = bsp.Faces.Length;
        // Identify which BSP faces are referenced by at least one non-solid leaf in Lump 5 (LeafFaces).
        var leafReferenced = new bool[faceCount];
        for (int li = 0; li < bsp.Leafs.Length; li++)
        {
            ref readonly BspLeaf leaf = ref bsp.Leafs[li];
            if (leaf.Cluster < 0 || leaf.LeafFaceCount <= 0)
                continue;
            int s = Math.Max(0, leaf.FirstLeafFace);
            int e = Math.Min(bsp.LeafFaces.Length, leaf.FirstLeafFace + leaf.LeafFaceCount);
            for (int k = s; k < e; k++)
            {
                int fi = bsp.LeafFaces[k];
                if ((uint)fi < (uint)faceCount)
                    leafReferenced[fi] = true;
            }
        }

        var streams = new List<BspPvsIndexWorld.SurfaceStream>();
        var perFaceSpans = new List<BspPvsIndexWorld.FaceSpan>?[faceCount + 1];
        var alwaysVisibleSet = new HashSet<int>();
        bool castShadows = WorldCastsShadows() || VortexArena.Game.Client.ShadowSettings.WorldCasts;
        var shadowSetting = castShadows ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
        bool displayLayer = VortexArena.Game.Client.DisplayFramebuffer.Active;

        // Phase 1: merge parts into <= 60k-vertex chunks and assign contiguous FaceSpans.
        var chunks = new List<(SurfaceKey Key, Material Mat, int ChunkNum, SurfaceBuilder Merged, int[] FlatArr, bool Lightmapped, bool WithColor)>(grouped.Count);
        foreach (var (key, parts) in grouped)
        {
            Material mat = materialFor(key);
            bool lightmapped = key.LightmapIndex >= 0 || key.LightmapIndex == AtlasLitKey;
            bool vertexLit = key.LightmapIndex == VertexLitKey;
            bool withColor = vertexLit || (assets.DarkPlacesRules && !lightmapped);
            bool hasCustom = parts[0].Custom0 is not null;

            // Pack parts into chunks of <= MaxChunkVerts vertices.
            int pIdx = 0;
            int chunkNum = 0;
            while (pIdx < parts.Count)
            {
                var merged = new SurfaceBuilder();
                if (hasCustom)
                {
                    merged.Tangents = new List<float>();
                    merged.Custom0 = new List<float>();
                    merged.Custom1 = new List<float>();
                }
                bool allHaveTangents = !hasCustom;
                var faceTriIndices = new Dictionary<int, List<int>>();

                while (pIdx < parts.Count)
                {
                    SurfaceBuilder src = parts[pIdx];
                    if (merged.Positions.Count > 0 && merged.Positions.Count + src.Positions.Count > MaxChunkVerts)
                        break;
                    pIdx++;

                    int vBase = merged.Positions.Count;
                    merged.Positions.AddRange(src.Positions);
                    merged.Normals.AddRange(src.Normals);
                    merged.Uvs.AddRange(src.Uvs);
                    merged.Uv2.AddRange(src.Uv2);
                    if (withColor)
                        merged.Colors.AddRange(src.Colors);

                    if (hasCustom)
                    {
                        merged.Tangents!.AddRange(src.Tangents!);
                        merged.Custom0!.AddRange(src.Custom0!);
                        merged.Custom1!.AddRange(src.Custom1!);
                    }
                    else if (allHaveTangents)
                    {
                        if (src.Tangents is { Count: > 0 } && src.Tangents.Count == src.Positions.Count * 4)
                            (merged.Tangents ??= new List<float>()).AddRange(src.Tangents);
                        else
                        {
                            allHaveTangents = false;
                            merged.Tangents = null;
                        }
                    }

                    int triCount = src.Indices.Count / 3;
                    for (int t = 0; t < triCount; t++)
                    {
                        int fi = t < src.TriangleFaces.Count ? src.TriangleFaces[t] : faceCount;
                        if ((uint)fi >= (uint)faceCount) fi = faceCount;
                        if (!faceTriIndices.TryGetValue(fi, out List<int>? fList))
                            faceTriIndices[fi] = fList = new List<int>(6);
                        int io = t * 3;
                        fList.Add(vBase + src.Indices[io]);
                        fList.Add(vBase + src.Indices[io + 1]);
                        fList.Add(vBase + src.Indices[io + 2]);
                    }
                }

                if (merged.Positions.Count == 0 || faceTriIndices.Count == 0)
                    continue;

                // Emit face index groups contiguously so each (face, stream) has one single FaceSpan.
                int streamIndex = chunks.Count;
                var flatIndices = new List<int>();
                foreach (var (fi, fIdx) in faceTriIndices)
                {
                    int start = flatIndices.Count;
                    flatIndices.AddRange(fIdx);
                    (perFaceSpans[fi] ??= new List<BspPvsIndexWorld.FaceSpan>(1))
                        .Add(new BspPvsIndexWorld.FaceSpan(streamIndex, start, fIdx.Count));
                    if (fi == faceCount || !leafReferenced[fi])
                        alwaysVisibleSet.Add(fi);
                }

                int[] flatArr = flatIndices.ToArray();
                merged.Indices.AddRange(flatIndices);
                chunks.Add((key, mat, chunkNum, merged, flatArr, lightmapped, withColor));
                chunkNum++;
            }
        }

        if (chunks.Count == 0)
            return null;

        // Phase 2: pack flat vertex/normal/tangent/custom/index arrays across CPU cores in parallel.
        var packedChunks = new PackedSurfaceData[chunks.Count];
        if (chunks.Count >= 4)
        {
            System.Threading.Tasks.Parallel.For(0, chunks.Count, c =>
            {
                var ch = chunks[c];
                packedChunks[c] = PreparePackedSurface(ch.Merged, ch.Lightmapped, withTangents: ch.Lightmapped, withColor: ch.WithColor);
            });
        }
        else
        {
            for (int c = 0; c < chunks.Count; c++)
            {
                var ch = chunks[c];
                packedChunks[c] = PreparePackedSurface(ch.Merged, ch.Lightmapped, withTangents: ch.Lightmapped, withColor: ch.WithColor);
            }
        }

        // Phase 3: submit ArrayMeshes and scene-tree nodes on the main thread.
        for (int c = 0; c < chunks.Count; c++)
        {
            var (key, mat, chunkNum, merged, flatArr, _, _) = chunks[c];
            ref readonly PackedSurfaceData pd = ref packedChunks[c];
            var surfaceArrays = new Godot.Collections.Array();
            surfaceArrays.Resize((int)Mesh.ArrayType.Max);
            surfaceArrays[(int)Mesh.ArrayType.Vertex] = pd.Positions;
            surfaceArrays[(int)Mesh.ArrayType.Normal] = pd.Normals;
            surfaceArrays[(int)Mesh.ArrayType.TexUV] = pd.Uvs;
            if (pd.Uv2 is not null)
                surfaceArrays[(int)Mesh.ArrayType.TexUV2] = pd.Uv2;
            if (pd.Tangents is not null)
                surfaceArrays[(int)Mesh.ArrayType.Tangent] = pd.Tangents;
            if (pd.Colors is not null)
                surfaceArrays[(int)Mesh.ArrayType.Color] = pd.Colors;
            surfaceArrays[(int)Mesh.ArrayType.Index] = pd.Indices;
            Mesh.ArrayFormat extraFlags = 0;
            if (pd.Custom0 is not null && pd.Custom1 is not null)
            {
                surfaceArrays[(int)Mesh.ArrayType.Custom0] = pd.Custom0;
                surfaceArrays[(int)Mesh.ArrayType.Custom1] = pd.Custom1;
                extraFlags = (Mesh.ArrayFormat)MegaCustomFormatFlags;
            }

            // Build the full-capacity tier first to obtain exact bounds and index stride.
            var fullMesh = new ArrayMesh();
            if (extraFlags != 0)
                fullMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, surfaceArrays, extraFlags);
            else
                fullMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, surfaceArrays);
            fullMesh.SurfaceSetMaterial(0, mat);
            Aabb fullAabb = fullMesh.GetAabb();

            int stride = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(
                (RenderingServer.ArrayFormat)fullMesh.SurfaceGetFormat(0), merged.Positions.Count);
            if (stride != 2 && stride != 4)
                stride = merged.Positions.Count <= 65535 ? 2 : 4;

            bool dlightCellScoped = mat is ShaderMaterial smMat && (LightmapShader.IsLightmapShader(smMat.Shader) || WorldMegaBatch.IsMegaBatchShader(smMat.Shader));
            ShaderMaterial? dlightSm = dlightCellScoped ? (ShaderMaterial)mat : null;
            string baseName = chunkNum == 0 ? $"WorldPvs_{key.TextureIndex}_{key.LightmapIndex}" : $"WorldPvs_{key.TextureIndex}_{key.LightmapIndex}_{chunkNum}";

            // Build tight capacity tiers (< 75% of full) initialized with zero indices so GPU vertex
            // processing never pays for tens of thousands of trailing degenerate triangles on large streams.
            ReadOnlySpan<int> tierTriCaps = [256, 2048, 8192, 16384, 32768];
            int totalTris = flatArr.Length / 3;
            var tiers = new List<BspPvsIndexWorld.Tier>(7);
            for (int tc = 0; tc < tierTriCaps.Length; tc++)
            {
                int capTris = tierTriCaps[tc];
                if (capTris * 4 >= totalTris * 3)
                    break;
                int capIndices = capTris * 3;
                surfaceArrays[(int)Mesh.ArrayType.Index] = new int[capIndices];
                var tierMesh = new ArrayMesh();
                if (extraFlags != 0)
                    tierMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, surfaceArrays, extraFlags);
                else
                    tierMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, surfaceArrays);
                tierMesh.SurfaceSetMaterial(0, mat);

                var tierNode = new MeshInstance3D
                {
                    Name = $"{baseName}_t{capTris}",
                    Mesh = tierMesh,
                    CustomAabb = fullAabb,
                    CastShadow = shadowSetting,
                    Visible = false,
                };
                VortexArena.Game.Client.ShadowSettings.RegisterWorldCell(tierNode);
                if (dlightSm is not null)
                    VortexArena.Game.Client.DpDynamicLightBuffer.RegisterWorldCell(tierNode, fullAabb, new[] { (0, dlightSm) });
                if (displayLayer)
                    tierNode.Layers = VortexArena.Game.Client.ShadowSettings.WorldCellLayer;
                root.AddChild(tierNode);
                tiers.Add(new BspPvsIndexWorld.Tier(tierNode, tierMesh, capIndices, initiallyVisible: false, initialActiveCount: 0));
            }

            var fullNode = new MeshInstance3D
            {
                Name = baseName,
                Mesh = fullMesh,
                CastShadow = shadowSetting,
            };
            VortexArena.Game.Client.ShadowSettings.RegisterWorldCell(fullNode);
            if (dlightSm is not null)
                VortexArena.Game.Client.DpDynamicLightBuffer.RegisterWorldCell(fullNode, fullAabb, new[] { (0, dlightSm) });
            if (displayLayer)
                fullNode.Layers = VortexArena.Game.Client.ShadowSettings.WorldCellLayer;
            root.AddChild(fullNode);
            tiers.Add(new BspPvsIndexWorld.Tier(fullNode, fullMesh, flatArr.Length, initiallyVisible: true, initialActiveCount: flatArr.Length));

            streams.Add(new BspPvsIndexWorld.SurfaceStream(tiers.ToArray(), flatArr, stride));
            drawSurfaces++;
        }

        if (streams.Count == 0)
            return null;

        // Flatten per-face spans into tight contiguous arrays (slot `faceCount` holds unindexed faces).
        var faceSpanStart = new int[faceCount + 1];
        var faceSpanCount = new int[faceCount + 1];
        var allSpans = new List<BspPvsIndexWorld.FaceSpan>(faceCount);
        for (int fi = 0; fi <= faceCount; fi++)
        {
            if (perFaceSpans[fi] is { Count: > 0 } list)
            {
                faceSpanStart[fi] = allSpans.Count;
                faceSpanCount[fi] = list.Count;
                allSpans.AddRange(list);
            }
        }
        int[] alwaysVisible = alwaysVisibleSet.Count > 0 ? System.Linq.Enumerable.ToArray(alwaysVisibleSet) : Array.Empty<int>();
        return new BspPvsIndexWorld(bsp, pvs, streams.ToArray(), faceSpanStart, faceSpanCount, allSpans.ToArray(), alwaysVisible);
    }

    /// <summary>
    /// (perf 2026-11-19) Moves the small surfaces of the grid up into coarser cells, and returns how many it
    /// moved.
    ///
    /// <para>Why. The render thread's time on a map goes with the number of surfaces it has to draw, not with
    /// the number of triangles in them: each surface is a material bind and a draw call, about two
    /// microseconds, and a triangle is nothing. The grid cuts EVERY material at every cell border, so a
    /// trim texture that crosses four cells with six triangles in each is four draw calls for twenty-four
    /// triangles. Measured on catharsis: 1,093 surfaces for 119,512 triangles, half of them under a hundred
    /// triangles. A coarser grid fixes that (2048 qu: 623 surfaces, 6% faster frames on average over eight
    /// views of four maps) but gives up culling for the big surfaces too, which is where culling pays.</para>
    ///
    /// <para>What. A (cell, material) bucket with fewer than <paramref name="minTriangles"/> triangles is
    /// merged into the same material's bucket in the cell of twice the size that contains it, and what
    /// collects there is tested again against the next size up, to <see cref="MaxCellLevel"/>. Big surfaces
    /// stay exactly where they were. Only materials <paramref name="depthOrdered"/> accepts are moved: a
    /// blended surface is sorted by its object's centre, and merging panes of glass across a room would
    /// change which is drawn first.</para>
    ///
    /// <para>Visibility stays conservative. A coarse cell is shown whenever ANY cell that gave it a surface
    /// would have been shown: it takes the union of their cluster sets, and has no set at all (always shown)
    /// if one of them had none. So nothing is ever hidden that was drawn before.</para>
    /// </summary>
    private static int CoalesceSmallSurfaces(
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
        Dictionary<CellKey, HashSet<int>> cellClusters, int minTriangles, Func<SurfaceKey, bool> depthOrdered,
        Func<SurfaceKey, bool>? isPolygonOffset = null)
    {
        int moved = 0;
        var alwaysShown = new HashSet<CellKey>();   // coarse cells that inherited "no cluster set"
        var movable = new Dictionary<SurfaceKey, bool>();
        // Shift Level-0 cell coordinates to non-negative indices before halving so maps centered on (0,0,0)
        // coalesce smoothly across the X=0/Y=0/Z=0 planes instead of splitting into 8 disjoint octants
        // ((-1) >> 1 == -1 while 0 >> 1 == 0).
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        foreach (CellKey k in cells.Keys)
        {
            if (k.Level != 0) continue;
            if (k.X < minX) minX = k.X;
            if (k.Y < minY) minY = k.Y;
            if (k.Z < minZ) minZ = k.Z;
        }
        if (minX == int.MaxValue) return 0;

        // Pre-identify small single-plane translucent surfaces (e.g. a flat slime pool or flush wall decal
        // split across a 1024u grid boundary) AND flush polygonOffset decals on opaque walls: coplanar triangles
        // never overlap in depth from any angle, and flush decals on opaque walls are depth-tested against the
        // opaque walls behind them so coalescing small fragments is visually identical while cutting draw calls
        // across main + water/portal reflection viewports.
        var coplanarTranslucent = FindCoplanarTranslucentKeys(cells, movable, depthOrdered, isPolygonOffset);
        SplitMultiPlaneTranslucentKeys(cells, movable, depthOrdered, coplanarTranslucent);

        for (int level = 0; level < MaxCellLevel; level++)
        {
            var donors = new List<(CellKey Cell, SurfaceKey Key)>();
            foreach (var cellKv in cells)
            {
                if (cellKv.Key.Level != level)
                    continue;
                foreach (var kv in cellKv.Value)
                {
                    // Coplanar water planes (WaterFace >= 0) never self-overlap and safely coalesce into 1 draw per plane.
                    int triLimit = (kv.Key.TextureIndex <= MegaKeyBase || kv.Key.WaterFace >= 0)
                        ? Math.Max(minTriangles, 512)
                        : minTriangles;
                    if (kv.Value.Indices.Count >= triLimit * 3 || kv.Value.Indices.Count == 0)
                        continue;
                    if (!movable.TryGetValue(kv.Key, out bool ok))
                        movable[kv.Key] = ok = depthOrdered(kv.Key);
                    if (ok || coplanarTranslucent.Contains(kv.Key))
                        donors.Add((cellKv.Key, kv.Key));
                }
            }
            foreach ((CellKey cell, SurfaceKey key) in donors)
            {
                int sx = level == 0 ? cell.X - minX : cell.X;
                int sy = level == 0 ? cell.Y - minY : cell.Y;
                int sz = level == 0 ? cell.Z - minZ : cell.Z;
                var parent = new CellKey(sx >> 1, sy >> 1, sz >> 1, level + 1);
                Dictionary<SurfaceKey, SurfaceBuilder> from = cells[cell];
                SurfaceBuilder src = from[key];
                if (!cells.TryGetValue(parent, out Dictionary<SurfaceKey, SurfaceBuilder>? into))
                    cells[parent] = into = new Dictionary<SurfaceKey, SurfaceBuilder>();
                if (!into.TryGetValue(key, out SurfaceBuilder? dst))
                    into[key] = dst = new SurfaceBuilder();

                int vertexBase = dst.Positions.Count;
                dst.Positions.AddRange(src.Positions);
                dst.Normals.AddRange(src.Normals);
                dst.Uvs.AddRange(src.Uvs);
                dst.Uv2.AddRange(src.Uv2);
                dst.Colors.AddRange(src.Colors);
                if (src.Tangents is not null)
                    (dst.Tangents ??= new List<float>()).AddRange(src.Tangents);
                if (src.Custom0 is not null)
                    (dst.Custom0 ??= new List<float>()).AddRange(src.Custom0);
                if (src.Custom1 is not null)
                    (dst.Custom1 ??= new List<float>()).AddRange(src.Custom1);
                foreach (int index in src.Indices)
                    dst.Indices.Add(vertexBase + index);
                dst.TriangleFaces.AddRange(src.TriangleFaces);

                // The donor cell's whole cluster set, not just this surface's: that is what decided whether
                // the surface was drawn until now.
                if (alwaysShown.Contains(cell) || !cellClusters.TryGetValue(cell, out HashSet<int>? donorSet) || donorSet.Count == 0)
                    alwaysShown.Add(parent);
                else
                {
                    if (!cellClusters.TryGetValue(parent, out HashSet<int>? parentSet))
                        cellClusters[parent] = parentSet = new HashSet<int>();
                    parentSet.UnionWith(donorSet);
                }

                from.Remove(key);
                if (from.Count == 0)
                    cells.Remove(cell);
                moved++;
            }
        }
        foreach (CellKey cell in alwaysShown)
            cellClusters.Remove(cell);
        return moved;
    }

    private static HashSet<SurfaceKey> FindCoplanarTranslucentKeys(
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
        Dictionary<SurfaceKey, bool> movable,
        Func<SurfaceKey, bool> depthOrdered,
        Func<SurfaceKey, bool>? isPolygonOffset)
    {
        var result = new HashSet<SurfaceKey>();
        var stats = new Dictionary<SurfaceKey, (int CellCount, int TriCount, bool Valid, Vector3 Origin, Vector3 Normal, Vector3 Min, Vector3 Max)>();
        var polyOffStats = isPolygonOffset is not null ? new Dictionary<SurfaceKey, (int CellCount, int TriCount)>() : null;

        foreach (var cellKv in cells)
        {
            foreach (var kv in cellKv.Value)
            {
                SurfaceKey key = kv.Key;
                if (key.WaterFace >= 0 || key.TextureIndex <= MegaKeyBase)
                    continue;
                if (!movable.TryGetValue(key, out bool ok))
                    movable[key] = ok = depthOrdered(key);
                if (ok)
                    continue;

                SurfaceBuilder sb = kv.Value;
                int tris = sb.Indices.Count / 3;
                if (tris == 0 || sb.Positions.Count < 3)
                    continue;

                if (polyOffStats is not null && isPolygonOffset!(key))
                {
                    polyOffStats.TryGetValue(key, out var ps);
                    polyOffStats[key] = (ps.CellCount + 1, ps.TriCount + tris);
                    continue;
                }

                if (!stats.TryGetValue(key, out var st))
                {
                    Vector3 p0 = sb.Positions[sb.Indices[0]];
                    Vector3 p1 = sb.Positions[sb.Indices[1]];
                    Vector3 p2 = sb.Positions[sb.Indices[2]];
                    Vector3 n = (p1 - p0).Cross(p2 - p0);
                    float lenSq = n.LengthSquared();
                    if (lenSq < 1e-6f)
                    {
                        stats[key] = (1, tris, false, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero);
                        continue;
                    }
                    n /= MathF.Sqrt(lenSq);
                    st = (0, 0, true, p0, n, p0, p0);
                }

                if (!st.Valid)
                    continue;

                int totalTris = st.TriCount + tris;
                if (totalTris > 256)
                {
                    stats[key] = st with { Valid = false };
                    continue;
                }

                Vector3 mn = st.Min, mx = st.Max;
                bool coplanar = true;
                for (int i = 0; i < sb.Positions.Count; i++)
                {
                    Vector3 p = sb.Positions[i];
                    if (MathF.Abs((p - st.Origin).Dot(st.Normal)) > 1.0f)
                    {
                        coplanar = false;
                        break;
                    }
                    if (p.X < mn.X) mn.X = p.X;
                    if (p.Y < mn.Y) mn.Y = p.Y;
                    if (p.Z < mn.Z) mn.Z = p.Z;
                    if (p.X > mx.X) mx.X = p.X;
                    if (p.Y > mx.Y) mx.Y = p.Y;
                    if (p.Z > mx.Z) mx.Z = p.Z;
                }

                if (!coplanar || (mx.X - mn.X) > 2048f || (mx.Y - mn.Y) > 2048f || (mx.Z - mn.Z) > 2048f)
                    stats[key] = st with { Valid = false };
                else
                    stats[key] = (st.CellCount + 1, totalTris, true, st.Origin, st.Normal, mn, mx);
            }
        }

        foreach (var kv in stats)
            if (kv.Value.Valid && kv.Value.CellCount >= 2)
                result.Add(kv.Key);
        if (polyOffStats is not null)
            foreach (var kv in polyOffStats)
                if (kv.Value.CellCount >= 2 && kv.Value.TriCount <= 512)
                    result.Add(kv.Key);
        return result;
    }

    private readonly record struct QuantizedPlane(int Nx, int Ny, int Nz, int Dist);

    private static bool TryQuantizeTrianglePlane(in Vector3 p0, in Vector3 p1, in Vector3 p2, out QuantizedPlane plane)
    {
        Vector3 n = (p1 - p0).Cross(p2 - p0);
        float lenSq = n.LengthSquared();
        if (lenSq < 1e-6f)
        {
            plane = default;
            return false;
        }
        n /= MathF.Sqrt(lenSq);
        // Canonicalize sign so opposing faces on the exact same geometric plane share one key (a single plane
        // cannot self-overlap in depth from any camera angle regardless of winding).
        if (n.X < -1e-4f || (MathF.Abs(n.X) <= 1e-4f && (n.Y < -1e-4f || (MathF.Abs(n.Y) <= 1e-4f && n.Z < 0f))))
            n = -n;
        float d = n.Dot(p0);
        plane = new QuantizedPlane(
            (int)MathF.Round(n.X * 100f),
            (int)MathF.Round(n.Y * 100f),
            (int)MathF.Round(n.Z * 100f),
            (int)MathF.Round(d * 0.5f));
        return true;
    }

    /// <summary>
    /// Lossless per-plane grouping for multi-plane small translucent surfaces (e.g. <c>misc-glass</c> windows
    /// spanning 12–16 cells across 2–4 distinct walls/skylights): splits triangles by exact geometric plane
    /// whenever doing so strictly reduces the total draw count, then registers each multi-cell plane group
    /// (<see cref="SurfaceKey.WaterFace"/> &lt;= -2) in <paramref name="coplanarTranslucent"/> so the hierarchical
    /// coalescer merges each plane into a single draw across 1024u grid boundaries with zero depth-order change.
    /// </summary>
    private static void SplitMultiPlaneTranslucentKeys(
        Dictionary<CellKey, Dictionary<SurfaceKey, SurfaceBuilder>> cells,
        Dictionary<SurfaceKey, bool> movable,
        Func<SurfaceKey, bool> depthOrdered,
        HashSet<SurfaceKey> coplanarTranslucent)
    {
        var totals = new Dictionary<SurfaceKey, (int CellCount, int TriCount)>();
        foreach (var cellKv in cells)
        {
            if (cellKv.Key.Level != 0) continue;
            foreach (var kv in cellKv.Value)
            {
                SurfaceKey key = kv.Key;
                if (key.WaterFace >= 0 || key.TextureIndex <= MegaKeyBase || coplanarTranslucent.Contains(key))
                    continue;
                if (!movable.TryGetValue(key, out bool ok))
                    movable[key] = ok = depthOrdered(key);
                if (ok)
                    continue;
                int tris = kv.Value.Indices.Count / 3;
                if (tris == 0) continue;
                totals.TryGetValue(key, out var cur);
                totals[key] = (cur.CellCount + 1, cur.TriCount + tris);
            }
        }

        int nextCoplanarId = -2;
        foreach (var tkv in totals)
        {
            SurfaceKey key = tkv.Key;
            if (tkv.Value.CellCount < 2 || tkv.Value.TriCount > 512)
                continue;

            var planeCells = new Dictionary<QuantizedPlane, HashSet<CellKey>>();
            var planeExtents = new Dictionary<QuantizedPlane, (Vector3 Min, Vector3 Max)>();
            bool allPlanar = true;

            foreach (var cellKv in cells)
            {
                if (cellKv.Key.Level != 0 || !cellKv.Value.TryGetValue(key, out SurfaceBuilder? sb))
                    continue;
                for (int t = 0; t + 2 < sb.Indices.Count; t += 3)
                {
                    Vector3 p0 = sb.Positions[sb.Indices[t]];
                    Vector3 p1 = sb.Positions[sb.Indices[t + 1]];
                    Vector3 p2 = sb.Positions[sb.Indices[t + 2]];
                    if (!TryQuantizeTrianglePlane(in p0, in p1, in p2, out QuantizedPlane pl))
                    {
                        allPlanar = false;
                        break;
                    }
                    if (!planeCells.TryGetValue(pl, out HashSet<CellKey>? set))
                        planeCells[pl] = set = new HashSet<CellKey>();
                    set.Add(cellKv.Key);

                    Vector3 tMin = new(MathF.Min(p0.X, MathF.Min(p1.X, p2.X)), MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)), MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z)));
                    Vector3 tMax = new(MathF.Max(p0.X, MathF.Max(p1.X, p2.X)), MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y)), MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z)));
                    if (planeExtents.TryGetValue(pl, out var ext))
                    {
                        planeExtents[pl] = (
                            new Vector3(MathF.Min(ext.Min.X, tMin.X), MathF.Min(ext.Min.Y, tMin.Y), MathF.Min(ext.Min.Z, tMin.Z)),
                            new Vector3(MathF.Max(ext.Max.X, tMax.X), MathF.Max(ext.Max.Y, tMax.Y), MathF.Max(ext.Max.Z, tMax.Z)));
                    }
                    else
                    {
                        planeExtents[pl] = (tMin, tMax);
                    }
                }
                if (!allPlanar) break;
            }
            if (!allPlanar) continue;

            // Assign coalescable plane keys only to planes that span >= 2 cells and <= 3072u extent.
            var planeKeys = new Dictionary<QuantizedPlane, SurfaceKey>();
            int mergedCellDrawsSaved = 0;
            foreach (var pkv in planeCells)
            {
                if (pkv.Value.Count < 2) continue;
                var ext = planeExtents[pkv.Key];
                if ((ext.Max.X - ext.Min.X) > 3072f || (ext.Max.Y - ext.Min.Y) > 3072f || (ext.Max.Z - ext.Min.Z) > 3072f)
                    continue;
                planeKeys[pkv.Key] = key with { WaterFace = nextCoplanarId-- };
                mergedCellDrawsSaved += pkv.Value.Count - 1;
            }
            if (planeKeys.Count == 0) continue;

            // Count how many original cells keep non-merged triangles so we strictly reduce total draw count.
            int cellsWithRemainder = 0;
            foreach (var cellKv in cells)
            {
                if (cellKv.Key.Level != 0 || !cellKv.Value.TryGetValue(key, out SurfaceBuilder? sb))
                    continue;
                bool hasRem = false;
                for (int t = 0; t + 2 < sb.Indices.Count; t += 3)
                {
                    if (TryQuantizeTrianglePlane(sb.Positions[sb.Indices[t]], sb.Positions[sb.Indices[t + 1]], sb.Positions[sb.Indices[t + 2]], out QuantizedPlane pl)
                        && !planeKeys.ContainsKey(pl))
                    {
                        hasRem = true;
                        break;
                    }
                }
                if (hasRem) cellsWithRemainder++;
            }
            int projectedDraws = planeKeys.Count + cellsWithRemainder;
            if (projectedDraws >= tkv.Value.CellCount)
                continue;

            foreach (SurfaceKey pk in planeKeys.Values)
            {
                coplanarTranslucent.Add(pk);
                movable[pk] = false;
            }

            foreach (var cellKv in cells)
            {
                if (cellKv.Key.Level != 0 || !cellKv.Value.TryGetValue(key, out SurfaceBuilder? sb))
                    continue;
                var splitBuckets = new Dictionary<SurfaceKey, SurfaceBuilder>();
                var vertRemap = new Dictionary<(SurfaceKey Key, int SrcIdx), int>();
                bool hasUv2 = sb.Uv2.Count == sb.Positions.Count;
                bool hasColors = sb.Colors.Count == sb.Positions.Count;
                bool hasTangents = sb.Tangents is not null && sb.Tangents.Count == sb.Positions.Count * 4;
                bool hasC0 = sb.Custom0 is not null && sb.Custom0.Count == sb.Positions.Count * 4;
                bool hasC1 = sb.Custom1 is not null && sb.Custom1.Count == sb.Positions.Count * 4;
                bool hasFaces = sb.TriangleFaces.Count == sb.Indices.Count / 3;

                for (int t = 0, triIdx = 0; t + 2 < sb.Indices.Count; t += 3, triIdx++)
                {
                    int i0 = sb.Indices[t], i1 = sb.Indices[t + 1], i2 = sb.Indices[t + 2];
                    TryQuantizeTrianglePlane(sb.Positions[i0], sb.Positions[i1], sb.Positions[i2], out QuantizedPlane pl);
                    SurfaceKey dstKey = planeKeys.TryGetValue(pl, out SurfaceKey pk) ? pk : key;
                    if (!splitBuckets.TryGetValue(dstKey, out SurfaceBuilder? dst))
                        splitBuckets[dstKey] = dst = new SurfaceBuilder();

                    int RemapVert(int srcIdx)
                    {
                        var rk = (dstKey, srcIdx);
                        if (vertRemap.TryGetValue(rk, out int mapped))
                            return mapped;
                        mapped = dst.Positions.Count;
                        vertRemap[rk] = mapped;
                        dst.Positions.Add(sb.Positions[srcIdx]);
                        dst.Normals.Add(sb.Normals[srcIdx]);
                        dst.Uvs.Add(sb.Uvs[srcIdx]);
                        if (hasUv2) dst.Uv2.Add(sb.Uv2[srcIdx]);
                        if (hasColors) dst.Colors.Add(sb.Colors[srcIdx]);
                        if (hasTangents)
                        {
                            var dt = dst.Tangents ??= new List<float>();
                            int b = srcIdx * 4;
                            dt.Add(sb.Tangents![b]); dt.Add(sb.Tangents[b + 1]); dt.Add(sb.Tangents[b + 2]); dt.Add(sb.Tangents[b + 3]);
                        }
                        if (hasC0)
                        {
                            var dc0 = dst.Custom0 ??= new List<float>();
                            int b = srcIdx * 4;
                            dc0.Add(sb.Custom0![b]); dc0.Add(sb.Custom0[b + 1]); dc0.Add(sb.Custom0[b + 2]); dc0.Add(sb.Custom0[b + 3]);
                        }
                        if (hasC1)
                        {
                            var dc1 = dst.Custom1 ??= new List<float>();
                            int b = srcIdx * 4;
                            dc1.Add(sb.Custom1![b]); dc1.Add(sb.Custom1[b + 1]); dc1.Add(sb.Custom1[b + 2]); dc1.Add(sb.Custom1[b + 3]);
                        }
                        return mapped;
                    }

                    dst.Indices.Add(RemapVert(i0));
                    dst.Indices.Add(RemapVert(i1));
                    dst.Indices.Add(RemapVert(i2));
                    if (hasFaces) dst.TriangleFaces.Add(sb.TriangleFaces[triIdx]);
                }

                cellKv.Value.Remove(key);
                foreach (var skv in splitBuckets)
                    cellKv.Value[skv.Key] = skv.Value;
            }
        }
    }

    /// <summary>A legacy session's gloss takes the shader's dpglossexponentmod and dpglossintensitymod, as
    /// DarkPlaces does (LightmapShader "dp_exact"); the native highlight is its own and is left alone.</summary>
    private static ShaderMaterial WithDarkPlacesGloss(AssetSystem assets, string shaderName, ShaderMaterial material)
    {
        if (assets.GetShader(shaderName) is not { } def) return material;
        if (def.PolygonOffset) LightmapShader.ApplyPolygonOffset(material);
        if (def.Cull == CullMode.None) LightmapShader.ApplyTwoSided(material);
        if (!assets.DarkPlacesRules) return material;
        if (def.Dp.GlossExponentMod is { } exponent) material.SetShaderParameter(LightmapShader.DpGlossExponentModUniform, exponent);
        if (def.Dp.GlossIntensityMod is { } intensity) material.SetShaderParameter(LightmapShader.DpGlossIntensityModUniform, intensity);
        return material;
    }

    /// <summary>The shared material for an atlas-merged lightmapped surface family (one per texture): the
    /// regular lightmap-shader build, but bound to the ATLAS textures instead of a single page.</summary>
    private static Material ResolveAtlasSurfaceMaterial(BspData bsp, AssetSystem assets, int textureIndex,
        LightmapAtlas atlas)
    {
        string shaderName = (textureIndex >= 0 && textureIndex < bsp.Textures.Length)
            ? bsp.Textures[textureIndex].ShaderName
            : string.Empty;
        if (assets.DarkPlacesRules && assets.GetShader(shaderName) is { } def
            && DpSurfaceShader.CompileLightmapped(def, assets, atlas.Lightmap) is { } faithful)
            return faithful;   // a blended, animated or terrain-blended lit surface, by DarkPlaces' rules
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);
        Texture2D? deluxeTs = !PieceBuild && atlas.CanUseTangentDeluxe(textureIndex) ? atlas.DeluxeTangent : null;
        return WithDarkPlacesGloss(assets, shaderName, LightmapShader.MakeMaterial(diffuse.Texture, atlas.Lightmap, deluxemap: atlas.Deluxe,
            albedoUvScale: diffuse.UvScale, alphaCutoff: diffuse.AlphaCutoff, glow: diffuse.Glow,
            translucent: diffuse.Translucent, normal: diffuse.Normal, gloss: diffuse.Gloss,
            reflectMask: diffuse.ReflectMask, reflectCube: diffuse.ReflectCube, deluxemapTangent: deluxeTs, worldCellScoped: !PieceBuild));
    }

    /// <summary>
    /// Get the lightmap page texture for the de-interleaved slot <paramref name="lightmapIndex"/>: upload the
    /// internal 128x128 RGB page as an <see cref="ImageTexture"/>, or — when the BSP has no internal pages —
    /// try the external <c>maps/&lt;mapname&gt;/lm_NNNN</c> image. Returns null if neither is available (clean
    /// fallback). Pages are cached on the <see cref="BspData"/> instance so repeated surfaces reuse one texture.
    ///
    /// On a deluxemapped map the on-disk <c>lm_NNNN</c> files still interleave lightmap/deluxe pages, so the
    /// de-interleaved slot <c>k</c> maps to file <c>lm_{2k}</c> (the even page) — mirroring DP, which merges the
    /// external set the same way it merges the internal lump (<c>Mod_Q3BSP_LoadLightmaps</c>).
    /// </summary>
    private static Texture2D? LoadLightmap(BspData bsp, AssetSystem assets, int lightmapIndex, string mapName, bool deluxe)
    {
        // Internal lightmap pages.
        if (bsp.Lightmaps.Length > 0)
        {
            if (lightmapIndex < 0 || lightmapIndex >= bsp.Lightmaps.Length)
                return null;
            if (_lightmapCache.TryGetValue((bsp, lightmapIndex), out Texture2D? cached)
                && (cached is null || GodotObject.IsInstanceValid(cached)))
                return cached;

            ImageTexture tex = UploadLightmapPage(bsp.Lightmaps[lightmapIndex], bsp.LightmapWidth, bsp.LightmapHeight);
            _lightmapCache[(bsp, lightmapIndex)] = tex;
            return tex;
        }

        // External lm_NNNN images (only if we know the map name and the facade can find them).
        if (!string.IsNullOrEmpty(mapName))
        {
            // Deluxemapped external set: lightmap slot k is the even file lm_{2k} (odd files are deluxe).
            int fileIndex = deluxe ? lightmapIndex * 2 : lightmapIndex;
            return assets.LoadTexture($"maps/{ExternalLightmapBaseName(mapName)}/lm_{fileIndex:0000}");
        }

        return null;
    }

    /// <summary>Reduce a map name ("maps/foo", "foo", or a path with extension) to the bare map basename.</summary>
    private static string ExternalLightmapBaseName(string mapName)
    {
        string baseName = mapName;
        int slash = baseName.Replace('\\', '/').LastIndexOf('/');
        if (slash >= 0)
            baseName = baseName[(slash + 1)..];
        int dot = baseName.LastIndexOf('.');
        if (dot >= 0)
            baseName = baseName[..dot];
        return baseName;
    }

    /// <summary>
    /// Get the deluxe (light-direction) page that pairs with the de-interleaved slot
    /// <paramref name="lightmapIndex"/>, or null when the map is not deluxemapped. The slot index matches the
    /// (already-halved) lightmap index because <see cref="BspData.Deluxemaps"/> is de-interleaved in lockstep
    /// with <see cref="BspData.Lightmaps"/> (DP <c>Mod_Q3BSP_LoadLightmaps</c>: even page = lightmap, odd =
    /// deluxe). Internal pages upload from the byte buffer; an external deluxemapped set reads file
    /// <c>lm_{2k+1}</c> (the odd page) through the VFS. Uploaded as plain RGB (a packed direction, not a
    /// color), cached per slot.
    /// </summary>
    private static Texture2D? LoadDeluxemap(BspData bsp, AssetSystem assets, int lightmapIndex, string mapName, bool deluxe)
    {
        if (!deluxe)
            return null;
        if (lightmapIndex < 0)
            return null;
        // Internal deluxe pages (de-interleaved out of the lightmap lump).
        if (bsp.Deluxemaps.Length > 0)
        {
            if (lightmapIndex >= bsp.Deluxemaps.Length)
                return null;
            if (_deluxemapCache.TryGetValue((bsp, lightmapIndex), out Texture2D? cached)
                && (cached is null || GodotObject.IsInstanceValid(cached)))
                return cached;
            byte[]? page = bsp.Deluxemaps[lightmapIndex];
            if (page is null)
                return null;
            ImageTexture tex = UploadLightmapPage(page, bsp.LightmapWidth, bsp.LightmapHeight);
            _deluxemapCache[(bsp, lightmapIndex)] = tex;
            return tex;
        }

        // External deluxemapped set: deluxe slot k is the odd file lm_{2k+1}.
        // Owned and cached by AssetSystem (like external lightmaps above) — never stored in _deluxemapCache so
        // MapLoader.CollectResources only collects MapLoader-owned internal pages and never disposes shared textures.
        if (!string.IsNullOrEmpty(mapName))
            return assets.LoadTexture($"maps/{ExternalLightmapBaseName(mapName)}/lm_{lightmapIndex * 2 + 1:0000}");

        return null;
    }

    /// <summary>Upload a raw 128x128 RGB lightmap page to an <see cref="ImageTexture"/> (RGB8, no mips).</summary>
    private static ImageTexture UploadLightmapPage(byte[] page, int width, int height)
    {
        // BSP pages are tightly-packed RGB (3 bytes/texel); Godot's Rgb8 format matches that layout.
        int needed = width * height * 3;
        byte[] data = page;
        if (page.Length != needed)
        {
            // Pad/clip defensively so a short/long page still produces a valid texture.
            data = new byte[needed];
            Array.Copy(page, data, Math.Min(page.Length, needed));
        }

        Image img = Image.CreateFromData(width, height, false, Image.Format.Rgb8, data);
        return ImageTexture.CreateFromImage(img);
    }

    // Cache of uploaded internal lightmap pages, keyed by (map, page index), so the many surfaces that
    // share one page reuse a single GPU texture rather than re-uploading the 48 KB image each time.
    private static readonly Dictionary<(BspData, int), Texture2D?> _lightmapCache = new();

    // Same idea for the de-interleaved deluxe (light-direction) pages on a deluxemapped map.
    private static readonly Dictionary<(BspData, int), Texture2D?> _deluxemapCache = new();

    /// <summary>
    /// Forgets the lightmap and deluxe pages uploaded for <paramref name="bsp"/> and gives up this cache's
    /// hold on them and on the parsed map itself. For an owner whose level is over: both caches are keyed by the
    /// map object, so nothing can ask for these pages again once that object is dropped, and they are otherwise
    /// kept for the life of the process. Nothing is destroyed here: a page still bound to a material lives until that material is
    /// freed, and the rest goes when the collector finds it unreferenced.
    /// Returns how many pages were let go.
    /// </summary>
    public static int ReleaseLightmaps(BspData bsp)
    {
        int released = 0;
        foreach (Dictionary<(BspData, int), Texture2D?> cache in new[] { _lightmapCache, _deluxemapCache })
        {
            List<(BspData, int)>? keys = null;
            foreach (KeyValuePair<(BspData, int), Texture2D?> entry in cache)
            {
                if (!ReferenceEquals(entry.Key.Item1, bsp)) continue;
                (keys ??= new List<(BspData, int)>()).Add(entry.Key);
                released++;
            }
            if (keys is not null)
                foreach ((BspData, int) key in keys) cache.Remove(key);
        }
        return released;
    }

    /// <summary>
    /// Adds every image, texture and material made for one map to <paramref name="into"/> and forgets the lightmap pages,
    /// for an owner that is about to free them all. Meshes are the caller's: it has the nodes.
    /// </summary>
    internal static void CollectResources(BspData? bsp, PreparedLightmapPages? light, PreparedWorldGeometry? world, ICollection<Resource> into)
    {
        void Take(Resource? r) { if (r is not null) into.Add(r); }
        if (light is not null)
        {
            foreach (Image i in light.Pages.Values) Take(i);
            foreach (Image i in light.DeluxePages.Values) Take(i);
            Take(light.PackedAtlasImage);
            Take(light.PackedDeluxeImage);
            Take(light.PackedAtlasTexture);
            Take(light.PackedDeluxeTexture);
        }
        if (world is not null)
        {
            foreach (Material m in world.PrebuiltMaterials.Values) Take(m);
            Take(world.Atlas?.Lightmap);
            Take(world.Atlas?.Deluxe);
            Take(world.Atlas?.DeluxeTangent);
        }
        if (bsp is null) return;
        foreach (Dictionary<(BspData, int), Texture2D?> cache in new[] { _lightmapCache, _deluxemapCache })
            foreach (KeyValuePair<(BspData, int), Texture2D?> entry in cache)
                if (ReferenceEquals(entry.Key.Item1, bsp)) Take(entry.Value);
        ReleaseLightmaps(bsp);
    }

    /// <summary>
    /// The effective "is this map deluxemapped" decision, refined for external-lightmap maps that
    /// <see cref="VortexArena.Formats.Bsp.BspReader"/> could not resolve at parse time (no VFS there, so it can't
    /// probe the external pages). DP detects deluxemapping on the external set the same way as the internal
    /// lump: an even page count whose faces only reference even lightmap indices, minus the q3map2 "blank
    /// padding" special case. For a single-lightmap external map (faces index only slot 0) the count-1-vs-2
    /// case is ambiguous without the files, so BspReader conservatively reports "not deluxemapped"; here we have
    /// the VFS, so probe whether the <c>lm_0001</c> page exists and is a real (non-blank) deluxe page and
    /// upgrade the decision to match DP.
    ///
    /// Only the single-lightmap (max referenced slot 0) case can be upgraded — a map with a referenced slot
    /// >= 2 or any odd index was already decided authoritatively by BspReader — and for slot 0 the
    /// <see cref="BspData.RealLightmapIndex"/> halving is a no-op, so this refinement only governs whether the
    /// deluxe page is bound, never the lightmap slot a face resolves to.
    /// </summary>
    private static bool EffectiveDeluxemapped(BspData bsp, AssetSystem assets, string mapName)
    {
        if (bsp.IsDeluxemapped)
            return true;
        if (bsp.Lightmaps.Length != 0)
            return false;                       // internal-page map: BspReader's decision was authoritative
        if (string.IsNullOrEmpty(mapName))
            return false;
        if (!AllFaceLightmapIndicesEven(bsp))
            return false;                       // an odd lightmap index means lm_0001 is a real lightmap page
        // DP keeps deluxemapping when the paired page exists and is not a blank q3map2 pad.
        // Decode as a CPU Image (no wasted standalone GPU texture upload or GPU readback, and thread-safe).
        Image? d1 = assets.LoadImage($"maps/{ExternalLightmapBaseName(mapName)}/lm_0001");
        return d1 is not null && !IsImageNearBlack(d1);
    }

    /// <summary>True if no face references an ODD lightmap index (which would make lm_0001 a real lightmap page,
    /// not a deluxe page). Negative indices (unlit / vertex-lit) are ignored.</summary>
    private static bool AllFaceLightmapIndicesEven(BspData bsp)
    {
        foreach (BspFace f in bsp.Faces)
            if (f.LightmapIndex >= 0 && (f.LightmapIndex & 1) != 0)
                return false;
        return true;
    }

    /// <summary>
    /// True if a candidate deluxe page is effectively all-black — q3map2's blank padding rather than a real
    /// light-direction page (a real deluxe page encodes directions around (128,128,255)). Sampled sparsely; an
    /// unreadable image is assumed real (returns false) so a decode quirk never silently drops deluxe lighting.
    /// </summary>
    private static bool IsImageNearBlack(Image img)
    {
        if (img.IsCompressed())
            img.Decompress();
        int w = img.GetWidth(), h = img.GetHeight();
        if (w <= 0 || h <= 0)
            return false;
        int step = Math.Max(1, Math.Min(w, h) / 16);
        for (int y = 0; y < h; y += step)
        for (int x = 0; x < w; x += step)
        {
            Color c = img.GetPixel(x, y);
            if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// True if the face's texture should be skipped from the render mesh: NODRAW (caulk/clip/trigger
    /// shaders) and sky draw nothing here. The decision unions two authorities — the Q3 surface bits the
    /// reader stored on <see cref="BspTexture.SurfaceFlags"/>, AND the shader's <c>surfaceparm</c> set
    /// (resolved through <paramref name="assets"/>), because many Xonotic surfaces declare
    /// <c>nodraw</c>/<c>sky</c> only in the <c>.shader</c> with no BSP bit set.
    /// </summary>
    private static bool ShouldSkip(BspData bsp, AssetSystem assets, int textureIndex)
    {
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;

        // BSP lump bits.
        int flags = bsp.Textures[textureIndex].SurfaceFlags;
        const int skipMask = Q3SurfaceFlags.NoDraw | Q3SurfaceFlags.Sky;
        if ((flags & skipMask) != 0)
            return true;

        // Shader surfaceparm bits (nodraw / sky).
        SurfaceFlags.SurfaceInfo info = assets.GetSurfaceInfo(bsp.Textures[textureIndex].ShaderName);
        return info.NoDraw || info.Sky;
    }

    /// <summary>
    /// (§12.8 A/B) Merge every OPAQUE world surface into one <see cref="ArrayOccluder3D"/> for Godot's native
    /// occlusion culling (driven by <see cref="WorldOcclusion"/>). Positions are already Godot world-space
    /// (ToGodot'd at append), so the occluder lines up 1:1 with the rendered solid — it can never extend past
    /// real geometry and over-cull. Translucent, liquid, nonsolid (grates/fences), sky and nodraw surfaces are
    /// excluded so nothing visible THROUGH them is wrongly hidden. Returns null when nothing qualifies.
    /// </summary>
    private static (Vector3[]? Verts, int[]? Indices) BuildWorldOccluderArrays(BspData bsp, AssetSystem assets,
        Dictionary<SurfaceKey, SurfaceBuilder> surfaces)
    {
        var verts = new List<Vector3>();
        var indices = new List<int>();
        var remap = new Dictionary<int, int>();
        // Keep only structural Polygon faces with area >= 512 qu^2 (|e1 x e2| >= 1024) so Godot's CPU
        // software occlusion rasterizer skips tens of thousands of tiny detail/trim/patch triangles while
        // preserving solid room-to-room wall occlusion (strictly conservative: fewer occluders never false-cull).
        const float MinCrossSq = 1024f * 1024f;
        foreach (var kv in surfaces)
        {
            if (!IsOpaqueOccluder(bsp, assets, kv.Key.TextureIndex))
                continue;
            SurfaceBuilder sb = kv.Value;
            remap.Clear();
            for (int i = 0; i + 2 < sb.Indices.Count; i += 3)
            {
                int tri = i / 3;
                if (tri < sb.TriangleFaces.Count)
                {
                    int fi = sb.TriangleFaces[tri];
                    if (fi >= 0 && fi < bsp.Faces.Length && bsp.Faces[fi].Type != BspFaceType.Flat)
                        continue;
                }
                int a = sb.Indices[i], b = sb.Indices[i + 1], c = sb.Indices[i + 2];
                Vector3 pa = sb.Positions[a], pb = sb.Positions[b], pc = sb.Positions[c];
                if ((pb - pa).Cross(pc - pa).LengthSquared() < MinCrossSq)
                    continue;
                if (!remap.TryGetValue(a, out int ra)) { ra = verts.Count; verts.Add(pa); remap[a] = ra; }
                if (!remap.TryGetValue(b, out int rb)) { rb = verts.Count; verts.Add(pb); remap[b] = rb; }
                if (!remap.TryGetValue(c, out int rc)) { rc = verts.Count; verts.Add(pc); remap[c] = rc; }
                indices.Add(ra);
                indices.Add(rb);
                indices.Add(rc);
            }
        }
        if (indices.Count == 0)
            return (null, null);
        return (verts.ToArray(), indices.ToArray());
    }

    private static Occluder3D? BuildWorldOccluder(BspData bsp, AssetSystem assets,
        Dictionary<SurfaceKey, SurfaceBuilder> surfaces)
    {
        (Vector3[]? verts, int[]? indices) = BuildWorldOccluderArrays(bsp, assets, surfaces);
        if (verts is null || indices is null)
            return null;

        var occ = new ArrayOccluder3D();
        occ.SetArrays(verts, indices);
        GD.Print($"[MapLoader] occluder: {verts.Length} verts / {indices.Length / 3} tris (structural Polygon >=512qu2, r_occlusion_cull A/B)");
        return occ;
    }

    /// <summary>
    /// True if a texture's surfaces are safe to use as solid occluders: opaque, solid, and actually drawn.
    /// Excludes everything <see cref="ShouldSkip"/> drops (sky/nodraw) plus translucent / liquid / nonsolid
    /// shaders and the compiler-baked NONSOLID bit — any of which would let the camera see PAST the surface,
    /// so occluding behind it would pop real geometry in/out.
    /// </summary>
    private static bool IsOpaqueOccluder(BspData bsp, AssetSystem assets, int textureIndex)
    {
        if (ShouldSkip(bsp, assets, textureIndex))
            return false;
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;
        if ((bsp.Textures[textureIndex].SurfaceFlags & Q3SurfaceFlags.NonSolid) != 0)
            return false;
        SurfaceFlags.SurfaceInfo info = assets.GetSurfaceInfo(bsp.Textures[textureIndex].ShaderName);
        if (info.NonSolid || info.Translucent || info.Liquid)
            return false;
        // A blended or alpha-tested shader is seen through whether or not it says "surfaceparm trans"
        // (effects_beam/beam-*, exx/floor-grate*).
        return assets.GetShader(bsp.Textures[textureIndex].ShaderName) is not { } def
            || VortexArena.Formats.Vmap.VmapOccluderBaker.IsShaderOpaqueOccluder(def);
    }

    /// <summary>
    /// The de-interleaved lightmap page a face renders with, or -1 if it should render unlit (no lightmap).
    /// Returns -1 when the face has no valid <see cref="BspFace.LightmapIndex"/> OR the shader suppresses
    /// lightmaps (<c>surfaceparm nolightmap</c>/sky/liquid/fog) — those surfaces must not split into a lightmap
    /// material, and feeding them a page would double-light. Note <c>surfaceparm trans</c> does NOT suppress:
    /// alpha-masked grates and lit glass keep the lightmap their BSP face carries.
    ///
    /// On a deluxemapped map the face's stored index counts both lightmap and deluxe pages, so it is halved
    /// (<see cref="BspData.RealLightmapIndex"/>) to address the de-interleaved <see cref="BspData.Lightmaps"/>
    /// array — this is what keeps the light-direction pages out of the lightmap atlas.
    /// </summary>
    private static int LightmapForFace(BspData bsp, AssetSystem assets, BspFace face)
    {
        if (face.LightmapIndex < 0)
            return -1;
        if (face.TextureIndex >= 0 && face.TextureIndex < bsp.Textures.Length)
        {
            SurfaceFlags.SurfaceInfo info = assets.GetSurfaceInfo(bsp.Textures[face.TextureIndex].ShaderName);
            if (info.NoLightmap)
                return -1;
            // A legacy session: a shader DarkPlaces draws full-bright (no stage asks for light, or a blend it
            // cannot light) ignores the page its faces were given (MATERIALFLAG_FULLBRIGHT, MODE_FLATCOLOR).
            // A full-bright BLENDED one (a light beam, a warpzone rim) ignores it under either set of rules: the
            // lightmap material is opaque, so the page would turn the glow into a solid quad.
            if (assets.GetShader(bsp.Textures[face.TextureIndex].ShaderName) is { } def
                && DpMaterialRules.Plan(def) is { FullBright: true } plan
                && (assets.DarkPlacesRules || plan.Blended))
                return -1;
        }
        return bsp.RealLightmapIndex(face.LightmapIndex);
    }

    /// <summary>
    /// The bucketing key for a face's lighting: a real de-interleaved lightmap slot (>= 0), the vertex-lit
    /// sentinel (<see cref="VertexLitKey"/>), or -1 (unlit / shader-owned). A face with no lightmap page that
    /// is a plain default-shaded world surface (no <c>.shader</c> entry) is vertex-lit — q3map2 baked its
    /// lighting into the per-vertex RGB (DP MODE_VERTEXCOLOR) — so it must not be dropped into a realtime-lit
    /// StandardMaterial3D; surfaces WITH a shader keep that shader (it carries its own rgbGen/lighting).
    /// </summary>
    private static int LightmapKeyForFace(BspData bsp, AssetSystem assets, BspFace face)
    {
        int lm = LightmapForFace(bsp, assets, face);
        if (lm >= 0)
            return lm;
        return IsVertexLitCandidate(bsp, assets, face) ? VertexLitKey : -1;
    }

    /// <summary>
    /// True if a face with no lightmap page should render vertex-lit (DP MODE_VERTEXCOLOR): it has no
    /// <c>.shader</c> entry, so it falls on Q3's default shading where, lacking a lightmap, the per-vertex RGB
    /// is the lighting. Sky/nodraw faces are already removed by <see cref="ShouldSkip"/> before bucketing, so
    /// the only discriminator left is whether a shader owns the surface's coloring.
    /// </summary>
    private static bool IsVertexLitCandidate(BspData bsp, AssetSystem assets, BspFace face)
    {
        if (face.TextureIndex < 0 || face.TextureIndex >= bsp.Textures.Length)
            return false;
        return assets.GetShader(bsp.Textures[face.TextureIndex].ShaderName) is null;
    }

    // -------------------------------------------------------------------------------------------------
    //  Collision
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Convert every BSP brush into an engine <see cref="Brush"/> and build the broadphase grid. Each
    /// brush side's plane comes from <see cref="BspData.Planes"/>; the brush carries the content flags
    /// from its texture entry (lava/slime/clip/solid) which drive the trace's SUPERCONTENTS mask. Brushes
    /// with no derivable geometry (fewer than 4 valid planes / degenerate windings) are skipped.
    /// Everything is in Quake coords — the trace service consumes it directly.
    ///
    /// <paramref name="assets"/> is accepted for signature symmetry (surface-flag lookups, future shader
    /// content overrides); brush contents are the BSP texture's RAW Q3 native flags converted to SUPERCONTENTS
    /// inside <see cref="BspCollisionBuilder"/> (DP's Mod_Q3BSP_SuperContentsFromNativeContents) — NOT the raw
    /// on-disk bits, which would alias the trace masks.
    /// </summary>
    public static CollisionWorld BuildCollision(BspData bsp, AssetSystem? assets = null)
    {
        _ = assets;
        // The brush-building moved to the Godot-free engine layer (BspCollisionBuilder) so the headless server
        // and unit tests can build collision without Godot. This returns only the static world (worldspawn);
        // the inline "*N" brush models are registered separately via BspCollisionBuilder.RegisterSubmodels so
        // SOLID_BSP entities (doors/plats) clip against their real moving brushes instead of an AABB.
        return BspCollisionBuilder.Build(bsp).World;
    }

    /// <summary>
    /// Build a secondary Godot collision body from the render triangles (a single concave trimesh). This
    /// is optional and independent of the engine <see cref="CollisionWorld"/> — it exists only for Godot's
    /// own physics (e.g. ragdolls, dropped pickups, area overlaps) that want a <see cref="StaticBody3D"/>
    /// in the scene tree. Sky/nodraw faces are skipped; patches are included (tessellated). Returns a
    /// <see cref="StaticBody3D"/> ready to add to the scene, or null if there is nothing to collide.
    /// </summary>
    public static StaticBody3D? BuildCollisionMesh(BspData bsp)
    {
        var faces = new List<Vector3>();

        // Polygon/mesh faces: expand each index into a triangle vertex (concave shapes take a flat soup).
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Flat && face.Type != BspFaceType.Mesh)
                continue;
            if (ShouldSkipCollision(bsp, face.TextureIndex))
                continue;

            int end = face.FirstIndex + face.IndexCount;
            for (int e = face.FirstIndex; e < end; e++)
            {
                if (e < 0 || e >= bsp.Triangles.Length)
                    continue;
                int local = bsp.Triangles[e];
                int src = face.FirstVertex + local;
                if (src < 0 || src >= bsp.Vertices.Length)
                    continue;
                faces.Add(Coords.ToGodot(bsp.Vertices[src].Position));
            }
        }

        // Bezier patches: triangulated.
        for (int fi = 0; fi < bsp.Faces.Length; fi++)
        {
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Patch)
                continue;
            if (ShouldSkipCollision(bsp, face.TextureIndex))
                continue;
            (int su, int sv) = BezierPatch.SubdivisionsForUV(face, bsp.Vertices, SubdivisionTolerance());
            BezierPatch.Tessellation? tess = BezierPatch.Tessellate(face, bsp.Vertices, su, sv);
            if (tess is null)
                continue;
            for (int i = 0; i < tess.Indices.Count; i++)
                faces.Add(Coords.ToGodot(tess.Vertices[tess.Indices[i]].Position));
        }

        if (faces.Count < 3)
            return null;

        var shape = new ConcavePolygonShape3D { Data = faces.ToArray() };
        var body = new StaticBody3D { Name = "MapCollision" };
        body.AddChild(new CollisionShape3D { Name = "Trimesh", Shape = shape });
        return body;
    }

    /// <summary>Trimesh skip mask: drop nodraw and non-solid hint surfaces (but keep sky as a wall).</summary>
    private static bool ShouldSkipCollision(BspData bsp, int textureIndex)
    {
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;
        return (bsp.Textures[textureIndex].SurfaceFlags & (Q3SurfaceFlags.NoDraw | Q3SurfaceFlags.NonSolid)) != 0;
    }

    /// <summary>
    /// Compute the corner vertices of a convex brush from its bounding planes: intersect every triple of
    /// planes and keep the points that lie inside (or on) all planes. This is the standard Quake
    /// brush-winding derivation; the trace service uses these points for its SAT projections.
    /// </summary>
    // -------------------------------------------------------------------------------------------------
    //  Spawn points
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Parse player spawn entities from the entity lump. Matches any classname beginning with
    /// <c>info_player_</c> (covers <c>info_player_deathmatch</c>, <c>info_player_start</c>,
    /// <c>info_player_team*</c>). Yields each spawn's Quake-space origin and yaw angle (the entity
    /// <c>"angle"</c> key, default 0). Origin/angle stay in Quake coords for the sim.
    /// </summary>
    public static IEnumerable<(string classname, NVec3 origin, float angle)> SpawnPoints(BspData bsp)
    {
        foreach (var ent in bsp.Entities)
        {
            if (!ent.TryGetValue("classname", out string? classname) || classname is null)
                continue;
            if (!classname.StartsWith("info_player_", StringComparison.Ordinal))
                continue;

            NVec3 origin = NVec3.Zero;
            if (ent.TryGetValue("origin", out string? originStr) && originStr is not null)
                origin = ParseVec3(originStr);

            float angle = 0f;
            if (ent.TryGetValue("angle", out string? angleStr) && angleStr is not null)
                angle = ParseFloat(angleStr);

            yield return (classname, origin, angle);
        }
    }

    // -------------------------------------------------------------------------------------------------
    //  Worldspawn
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Map-wide environment settings pulled from the <c>worldspawn</c> entity (the first entity in the
    /// lump). All fields are optional; unset keys keep their defaults. Colors are linear RGB 0..1, the
    /// gravity is the Quake scalar (Xonotic default 800), and <see cref="Sky"/> is the skybox basename.
    /// </summary>
    public readonly struct Worldspawn
    {
        public readonly string Message;       // map title ("message")
        public readonly string Sky;           // skybox basename ("sky" / "_skybox" / "skyname")
        public readonly float Gravity;        // "gravity" (default 800)
        public readonly bool HasFog;
        public readonly Color FogColor;       // parsed from "fog" (… r g b …)
        public readonly float FogDensity;     // density term from "fog" (DP fog_density)
        public readonly float FogAlpha;       // max fog opacity (DP fog_alpha; default 1)
        public readonly float FogStart;       // distance before which there is no fog (DP fog_start; default 0)
        public readonly float FogEnd;         // distance at which fog buildup stops (DP fog_end; default 16384)

        public Worldspawn(string message, string sky, float gravity, bool hasFog, Color fogColor,
            float fogDensity, float fogAlpha, float fogStart, float fogEnd)
        {
            Message = message;
            Sky = sky;
            Gravity = gravity;
            HasFog = hasFog;
            FogColor = fogColor;
            FogDensity = fogDensity;
            FogAlpha = fogAlpha;
            FogStart = fogStart;
            FogEnd = fogEnd;
        }
    }

    /// <summary>
    /// Read the worldspawn entity for environment keys (sky, gravity, fog, title). Quake/Xonotic store the
    /// skybox under <c>sky</c>/<c>_skybox</c>/<c>skyname</c>, gravity under <c>gravity</c>, and a fog
    /// directive under <c>fog</c> as <c>"density r g b ..."</c> (DP's R_GetFogFromShader-style string).
    /// Returns defaults (gravity 800, no fog) when worldspawn is absent.
    /// </summary>
    public static Worldspawn BuildWorldspawn(BspData bsp)
    {
        string message = string.Empty;
        string sky = string.Empty;
        float gravity = 800f;
        bool hasFog = false;
        Color fogColor = new Color(0.3f, 0.3f, 0.3f);
        float fogDensity = 0f;
        float fogAlpha = 1f;
        float fogStart = 0f;
        float fogEnd = 16384f;   // DP default fog_end (gl_rmain.c R_UpdateFog).

        if (bsp.Entities.Count > 0)
        {
            IReadOnlyDictionary<string, string> ws = FindWorldspawn(bsp);

            if (ws.TryGetValue("message", out string? m) && m is not null)
                message = m;

            // One key list, shared with the skybox loader and the missing-texture audit (SkyboxPaths).
            sky = SkyboxPaths.WorldspawnSky(bsp);

            if (ws.TryGetValue("gravity", out string? g) && g is not null)
            {
                float parsed = ParseFloat(g);
                if (parsed > 0f)
                    gravity = parsed;
            }

            if (ws.TryGetValue("fog", out string? fog) && !string.IsNullOrWhiteSpace(fog))
            {
                // DP fog string: "<density> <r> <g> <b> [alpha] [start] [end] [...]" (density first, then
                // colour 0..1, then max-opacity alpha, then the start/end distances). See cl_parse.c (sscanf)
                // + gl_rmain.c R_BuildFogTexture.
                var parts = fog.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1)
                {
                    hasFog = true;
                    fogDensity = ParseFloat(parts[0]);
                    if (parts.Length >= 4)
                        fogColor = new Color(ParseFloat(parts[1]), ParseFloat(parts[2]), ParseFloat(parts[3]));
                    if (parts.Length >= 5)
                        fogAlpha = ParseFloat(parts[4]);
                    if (parts.Length >= 6)
                        fogStart = ParseFloat(parts[5]);
                    if (parts.Length >= 7 && ParseFloat(parts[6]) > 0f)
                        fogEnd = ParseFloat(parts[6]);
                }
            }
        }

        return new Worldspawn(message, sky, gravity, hasFog, fogColor, fogDensity, fogAlpha, fogStart, fogEnd);
    }

    /// <summary>
    /// Apply the map's <c>worldspawn</c> "fog" directive to <paramref name="env"/> as Godot depth fog, or
    /// leave fog untouched when the map declares none.
    ///
    /// <para>The crucial faithfulness point: <b>DP fog is BOUNDED, Godot's exponential fog is NOT.</b> DP's
    /// default linear fog (<c>r_fog_exp2 0</c>) gives visibility <c>exp(-density * 0.004 * (dist - start))</c>
    /// (gl_rmain.c R_BuildFogTexture), but the buildup STOPS at <c>fogrange = 2048/density + start</c> (clamped
    /// to <c>fog_end</c>) and the whole fog is scaled by <c>fog_alpha</c> — so most maps are a subtle, capped
    /// haze, not a wall. Feeding the raw <c>density*0.004</c> into Godot's unbounded fog overshoots badly at
    /// distance (the "too thick" bug). Instead we compute DP's true <i>maximum</i> fog opacity (reached at
    /// fogrange and held) and choose the Godot density that reaches exactly that opacity at fogrange — matching
    /// DP across the visible range; it overshoots only beyond fogrange, which is usually past the sightlines.
    /// <see cref="Coords"/> is 1:1 with Godot units. <c>fog_start</c> (no near clearing in Godot's exp fog) is
    /// the one residual approximation.</para>
    /// </summary>
    public static void ApplyFog(Godot.Environment env, BspData? bsp)
    {
        if (bsp is null)
            return;
        Worldspawn ws = BuildWorldspawn(bsp);
        if (ws.HasFog)
            ApplyFogDepth(env, ws.FogDensity, ws.FogColor, ws.FogAlpha, ws.FogStart, ws.FogEnd);
    }

    public static void ApplyMapFog(Godot.Environment env, VortexArena.Common.Menu.MapFogSettings fog)
    {
        env.FogEnabled = false;
        ApplyFogDepth(env, fog.Density, new Color(fog.Colour.X, fog.Colour.Y, fog.Colour.Z),
            fog.Alpha, fog.Start, fog.End);
    }

    public static void ApplyMountedMapFog(Godot.Environment env, BspData bsp, string? authoredFog)
    {
        string? worldspawnFog = null;
        if (bsp.Entities.Count != 0)
            FindWorldspawn(bsp).TryGetValue("fog", out worldspawnFog);
        if (VortexArena.Common.Menu.MapFogSettings.TryParse(authoredFog, out var fog)
            || VortexArena.Common.Menu.MapFogSettings.TryParse(worldspawnFog, out fog))
            ApplyMapFog(env, fog);
        else
            env.FogEnabled = false;
    }

    private static void ApplyFogDepth(Godot.Environment env, float density, Color colour, float alpha, float start, float end)
    {
        if (density <= 0f || alpha <= 0f)
            return;

        // DP fogrange (gl_rmain.c R_UpdateFog, linear mode): the distance at which fog saturates and is held.
        float fogrange = Mathf.Clamp(2048f / density + start, start, end);
        // DP visibility at fogrange: exp(-density * 0.004 * (fogrange - start)); the max fog opacity is then
        // (1 - vis) * fog_alpha (R_BuildFogTexture). This is the haze DP actually shows — typically subtle.
        float buildup = Mathf.Max(1f, fogrange - start);
        float maxVis = Mathf.Exp(-density * 0.004f * buildup);
        float maxFog = (1f - maxVis) * Mathf.Clamp(alpha, 0f, 1f);
        if (maxFog < 0.002f || fogrange <= 0f)
            return;   // negligible fog — leave it off rather than add an invisible cost.

        // Godot's exponential fog amount is 1 - exp(-FogDensity * dist); pick the density that reaches maxFog
        // at fogrange so the visible range tracks DP. (Overshoots only beyond fogrange — past most sightlines.)
        float godotDensity = -Mathf.Log(1f - Mathf.Min(maxFog, 0.98f)) / fogrange;

        env.FogEnabled = true;
        env.FogLightColor = colour;
        env.FogDensity = godotDensity;
        Client.Particles.ParticleFog.SetMapCurve(env, density, alpha, start, fogrange);
        // Don't fully drown the skybox in fog — DP fogs the sky only partially; keep the horizon readable.
        env.FogSkyAffect = 0.5f;
        GD.Print($"[MapLoader] fog: density {density:0.####} alpha {alpha:0.##} start {start:0} " +
                 $"-> maxFog {maxFog:0.00} @ {fogrange:0}u, godotDensity {godotDensity:0.000000} " +
                 $"color ({colour.R:0.00} {colour.G:0.00} {colour.B:0.00})");
    }

    /// <summary>Find the worldspawn entity (by classname; falls back to the first entity, Quake convention).</summary>
    private static IReadOnlyDictionary<string, string> FindWorldspawn(BspData bsp)
    {
        foreach (var ent in bsp.Entities)
        {
            if (ent.TryGetValue("classname", out string? cn) && cn == "worldspawn")
                return ent;
        }
        return bsp.Entities[0];
    }

    // -------------------------------------------------------------------------------------------------
    //  Parsing helpers
    // -------------------------------------------------------------------------------------------------

    private static NVec3 ParseVec3(string s)
    {
        var parts = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        float x = parts.Length > 0 ? ParseFloat(parts[0]) : 0f;
        float y = parts.Length > 1 ? ParseFloat(parts[1]) : 0f;
        float z = parts.Length > 2 ? ParseFloat(parts[2]) : 0f;
        return new NVec3(x, y, z);
    }

    private static float ParseFloat(string s)
        => float.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;
}
