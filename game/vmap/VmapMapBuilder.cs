using Godot;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Materials;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Builds Godot render geometry from an editable <see cref="VmapDocument"/> — the <c>.vmap</c> counterpart of
/// <see cref="MapLoader.BuildMap"/> (design doc §11.2, phase E0).
///
/// The critical difference from the BSP path: nothing here is precompiled. Brush planes are evaluated into
/// polygons by <see cref="VmapGeometryBuilder"/> every build, which is exactly what makes an edited map
/// viewable immediately — no compile step between dragging a wall and seeing it.
///
/// Geometry arrives in Quake space and is converted per-vertex through <see cref="Coords.ToGodot"/>. That
/// mapping is orientation-preserving (determinant +1), so the counter-clockwise-from-outside winding the
/// geometry builder guarantees survives into Godot as correct front faces.
/// </summary>
public static partial class VmapMapBuilder
{
    /// <summary>
    /// World-space cell edge in Quake units for the frustum-culling split. Mirrors
    /// <see cref="MapLoader"/>'s default: without a spatial split every material would be one map-spanning
    /// MeshInstance3D whose AABB never leaves the frustum, so nothing would ever cull.
    /// </summary>
    public const float CellSize = 1024f;

    /// <summary>Node name used when attaching a Tier 2 baked <see cref="OccluderInstance3D"/>.</summary>
    public const string BakedOccluderNodeName = "BakedOccluder";

    /// <summary>
    /// Build the render tree: a root <see cref="Node3D"/> with one <see cref="MeshInstance3D"/> per occupied
    /// spatial cell, each holding one mesh surface per material present in that cell.
    /// </summary>
    /// <param name="doc">The truth document.</param>
    /// <param name="assets">Material facade (resolves shader names to Godot materials).</param>
    /// <param name="options">
    /// Which brushes take part and whether buried faces are removed. Defaults to the editor's world view:
    /// gametype-filtered, occlusion-culled, no sky.
    /// </param>
    /// <param name="lit">
    /// Build materials that RESPOND to light (design doc §10.1 rung 1) rather than fullbright ones. The
    /// fullbright path stays because it is the only thing that is never wrong while geometry is in motion,
    /// and because a map whose lights did not survive compilation has nothing to light it with.
    /// </param>
    /// <param name="cacheDir">
    /// Optional P6 build-cache directory (<see cref="VmapBuildCache.CacheDirFor"/>). When supplied, Tier 1
    /// triangulated surfaces are loaded from <c>derived.vcache</c> on a hash+options hit and rebuilt + saved
    /// silently on a miss.
    /// </param>
    /// <param name="bakedCache">
    /// Optional validated Tier 2 baked cache (<see cref="VmapBuildCache.TryLoadBaked"/>). When present and
    /// carrying a valid <see cref="VmapBakedCache.OccludersBlob"/> blob, attaches an
    /// <see cref="OccluderInstance3D"/> child to the built world root.
    /// </param>
    /// <param name="documentHash">
    /// Optional precomputed canonical document SHA-256 (computed on load before runtime submodel assignment).
    /// When null/empty and <paramref name="cacheDir"/> is set, computed via
    /// <see cref="VmapBuildCache.ComputeDocumentHash"/>.
    /// </param>
    /// <param name="runtime">Playing the map, where native colour can disable the editor's fill lighting.</param>
    public static Node3D BuildMap(VmapDocument doc, AssetSystem assets, VmapSurfaceOptions? options = null,
        bool lit = false, string? cacheDir = null, VmapBakedCache? bakedCache = null, string? documentHash = null,
        VmapLightmapAtlas? lightmapAtlas = null, bool runtime = false,
        bool unbakedAmbientFallback = false, float unbakedAmbientFloor = DefaultUnbakedAmbientFloor)
    {
        Lit = lit;
        UnbakedAmbientFallback = !lit && unbakedAmbientFallback;
        UnbakedAmbientFloor = float.IsFinite(unbakedAmbientFloor)
            ? Math.Clamp(unbakedAmbientFloor, 0.15f, 1.5f)
            : DefaultUnbakedAmbientFloor;
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);

        var path = MapLighting.Read(doc).Path;
        _mapLighting = path != LightingPath.Legacy;
        _enhancedLighting = path == LightingPath.Enhanced;
        _displayFill = runtime && lit && _enhancedLighting && Client.DisplayFramebuffer.Active;
        VmapLightmapAtlas? bakedBlobAtlas = null;
        if (lit && !_mapLighting && lightmapAtlas is null && options?.LightmapAtlas is null
            && bakedCache is not null
            && bakedCache.TryGetBlob(VmapBakedCache.LightmapsBlob, out byte[]? lmBlob)
            && lmBlob is { Length: > 0 })
        {
            VmapLightmapAtlas.TryDeserialize(lmBlob, out bakedBlobAtlas);
        }

        VmapLightmapAtlas? requestedAtlas = lit ? (lightmapAtlas ?? options?.LightmapAtlas ?? bakedBlobAtlas) : null;
        VmapLightmapAtlas? activeAtlas = requestedAtlas is { IsUsable: true } ? requestedAtlas : null;
        UploadLightmapAtlas(activeAtlas);

        options ??= new VmapSurfaceOptions { CullOccludedFaces = true, LightmapAtlas = activeAtlas };
        VmapSurfaceOptions surfaceOptions = ReferenceEquals(options.LightmapAtlas, activeAtlas)
            ? options
            : options with { LightmapAtlas = activeAtlas };

        var root = new Node3D { Name = "VmapWorld" };
        int blendPageSize = surfaceOptions.BlendAtlasPageSize > 0
            ? surfaceOptions.BlendAtlasPageSize
            : VmapBlendAtlas.DefaultPageSize;
        if (doc.BlendMaps.Count > 0 || _blendPages.Count > 0)
            UploadBlendAtlas(doc, blendPageSize);
        // A warpzone's opening and a camera's screen belong to their own inline model, so they are drawn apart from
        // the world: two can share a plane, and each has to know which entity it belongs to.
        SortedDictionary<int, VmapEntity> openings = Openings(doc, surfaceOptions);
        surfaceOptions = WithoutOpenings(doc, surfaceOptions, openings);
        IReadOnlyList<VmapSurface> surfaces;
        if (!string.IsNullOrEmpty(cacheDir) && activeAtlas is null)
        {
            string effectiveHash = string.IsNullOrEmpty(documentHash)
                ? VmapBuildCache.ComputeDocumentHash(doc)
                : documentHash;
            surfaces = VmapBuildCache.GetOrBuildSurfaces(doc, surfaceOptions, cacheDir, effectiveHash, out bool cacheHit);
            string mapLabel = string.IsNullOrEmpty(doc.Manifest.Name) ? "<unnamed>" : doc.Manifest.Name;
            VortexArena.Common.Diagnostics.Log.Info(
                $"[VmapBuildCache] '{mapLabel}' derived cache {(cacheHit ? "HIT" : "MISS (rebuilt & saved)")}: " +
                $"{surfaces.Count} surface(s)");
        }
        else
        {
            surfaces = VmapGeometryBuilder.BuildSurfaces(doc, surfaceOptions);
        }

        // Bucket every triangle into its spatial cell, keyed by cell then full material-stack key.
        var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>>();
        bool baked = EditorLightBake.Active;
        Func<VmapSurface, CellSurface> createCell = s =>
        {
            var cell = new CellSurface(s.Material, s.StackKey, s.ExtraLayers, s.BlendAtlasPage, s.LightmapAtlasPage);
            if (baked && s.LightmapAtlasPage < 0)
                cell.AlbedoAverage = AverageAlbedo(assets, s.Material);
            return cell;
        };
        Action<CellSurface, VmapSurface, int, int, int> addTriangle = baked
            ? static (cell, s, i0, i1, i2) =>
            {
                // Atlas-lit surfaces sample crisp per-face luxels via UV2 and skip vertex grid subdivision.
                if (cell.LightmapAtlasPage >= 0)
                    cell.AddTriangle(s, i0, i1, i2);
                else
                    cell.Uncut.Add((s, i0, i1, i2));
            }
            : static (cell, s, i0, i1, i2) => cell.AddTriangle(s, i0, i1, i2);

        // Warpzone windows and their pocket decor are pulled OUT of the cell meshes into their own addressable
        // nodes, exactly as MapLoader does — PortalRenderer finds them by node metadata and swaps a live
        // see-through render onto the window. Left in the merged cell mesh they are unaddressable, so the
        // warpzone draws its flat placeholder shader and the portal never appears.
        var portalRoot = new Node3D { Name = "Portals" };

        LiveCells.Clear();
        _liveCellNodes.Clear();
        _liveShadowNodes.Clear();
        _liveShadowRoot = null;
        _coveredVisible = true;
        _livePortalCellHashes.Clear();
        _liveLiquidSurfaceHashes.Clear();
        _liveLiquidBrushHash = ComputeLiquidBrushHash(doc);
        _liveOpeningPortalHash = ComputeOpeningPortalHash(doc, openings);
        _liveWorldRoot = root;
        CancelRecolor();

        bool repainted = DecorRuntimePolicy.ShouldRenderDecoration(doc);
        foreach (VmapSurface surface in surfaces)
        {
            if (repainted && MapInterpreter.IsPaintedMark(surface.Material))
                continue;
            if (IsPortalCameraShader(assets, surface.Material))
            {
                RecordPortalCells(surface);
                AppendPortalNodes(portalRoot, surface, assets, decor: false);
                continue;
            }
            if (IsWarpzoneDecorShader(assets, surface.Material))
            {
                RecordPortalCells(surface);
                AppendPortalNodes(portalRoot, surface, assets, decor: true);
                continue;
            }
            if (VmapLiquids.KindOf(assets, surface.Material) != LiquidKind.None)
                RecordPortalCells(surface, _liveLiquidSurfaceHashes);

            VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
        }

        foreach ((VmapSurface surface, bool portal, bool decor, int submodel, VmapEntity owner) in
                 OpeningSurfaces(doc, openings, surfaceOptions, assets))
        {
            if (!portal)
            {
                VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
                continue;
            }
            AppendPortalNodes(portalRoot, surface, assets, decor, submodel, owner);
        }

        // Cutting the triangles to the light grid is most of the work, and each cell only fills its own lists.
        if (baked)
        {
            CellSurface[] uncut = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.Uncut.Count > 0)];
            System.Threading.Tasks.Parallel.For(0, uncut.Length, i =>
            {
                CellSurface cell = uncut[i];
                foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                    AppendBakedTriangle(cell, s, i0, i1, i2);
                cell.Uncut = [];
                cell.ClearCutTable();
                cell.PrepareTangents();
            });
        }

        // ---- phong: blend the LIGHTING normals across adjacent faces -----------------------------------
        // q3map_shadeAngle. The mesh stays faceted — this only changes the normal the bake shades with, which
        // is what stops a curved run of brushes from lighting as a row of flat panels. Done before the bake
        // because every pass downstream (direct, dirt, bounce, deluxe) wants the smoothed normal.
        if (EditorLightBake.Active && PhongShading)
            SmoothShadingNormals(cells, assets);

        // ---- bake the vertex lighting ACROSS CORES -----------------------------------------------------
        // Every vertex is independent and the light/occluder indices are read-only, so this is the one place
        // in the build that parallelises perfectly — and it is where the shadow rays are spent.
        // Atlas-lit cells already hold precomputed luxel textures and skip vertex baking.
        EditorWorldMegaBatch.Plan? megaPlan = null;
        if (lit && (baked || activeAtlas is not null))
            megaPlan = BuildEditorMegaBatchPlan(cells, assets, atlasMode: activeAtlas is not null);

        if (EditorLightBake.Active)
        {
            var bakeCells = new List<CellSurface>();
            foreach (Dictionary<string, CellSurface> byMat in cells.Values)
            foreach (CellSurface cs in byMat.Values)
                if (cs.LightmapAtlasPage < 0)
                    bakeCells.Add(cs);

            if (bakeCells.Count > 0)
            {
                bool wasResampled = EditorLightBake.Resampling || EditorLightBake.Deferred;
                EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());

                // Radiosity's shoot/gather, once: what the direct pass RECEIVED becomes virtual emitters, and a
                // second pass adds their glow. This is what keeps traced shadows from being pitch black.
                if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                    EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());

                // Retain the finished light in world space so the next EDIT can resample it instead of paying
                // for a bake. Only a real bake refills this — a resampled build must not overwrite its own source.
                if (!wasResampled)
                {
                    int totalVerts = 0;
                    foreach (CellSurface cs in bakeCells)
                        totalVerts += cs.Positions.Count;
                    EditorLightBake.CacheBeginBatch(totalVerts);
                    foreach (CellSurface cs in bakeCells)
                        for (int i = 0; i < cs.Positions.Count; i++)
                            EditorLightBake.CacheStore(Coords.ToQuake(cs.Positions[i]), cs.Colors[i]);
                    EditorLightBake.CacheCommitBatch();
                }
            }
        }

        if (megaPlan is not null)
            FoldCellsWithMegaBatch(cells, megaPlan, retainPerVertexAlbedo: EditorLightBake.Active && EditorLightBake.Deferred);
        _liveMegaPlan = megaPlan;

        if (EditorLightBake.Active && EditorLightBake.Deferred)
        {
            var deferredCells = new List<CellSurface>();
            foreach (Dictionary<string, CellSurface> byMat in cells.Values)
            foreach (CellSurface cs in byMat.Values)
                if (cs.LightmapAtlasPage < 0)
                    deferredCells.Add(cs);
            if (deferredCells.Count > 0)
                EditorLightBake.CaptureLater(set => { foreach (CellSurface cs in deferredCells) cs.Capture(set); });
        }

        // Deterministic node order so two builds of the same document produce an identical tree.
        foreach ((int X, int Y, int Z) key in cells.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z))
            BuildAndAttachCellNode(root, key, cells[key], assets, lit, LiveCells, _liveCellNodes);
        RebuildShadowBlocks(root, lit, _liveCellNodes, _liveShadowNodes, ref _liveShadowRoot);

        if (portalRoot.GetChildCount() > 0)
            root.AddChild(portalRoot);
        else
            portalRoot.QueueFree();

        if (VmapLiquids.Volumes(doc, assets, surfaces, out _) is { } liquids)
            root.AddChild(liquids);

        if (bakedCache is not null && bakedCache.TryGetBlob(VmapBakedCache.OccludersBlob, out byte[]? occluderBlob))
            TryAttachBakedOccluder(root, occluderBlob, doc.Manifest.Name);

        return root;
    }

    /// <summary>
    /// One mesh per brush entity that has a pose of its own (doors, lifts, glass), in map coordinates like the
    /// compiled inline models. Call after <see cref="BuildMap"/>, which sets up the lighting and atlas pages
    /// these materials use, and leave the same entities out of the map itself.
    /// </summary>
    /// <remarks>No face is culled: whatever hides a door's edge today is elsewhere once the door has moved.</remarks>
    public static IEnumerable<(int Submodel, ArrayMesh Mesh)> BuildSubmodels(VmapDocument doc, AssetSystem assets,
        IReadOnlySet<int> submodels, VmapSurfaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(submodels);
        ArgumentNullException.ThrowIfNull(options);

        foreach ((int submodel, VmapDocument part) in VmapSubmodels.Extract(doc, submodels))
        {
            var byStack = new Dictionary<string, CellSurface>(StringComparer.OrdinalIgnoreCase);
            foreach (VmapSurface surface in VmapGeometryBuilder.BuildSurfaces(part, options with
                { HiddenSubmodels = null, HiddenPatches = null, CullOccludedFaces = false }))
            {
                var cell = new CellSurface(surface.Material, surface.StackKey, surface.ExtraLayers,
                    surface.BlendAtlasPage, surface.LightmapAtlasPage);
                if (EditorLightBake.Active && surface.LightmapAtlasPage < 0)
                    cell.AlbedoAverage = AverageAlbedo(assets, surface.Material);
                for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
                    cell.AddTriangle(surface, surface.Indices[i], surface.Indices[i + 1], surface.Indices[i + 2]);
                if (cell.Indices.Count == 0)
                    continue;
                if (EditorLightBake.Active && cell.LightmapAtlasPage < 0)
                    cell.BakeColors();
                byStack[surface.StackKey] = cell;
            }

            var mesh = new ArrayMesh();
            foreach (string key in byStack.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                CellSurface cell = byStack[key];
                cell.Pack(mesh);
                mesh.SurfaceSetMaterial(mesh.GetSurfaceCount() - 1, LayeredMaterial(assets, cell.Material,
                    cell.ExtraLayers, cell.StackKey, cell.BlendAtlasPage, cell.LightmapAtlasPage));
            }
            if (mesh.GetSurfaceCount() > 0)
                yield return (submodel, mesh);
        }
    }

    private static void TryAttachBakedOccluder(Node3D root, byte[] occluderBlob, string mapName)
    {
        if (!VmapBuildCache.TryDecodeOccluderBlob(occluderBlob, out NVec3[] quakeVerts, out int[] indices))
        {
            VortexArena.Common.Diagnostics.Log.Warn(
                $"[VmapMapBuilder] '{mapName}' baked occluder blob is corrupt — running without occlusion culling.");
            return;
        }

        var godotVerts = new Vector3[quakeVerts.Length];
        for (int i = 0; i < quakeVerts.Length; i++)
            godotVerts[i] = Coords.ToGodot(quakeVerts[i]);

        var occluder = new ArrayOccluder3D();
        occluder.SetArrays(godotVerts, indices);
        root.AddChild(new OccluderInstance3D
        {
            Name = BakedOccluderNodeName,
            Occluder = occluder,
        });
        VortexArena.Common.Diagnostics.Log.Info(
            $"[VmapMapBuilder] '{mapName}' attached baked occluder ({godotVerts.Length} verts / {indices.Length / 3} tris)");
    }

    /// <summary>
    /// Incrementally replace ONLY the spatial cell <see cref="MeshInstance3D"/> nodes listed in
    /// <paramref name="dirtyCells"/> on an existing <paramref name="worldRoot"/> built by <see cref="BuildMap"/>
    /// (backlog P7).
    ///
    /// Keeps <see cref="LiveCells"/> and cell-node tracking in sync so post-bake recolouring remains valid.
    /// Returns <c>false</c> (leaving <paramref name="worldRoot"/> untouched) whenever a portal/warpzone surface
    /// or a changed blend-atlas layout is encountered so the caller can fall back cleanly to <see cref="BuildMap"/>.
    /// </summary>
    public static bool RebuildDirtyCells(
        Node3D worldRoot,
        VmapDocument doc,
        AssetSystem assets,
        IReadOnlySet<(int X, int Y, int Z)> dirtyCells,
        VmapSurfaceOptions? options = null,
        bool lit = false)
    {
        ArgumentNullException.ThrowIfNull(worldRoot);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(dirtyCells);

        if (!GodotObject.IsInstanceValid(worldRoot)
            || !ReferenceEquals(worldRoot, _liveWorldRoot)
            || _activeLightmapAtlas is not null
            || dirtyCells.Count == 0)
            return false;

        options ??= new VmapSurfaceOptions { CullOccludedFaces = true };
        int blendPageSize = options.BlendAtlasPageSize > 0
            ? options.BlendAtlasPageSize
            : VmapBlendAtlas.DefaultPageSize;

        // If blend-atlas layout, page count, or GPU page textures changed, UV2s across untouched cells may
        // have moved — fall back safely to a full BuildMap.
        if (!IsBlendAtlasCompatible(doc, blendPageSize))
            return false;

        // If any liquid-contents brush or warpzone/camera opening changed anywhere in the document, rebuild the whole
        // world so VmapLiquids volumes and addressable PortalNodes stay in sync. Otherwise allow dirty-cell
        // incremental rebuilds even in cells that happen to contain an untouched warpzone opening or liquid pool.
        if (ComputeLiquidBrushHash(doc) != _liveLiquidBrushHash)
            return false;
        SortedDictionary<int, VmapEntity> openings = Openings(doc, options);
        if (ComputeOpeningPortalHash(doc, openings) != _liveOpeningPortalHash)
            return false;
        VmapSurfaceOptions worldOptions = WithoutOpenings(doc, options, openings);

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfacesForCells(
            doc, worldOptions, dirtyCells, CellSize);

        // Verify that portal/warpzone and liquid surfaces inside dirtyCells are unchanged (allowing ordinary brush
        // edits inside a cell that happens to contain an untouched portal or water/lava pool without a full rebuild).
        Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>? newPortalHashes = null;
        Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>? newLiquidHashes = null;
        bool[]? isPortalSurf = null;
        for (int i = 0; i < surfaces.Count; i++)
        {
            string mat = surfaces[i].Material;
            if (IsPortalCameraShader(assets, mat) || IsWarpzoneDecorShader(assets, mat))
            {
                isPortalSurf ??= new bool[surfaces.Count];
                isPortalSurf[i] = true;
                newPortalHashes ??= new Dictionary<(int X, int Y, int Z), (int, ulong)>();
                RecordPortalCells(surfaces[i], newPortalHashes);
            }
            if (VmapLiquids.KindOf(assets, mat) != LiquidKind.None)
            {
                newLiquidHashes ??= new Dictionary<(int X, int Y, int Z), (int, ulong)>();
                RecordPortalCells(surfaces[i], newLiquidHashes);
            }
        }
        if (newPortalHashes is not null || _livePortalCellHashes.Count > 0)
        {
            foreach ((int X, int Y, int Z) cell in dirtyCells)
            {
                _livePortalCellHashes.TryGetValue(cell, out var oldVal);
                (int TriCount, ulong HashSum) newVal = default;
                if (newPortalHashes is not null)
                    newPortalHashes.TryGetValue(cell, out newVal);
                if (oldVal != newVal)
                    return false;
            }
        }
        if (newLiquidHashes is not null || _liveLiquidSurfaceHashes.Count > 0)
        {
            foreach ((int X, int Y, int Z) cell in dirtyCells)
            {
                _liveLiquidSurfaceHashes.TryGetValue(cell, out var oldVal);
                (int TriCount, ulong HashSum) newVal = default;
                if (newLiquidHashes is not null)
                    newLiquidHashes.TryGetValue(cell, out newVal);
                if (oldVal != newVal)
                    return false;
            }
        }

        Lit = lit;

        var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>>();
        bool baked = EditorLightBake.Active;
        Func<VmapSurface, CellSurface> createCell = s =>
        {
            var cell = new CellSurface(s.Material, s.StackKey, s.ExtraLayers, s.BlendAtlasPage);
            if (baked)
                cell.AlbedoAverage = AverageAlbedo(assets, s.Material);
            return cell;
        };
        Action<CellSurface, VmapSurface, int, int, int> addTriangle = baked
            ? static (cell, s, i0, i1, i2) => cell.Uncut.Add((s, i0, i1, i2))
            : static (cell, s, i0, i1, i2) => cell.AddTriangle(s, i0, i1, i2);

        bool repainted = DecorRuntimePolicy.ShouldRenderDecoration(doc);
        for (int i = 0; i < surfaces.Count; i++)
        {
            if (isPortalSurf is not null && isPortalSurf[i])
                continue;
            if (!repainted || !MapInterpreter.IsPaintedMark(surfaces[i].Material))
                VmapGeometryBuilder.BucketSurfaceTriangles(cells, surfaces[i], CellSize, createCell, addTriangle);
        }
        // Keep any non-portal solid faces of untouched warpzone/camera openings that fall inside dirtyCells,
        // using the exact same predicate as full builds (VmapMapBuilder.Build / Background).
        foreach ((VmapSurface surface, bool portal, bool _, int _, VmapEntity _) in
                 OpeningSurfaces(doc, openings, worldOptions, assets))
        {
            if (!portal)
                VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
        }

        if (baked)
        {
            CellSurface[] uncut = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.Uncut.Count > 0)];
            if (uncut.Length > 0)
            {
                System.Threading.Tasks.Parallel.For(0, uncut.Length, i =>
                {
                    CellSurface cell = uncut[i];
                    foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                        AppendBakedTriangle(cell, s, i0, i1, i2);
                    cell.Uncut = [];
                    cell.ClearCutTable();
                    cell.PrepareTangents();
                });
            }
        }

        if (baked && PhongShading && cells.Count > 0)
            SmoothShadingNormals(cells, assets);

        int? sampledBakeGen = null;
        if (baked && cells.Count > 0)
        {
            var bakeCells = new List<CellSurface>();
            foreach (Dictionary<string, CellSurface> byMat in cells.Values)
                bakeCells.AddRange(byMat.Values);
            if (bakeCells.Count > 0)
            {
                sampledBakeGen = EditorLightBake.CacheGeneration;
                EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());
                if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                    EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());
            }
        }

        if (lit && baked && _liveMegaPlan is not null && !_liveMegaPlan.AtlasMode)
            FoldCellsWithMegaBatch(cells, _liveMegaPlan, retainPerVertexAlbedo: false);

        // Detach old VmapCell_X_Y_Z nodes BEFORE adding replacements so Godot keeps the exact canonical node names
        // (QueueFree alone defers detachment until end-of-frame and would auto-rename the replacement).
        foreach ((int X, int Y, int Z) key in dirtyCells)
        {
            if (_liveCellNodes.Remove(key, out var old) && GodotObject.IsInstanceValid(old.Node))
            {
                worldRoot.RemoveChild(old.Node);
                old.Node.QueueFree();
            }
        }

        int doneBeforeSwap = RecolorRemaining > 0 ? Math.Max(0, LiveCells.Count - RecolorRemaining) : 0;
        bool preserveActiveCellProgress = RecolorRemaining > 0
            && doneBeforeSwap < LiveCells.Count
            && !dirtyCells.Contains(LiveCells[doneBeforeSwap].Key);
        int removedBeforeCursor = 0;
        if (RecolorRemaining > 0)
        {
            for (int i = 0; i < doneBeforeSwap && i < LiveCells.Count; i++)
                if (dirtyCells.Contains(LiveCells[i].Key))
                    removedBeforeCursor++;
        }

        LiveCells.RemoveAll(entry => dirtyCells.Contains(entry.Key));

        int beforeAdded = LiveCells.Count;
        int? prevUploadGen = _uploadSampledBakeGen;
        _uploadSampledBakeGen = sampledBakeGen;
        try
        {
            // Attach fresh cell nodes ONLY for occupied dirty cells, keeping deterministic order.
            foreach ((int X, int Y, int Z) key in cells.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z))
            {
                if (!dirtyCells.Contains(key))
                    continue;
                BuildAndAttachCellNode(worldRoot, key, cells[key], assets, lit, LiveCells, _liveCellNodes);
            }
            RebuildDirtyShadowBlocks(worldRoot, dirtyCells, lit);
        }
        finally
        {
            _uploadSampledBakeGen = prevUploadGen;
        }
        int addedCount = LiveCells.Count - beforeAdded;

        // Preserve recolor progress across dirty-cell swaps without restarting already-recolored cells
        // or discarding partial slice progress on an untouched in-flight cell.
        if (RecolorRemaining > 0)
            AdjustRecolorAfterDirtySwap(doneBeforeSwap - removedBeforeCursor, preserveActiveCellProgress);
        else if (sampledBakeGen is int sg
            && EditorLightBake.CacheReady && EditorLightBake.CacheGeneration != sg && addedCount > 0)
        {
            if (!EditorLightBake.BakeFinished)
                BeginRecolorTail(addedCount);
        }
        else if (addedCount > 0)
            ReleaseIdleTangents(LiveCells, LiveCells.Count - addedCount);

        return true;
    }

    /// <summary>Drop live cell-node references when leaving the editor world without freeing cached materials.</summary>
    public static void ClearLiveWorld()
    {
        _liveWorldRoot = null;
        _liveShadowRoot = null;
        _liveCellNodes.Clear();
        _liveShadowNodes.Clear();
        _livePortalCellHashes.Clear();
        _liveLiquidSurfaceHashes.Clear();
        _liveLiquidBrushHash = default;
        _liveOpeningPortalHash = default;
        _liveMegaPlan = null;
        LiveCells.Clear();
        VmapEntityLinks.ClearCache();
        CancelRecolor();
        UnbakedAmbientFallback = false;
        UnbakedAmbientFloor = DefaultUnbakedAmbientFloor;
    }

    private static EditorWorldMegaBatch.Plan? _liveMegaPlan;

    private static EditorWorldMegaBatch.Plan? BuildEditorMegaBatchPlan(
        IEnumerable<Dictionary<string, CellSurface>> cellMaps, AssetSystem assets, bool atlasMode = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Dictionary<string, CellSurface> byStack in cellMaps)
        foreach (CellSurface cs in byStack.Values)
        {
            if (cs.Indices.Count == 0 || cs.ExtraLayers.Count > 0 || cs.BlendAtlasPage >= 0)
                continue;
            // Liquid surfaces must render through VmapLiquids.Material (transparent waves/refraction), never mega-batched.
            if (VmapLiquids.KindOf(assets, cs.Material) != LiquidKind.None)
                continue;
            if (atlasMode)
            {
                if (HasUploadedLightmapPage(cs.LightmapAtlasPage))
                    names.Add(cs.Material);
            }
            else if (cs.LightmapAtlasPage < 0)
            {
                names.Add(cs.Material);
            }
        }
        if (names.Count < 2)
            return null;

        bool checkOverlay = Lit && (_enhancedLighting || !_mapLighting);
        return EditorWorldMegaBatch.TryBuildPlan(
            assets,
            names,
            (a, n) => checkOverlay && UnlitOverlay(a, n) is not null,
            SurfaceEmit,
            atlasMode: atlasMode);
    }

    private static EditorWorldMegaBatch.Plan? BuildEditorMegaBatchPlan(
        Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>> cells, AssetSystem assets, bool atlasMode = false)
        => BuildEditorMegaBatchPlan(cells.Values, assets, atlasMode);

    private static void FoldCellWithMegaBatch(
        Dictionary<string, CellSurface> byStack,
        EditorWorldMegaBatch.Plan plan,
        bool retainPerVertexAlbedo)
    {
        List<(string Key, CellSurface Src, EditorWorldMegaBatch.Slot Slot)>? moves = null;
        foreach (var kv in byStack)
        {
            CellSurface src = kv.Value;
            if (src.Indices.Count == 0 || src.ExtraLayers.Count > 0 || src.BlendAtlasPage >= 0)
                continue;
            if (plan.AtlasMode)
            {
                if (!HasUploadedLightmapPage(src.LightmapAtlasPage))
                    continue;
            }
            else if (src.LightmapAtlasPage >= 0)
            {
                continue;
            }
            if (plan.Slots.TryGetValue(src.Material, out EditorWorldMegaBatch.Slot slot))
                (moves ??= new()).Add((kv.Key, src, slot));
        }
        if (moves is null)
            return;

        // Deterministic merge order inside each mega bucket.
        moves.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));

        for (int i = 0; i < moves.Count; i++)
        {
            (string oldKey, CellSurface src, EditorWorldMegaBatch.Slot slot) = moves[i];
            byStack.Remove(oldKey);
            int lmPage = plan.AtlasMode ? src.LightmapAtlasPage : -1;
            string megaKey = plan.AtlasMode
                ? $"{EditorWorldMegaBatch.KeyPrefix}{slot.BucketId}:{lmPage}"
                : EditorWorldMegaBatch.KeyPrefix + slot.BucketId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!byStack.TryGetValue(megaKey, out CellSurface? dst))
            {
                ShaderMaterial bucketMat;
                if (plan.AtlasMode)
                {
                    Texture2D? deluxeTex = lmPage < _deluxemapPages.Count
                        && GodotObject.IsInstanceValid(_deluxemapPages[lmPage])
                        ? _deluxemapPages[lmPage] : null;
                    bucketMat = plan.GetAtlasMaterial(
                        slot.BucketId, lmPage, _lightmapPages[lmPage], deluxeTex,
                        _mapLighting, _lightmapAtlasEncodeRange);
                }
                else
                {
                    bucketMat = plan.BucketMaterials[slot.BucketId];
                }
                dst = new CellSurface(megaKey, megaKey, Array.Empty<VmapFaceLayer>(), lightmapAtlasPage: lmPage)
                {
                    MegaBucketMaterial = bucketMat,
                    MegaCustom1 = new List<float>(src.Positions.Count * 4),
                    MegaAlphaCutoffs = new List<float>(src.Positions.Count),
                    MegaTangents = new List<float>(src.Positions.Count * 4),
                };
                if (retainPerVertexAlbedo && !plan.AtlasMode)
                    dst.PerVertexAlbedos = new List<Color>(src.Positions.Count);
                byStack[megaKey] = dst;
            }
            dst.AppendFromForMegaBatch(src, slot, retainPerVertexAlbedo && !plan.AtlasMode);
        }
    }

    private static void FoldCellsWithMegaBatch(
        Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>> cells,
        EditorWorldMegaBatch.Plan plan,
        bool retainPerVertexAlbedo)
    {
        foreach (Dictionary<string, CellSurface> byStack in cells.Values)
            FoldCellWithMegaBatch(byStack, plan, retainPerVertexAlbedo);
    }

    private static void BuildAndAttachCellNode(
        Node3D root,
        (int X, int Y, int Z) key,
        Dictionary<string, CellSurface> byStack,
        AssetSystem assets,
        bool lit,
        List<((int X, int Y, int Z) Key, CellPart Part)> liveCells,
        Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)> liveCellNodes)
    {
        // Every material would throw its shadow in a draw of its own, in each cascade of the sun and each side of
        // a lamp. Those that hide what lies behind them all throw the same one, so a single bare mesh does it.
        var solid = new CellPart();
        var pierced = new CellPart();
        // What reads the picture behind it is kept to itself: the engine copies the whole screen for as long as
        // one such mesh is in view, which must not be for the sake of a window beside a pool.
        var liquid = new CellPart();

        foreach (string stackKey in byStack.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            CellSurface cell = byStack[stackKey];
            if (cell.Indices.Count == 0)
                continue;
            Material material = cell.MegaBucketMaterial ?? LayeredMaterial(
                assets, cell.Material, cell.ExtraLayers, cell.StackKey, cell.BlendAtlasPage, cell.LightmapAtlasPage);
            bool plain = ThrowsWholeShadow(material);
            CellPart part = plain ? solid : ReadsScreen(material) ? liquid : pierced;
            part.Cells.Add(cell);
            part.Materials.Add(material);
        }
        if (solid.Cells.Count + pierced.Cells.Count + liquid.Cells.Count == 0)
            return;

        string at = $"{key.X}_{key.Y}_{key.Z}";
        var node = new Node3D { Name = $"VmapCell_{at}" };
        // DOUBLE-SIDED shadows, though the materials are cull_back. The occlusion-culled world keeps
        // only the visible skin, so a roof exists solely as its interior ceiling face — which, seen
        // from the sun outside the map, is a backface. A one-sided shadow pass skips it and the sun
        // pours straight through the roof, while walls whose exterior faces happened to survive DO
        // block: exactly the "wrong geometry casts the shadow" symptom. Double-sided casting makes
        // every kept face a blocker from both sides.
        solid.Draw(node, "VmapSolid", GeometryInstance3D.ShadowCastingSetting.Off);
        pierced.Draw(node, "VmapPierced", GeometryInstance3D.ShadowCastingSetting.DoubleSided);
        liquid.Draw(node, "VmapLiquid", GeometryInstance3D.ShadowCastingSetting.Off);
        // Only trim lists when retained in LiveCells (lit mode) and not already trimmed on a background worker:
        // TrimExcess() allocates exact-sized copies of every vertex list, so skipping it on unlit/discarded
        // cells and pre-trimmed worker cells avoids multi-megabyte main-thread GC churn.
        if (lit)
        {
            foreach (CellSurface cell in byStack.Values)
                if (!cell.IsTrimmed)
                    cell.Trim();
        }

        // Retained for the post-bake recolour (see LiveCells): the same vertices, relit in place.
        if (lit)
            foreach (CellPart part in (ReadOnlySpan<CellPart>)[solid, pierced, liquid])
                if (part.Cells.Count > 0)
                    liveCells.Add((key, part));

        root.AddChild(node);
        liveCellNodes[key] = (node, [solid, pierced, liquid]);
    }

    private static StandardMaterial3D? _shadowMaterial;
    private static readonly Dictionary<ulong, bool> ShadowKinds = new();

    /// <summary>Whether a surface of this material keeps out all light: it has no holes, is not see-through and is
    /// drawn where its vertices are.</summary>
    private static bool ThrowsWholeShadow(Material material)
    {
        if (material is BaseMaterial3D standard)
            return standard.Transparency == BaseMaterial3D.TransparencyEnum.Disabled
                && standard.BlendMode == BaseMaterial3D.BlendModeEnum.Mix && !standard.Grow
                && standard.BillboardMode == BaseMaterial3D.BillboardModeEnum.Disabled;
        if (material is not ShaderMaterial { Shader: { } shader })
            return false;
        ulong id = shader.GetInstanceId();
        if (!ShadowKinds.TryGetValue(id, out bool whole))
            ShadowKinds[id] = whole = !PiercedShader().IsMatch(shader.Code);
        return whole;
    }

    /// <summary>Whether a surface of this material is drawn from a copy of what is behind it.</summary>
    private static bool ReadsScreen(Material material)
        => material is ShaderMaterial { Shader: { } shader }
            && shader.Code.Contains("hint_screen_texture", StringComparison.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\bALPHA|\bdiscard\b|\bblend_(add|sub|mul|premul_alpha)\b|\bdepth_draw_never\b|\bshadows_disabled\b|\b(VERTEX|POSITION|MODELVIEW_MATRIX)(\.\w+)?\s*[-+*/]?=[^=]")]
    private static partial System.Text.RegularExpressions.Regex PiercedShader();

    /// <summary>The surfaces of a cell that throw their shadow in the same way, and the nodes that draw them.</summary>
    private sealed class CellPart
    {
        public readonly List<CellSurface> Cells = new();
        public readonly List<Material> Materials = new();
        private MeshInstance3D? _shown, _covered;
        private IReadOnlySet<(int BrushId, int FaceIndex)>? _faces;

        public bool IsValid => _shown is not null && GodotObject.IsInstanceValid(_shown);

        public void Draw(Node3D cell, string name, GeometryInstance3D.ShadowCastingSetting shadow)
        {
            if (Cells.Count == 0)
                return;
            _shown = new MeshInstance3D
            {
                Name = name,
                // SDFGI only sees geometry that opts in. Static is right even though the map is being edited:
                // it describes how the surface participates in GI, and a rebuild re-registers it anyway.
                GIMode = GeometryInstance3D.GIModeEnum.Static,
                CastShadow = shadow,
                // Baked geometry sits on its own layer so real-time lights can skip it — its light is already
                // in the vertex colours, and receiving the same sun again would double it.
                Layers = Lit ? EditorLighting.WorldLayerMask : 1u,
            };
            Fill(_shown, static (_, _) => true);
            cell.AddChild(_shown);
        }

        /// <summary>Move the faces in <paramref name="faces"/> to a mesh of their own, which can be hidden.</summary>
        public void Cover(IReadOnlySet<(int BrushId, int FaceIndex)> faces, bool visible)
        {
            if (_shown is null || !GodotObject.IsInstanceValid(_shown))
                return;
            _covered?.QueueFree();
            _covered = null;
            bool covers = faces.Count > 0 && Cells.Exists(c => c.Sources.Exists(s => faces.Contains((s.BrushId, s.FaceIndex))));
            if (!covers && _faces is null)
                return;
            _faces = covers ? faces : null;
            if (covers)
            {
                _covered = new MeshInstance3D
                {
                    Name = "VmapCovered",
                    GIMode = _shown.GIMode,
                    CastShadow = _shown.CastShadow,
                    Layers = _shown.Layers,
                };
                _shown.GetParent().AddChild(_covered);
                ShowCovered(visible);
            }
            Repack();
        }

        /// <summary>Upload the vertices again, after their colours have changed.</summary>
        public void Repack()
        {
            if (_shown is null || !GodotObject.IsInstanceValid(_shown))
                return;
            bool Under(CellSurface cell, int vertex) => _faces?.Contains(cell.SourceOf(vertex)) == true;
            if (_covered is not null && GodotObject.IsInstanceValid(_covered))
                Fill(_covered, Under);
            Fill(_shown, (cell, vertex) => !Under(cell, vertex));
        }

        public void ShowCovered(bool visible)
        {
            if (_covered is null || !GodotObject.IsInstanceValid(_covered) || _shown is null)
                return;
            // What stops light goes on doing so while it is out of sight.
            bool throws = _shown.CastShadow != GeometryInstance3D.ShadowCastingSetting.Off;
            _covered.Visible = visible || throws;
            _covered.CastShadow = visible || !throws ? _shown.CastShadow : GeometryInstance3D.ShadowCastingSetting.ShadowsOnly;
        }

        private void Fill(MeshInstance3D node, Func<CellSurface, int, bool> wanted)
        {
            var mesh = new ArrayMesh();
            var used = new List<Material>(Cells.Count);
            for (int i = 0; i < Cells.Count; i++)
            {
                CellSurface cell = Cells[i];
                List<int> kept = cell.Indices;
                for (int t = 0; t < cell.Indices.Count; t += 3)
                {
                    bool keep = wanted(cell, cell.Indices[t]);
                    if (!keep && ReferenceEquals(kept, cell.Indices))
                        kept = cell.Indices.GetRange(0, t);
                    else if (keep && !ReferenceEquals(kept, cell.Indices))
                        kept.AddRange(cell.Indices.GetRange(t, 3));
                }
                if (kept.Count == 0)
                    continue;
                cell.Pack(mesh, kept);
                used.Add(Materials[i]);
            }
            node.Mesh = mesh;
            for (int i = 0; i < used.Count; i++)
                node.SetSurfaceOverrideMaterial(i, used[i]);
        }
    }

    /// <summary>
    /// Say which faces of the world on screen lie wholly behind a decoration skin. They are kept apart and drawn
    /// only while <paramref name="visible"/>, and go on throwing their shadow. An empty set undoes this. A cell that
    /// is rebuilt after an edit draws all of its faces until this is called again: its skins are out of date too.
    /// </summary>
    public static void CoverFaces(IReadOnlySet<(int BrushId, int FaceIndex)> faces, bool visible)
    {
        ArgumentNullException.ThrowIfNull(faces);
        _coveredVisible = visible;
        foreach ((_, CellPart[] parts) in _liveCellNodes.Values)
            foreach (CellPart part in parts)
                part.Cover(faces, visible);
    }

    /// <summary>Draw or hide the faces named by <see cref="CoverFaces"/>, for a look at the map as it was.</summary>
    public static void ShowCoveredFaces(bool visible)
    {
        if (_coveredVisible == visible)
            return;
        _coveredVisible = visible;
        foreach ((_, CellPart[] parts) in _liveCellNodes.Values)
            foreach (CellPart part in parts)
                part.ShowCovered(visible);
    }

    private static bool _coveredVisible = true;

    private static bool IsBlendAtlasCompatible(VmapDocument doc, int blendPageSize)
    {
        if (doc.BlendMaps.Count == 0)
            return (_blendAtlas is null || _blendAtlas.IsEmpty) && _blendPages.Count == 0;

        if (_blendAtlas is null
            || _blendAtlas.IsEmpty
            || _blendAtlas.PageSize != blendPageSize
            || _blendPages.Count != _blendAtlas.PageCount
            || !_blendAtlas.MatchesDocumentLayout(doc))
            return false;

        for (int p = 0; p < _blendPages.Count; p++)
        {
            ImageTexture tex = _blendPages[p];
            if (!GodotObject.IsInstanceValid(tex)
                || tex.GetWidth() != blendPageSize
                || tex.GetHeight() != blendPageSize)
                return false;
        }
        return true;
    }

    private static ulong MixExactFloat(ulong h, float f)
    {
        // Normalize -0.0f to +0.0f so equivalent IEEE-754 zero bits produce identical hashes without rounding.
        int bits = f == 0f ? 0 : BitConverter.SingleToInt32Bits(f);
        return (h ^ (uint)bits) * 1099511628211UL;
    }

    private static ulong HashFaceExact(ulong h, VmapFace face)
    {
        h = MixExactFloat(MixExactFloat(MixExactFloat(MixExactFloat(
            h, face.Plane.Normal.X), face.Plane.Normal.Y), face.Plane.Normal.Z), face.Plane.Dist);
        h = (h ^ (uint)face.SurfaceFlags) * 1099511628211UL;
        h = (h ^ (uint)face.ContentFlags) * 1099511628211UL;
        h = (h ^ (uint)face.BlendMapId) * 1099511628211UL;
        h = (h ^ (uint)face.Layers.Count) * 1099511628211UL;
        for (int l = 0; l < face.Layers.Count; l++)
        {
            VmapFaceLayer layer = face.Layers[l];
            h = (h ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(layer.Material ?? string.Empty)) * 1099511628211UL;
            h = (h ^ (uint)(int)layer.Blend) * 1099511628211UL;
            h = (h ^ (uint)layer.WeightChannel) * 1099511628211UL;
            VmapTexProjection pr = layer.Projection;
            h = MixExactFloat(MixExactFloat(MixExactFloat(h, pr.AxisU.X), pr.AxisU.Y), pr.AxisU.Z);
            h = MixExactFloat(MixExactFloat(MixExactFloat(h, pr.AxisV.X), pr.AxisV.Y), pr.AxisV.Z);
            h = MixExactFloat(MixExactFloat(h, pr.OffsetU), pr.OffsetV);
        }
        return h;
    }

    private static ulong HashPatchExact(ulong h, VmapPatch p)
    {
        h = (h ^ (uint)p.Id) * 1099511628211UL;
        h = (h ^ (uint)p.Width) * 1099511628211UL;
        h = (h ^ (uint)p.Height) * 1099511628211UL;
        h = (h ^ (uint)p.SurfaceFlags) * 1099511628211UL;
        h = (h ^ (uint)p.ContentFlags) * 1099511628211UL;
        h = (h ^ (uint)p.GroupId) * 1099511628211UL;
        h = (h ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(p.Material ?? string.Empty)) * 1099511628211UL;
        h = (h ^ (uint)p.Controls.Count) * 1099511628211UL;
        for (int c = 0; c < p.Controls.Count; c++)
            h = MixExactFloat(MixExactFloat(MixExactFloat(h, p.Controls[c].X), p.Controls[c].Y), p.Controls[c].Z);
        h = (h ^ (uint)p.ControlUvs.Count) * 1099511628211UL;
        for (int c = 0; c < p.ControlUvs.Count; c++)
            h = MixExactFloat(MixExactFloat(h, p.ControlUvs[c].X), p.ControlUvs[c].Y);
        return h;
    }

    private static ulong HashMeshExact(ulong h, VmapMesh m)
    {
        h = (h ^ (uint)m.Id) * 1099511628211UL;
        h = (h ^ (uint)m.SubmodelIndex) * 1099511628211UL;
        h = (h ^ (uint)m.SurfaceFlags) * 1099511628211UL;
        h = (h ^ (uint)m.ContentFlags) * 1099511628211UL;
        h = (h ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(m.Material ?? string.Empty)) * 1099511628211UL;
        h = (h ^ (uint)m.Positions.Count) * 1099511628211UL;
        for (int i = 0; i < m.Positions.Count; i++)
            h = MixExactFloat(MixExactFloat(MixExactFloat(h, m.Positions[i].X), m.Positions[i].Y), m.Positions[i].Z);
        h = (h ^ (uint)m.Normals.Count) * 1099511628211UL;
        for (int i = 0; i < m.Normals.Count; i++)
            h = MixExactFloat(MixExactFloat(MixExactFloat(h, m.Normals[i].X), m.Normals[i].Y), m.Normals[i].Z);
        h = (h ^ (uint)m.Uvs.Count) * 1099511628211UL;
        for (int i = 0; i < m.Uvs.Count; i++)
            h = MixExactFloat(MixExactFloat(h, m.Uvs[i].X), m.Uvs[i].Y);
        h = (h ^ (uint)m.Indices.Count) * 1099511628211UL;
        for (int i = 0; i < m.Indices.Count; i++)
            h = (h ^ (uint)m.Indices[i]) * 1099511628211UL;
        return h;
    }

    /// <summary>Exact order-independent hash of all liquid-contents brushes, patches, and meshes in
    /// <paramref name="doc"/> (~0.08 ms even on 75k-brush maps because non-liquid brushes skip on one integer mask check).</summary>
    private static (int Count, ulong HashSum) ComputeLiquidBrushHash(VmapDocument doc)
    {
        int count = 0;
        ulong sum = 0UL;
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (LiquidPool.KindOf(b.ContentFlags) == LiquidKind.None)
                continue;
            ulong bh = (14695981039346656037UL ^ (uint)b.ContentFlags) * 1099511628211UL;
            bh = (bh ^ (uint)b.SubmodelIndex) * 1099511628211UL;
            bh = (bh ^ (uint)b.Faces.Count) * 1099511628211UL;
            for (int f = 0; f < b.Faces.Count; f++)
                bh = HashFaceExact(bh, b.Faces[f]);
            count++;
            sum = unchecked(sum + bh);
        }
        for (int i = 0; i < doc.Patches.Count; i++)
        {
            VmapPatch p = doc.Patches[i];
            if (LiquidPool.KindOf(p.ContentFlags) == LiquidKind.None)
                continue;
            count++;
            sum = unchecked(sum + HashPatchExact(14695981039346656037UL, p));
        }
        for (int i = 0; i < doc.Meshes.Count; i++)
        {
            VmapMesh m = doc.Meshes[i];
            if (LiquidPool.KindOf(m.ContentFlags) == LiquidKind.None)
                continue;
            count++;
            sum = unchecked(sum + HashMeshExact(14695981039346656037UL, m));
        }
        return (count, sum);
    }

    /// <summary>Exact order-independent hash of all visible warpzone/camera opening entities and their inline submodel
    /// brushes, patches, and meshes (including exact planes, UVs, layers, blend maps, and flags). Lets dirty-cell
    /// incremental rebuilds edit near an untouched warpzone without triggering a false full-world fallback while
    /// immediately rebuilding whenever any opening property or surface changes.</summary>
    private static (int Count, ulong HashSum) ComputeOpeningPortalHash(
        VmapDocument doc, SortedDictionary<int, VmapEntity> openings)
    {
        if (openings.Count == 0)
            return default;
        int count = openings.Count;
        ulong sum = 0UL;
        foreach (KeyValuePair<int, VmapEntity> kv in openings)
        {
            VmapEntity e = kv.Value;
            ulong eh = (14695981039346656037UL ^ (uint)kv.Key) * 1099511628211UL;
            eh = (eh ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(e.ClassName ?? string.Empty)) * 1099511628211UL;
            ulong fieldSum = 0UL;
            foreach (KeyValuePair<string, string> f in e.Fields)
            {
                ulong fh = (14695981039346656037UL ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(f.Key ?? string.Empty)) * 1099511628211UL;
                fh = (fh ^ (uint)StringComparer.Ordinal.GetHashCode(f.Value ?? string.Empty)) * 1099511628211UL;
                fieldSum = unchecked(fieldSum + fh);
            }
            eh = unchecked((eh ^ fieldSum) * 1099511628211UL);
            sum = unchecked(sum + eh);
        }
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (b.SubmodelIndex == 0 || !openings.ContainsKey(b.SubmodelIndex))
                continue;
            ulong bh = (14695981039346656037UL ^ (uint)b.SubmodelIndex) * 1099511628211UL;
            bh = (bh ^ (uint)b.ContentFlags) * 1099511628211UL;
            bh = (bh ^ (uint)b.GroupId) * 1099511628211UL;
            bh = (bh ^ (b.IsToolBrush ? 1u : 0u)) * 1099511628211UL;
            bh = (bh ^ (uint)b.Faces.Count) * 1099511628211UL;
            for (int f = 0; f < b.Faces.Count; f++)
                bh = HashFaceExact(bh, b.Faces[f]);
            count++;
            sum = unchecked(sum + bh);
        }
        HashSet<int> openingPatchIds = VmapSubmodels.PatchIds(doc, new HashSet<int>(openings.Keys));
        if (openingPatchIds.Count > 0)
        {
            for (int i = 0; i < doc.Patches.Count; i++)
            {
                VmapPatch p = doc.Patches[i];
                if (!openingPatchIds.Contains(p.Id))
                    continue;
                count++;
                sum = unchecked(sum + HashPatchExact(14695981039346656037UL, p));
            }
        }
        for (int i = 0; i < doc.Meshes.Count; i++)
        {
            VmapMesh m = doc.Meshes[i];
            if (m.SubmodelIndex == 0 || !openings.ContainsKey(m.SubmodelIndex))
                continue;
            count++;
            sum = unchecked(sum + HashMeshExact(14695981039346656037UL, m));
        }
        return (count, sum);
    }

    private static void RecordPortalCells(
        VmapSurface surface,
        Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>? target = null)
    {
        Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> dst = target ?? _livePortalCellHashes;
        ulong surfHeaderHash = 14695981039346656037UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(surface.Material ?? string.Empty)) * 1099511628211UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)StringComparer.Ordinal.GetHashCode(surface.StackKey ?? string.Empty)) * 1099511628211UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)surface.SurfaceFlags) * 1099511628211UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)surface.BlendAtlasPage) * 1099511628211UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)surface.LightmapAtlasPage) * 1099511628211UL;
        surfHeaderHash = (surfHeaderHash ^ (uint)surface.ExtraLayers.Count) * 1099511628211UL;
        for (int l = 0; l < surface.ExtraLayers.Count; l++)
        {
            VmapFaceLayer layer = surface.ExtraLayers[l];
            surfHeaderHash = (surfHeaderHash ^ (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(layer.Material ?? string.Empty)) * 1099511628211UL;
            surfHeaderHash = (surfHeaderHash ^ (uint)(int)layer.Blend) * 1099511628211UL;
            surfHeaderHash = (surfHeaderHash ^ (uint)layer.WeightChannel) * 1099511628211UL;
            VmapTexProjection pr = layer.Projection;
            surfHeaderHash = MixExactFloat(MixExactFloat(MixExactFloat(surfHeaderHash, pr.AxisU.X), pr.AxisU.Y), pr.AxisU.Z);
            surfHeaderHash = MixExactFloat(MixExactFloat(MixExactFloat(surfHeaderHash, pr.AxisV.X), pr.AxisV.Y), pr.AxisV.Z);
            surfHeaderHash = MixExactFloat(MixExactFloat(surfHeaderHash, pr.OffsetU), pr.OffsetV);
        }
        bool hasUvs = surface.Uvs.Count == surface.Positions.Count;
        bool hasNormals = surface.Normals.Count == surface.Positions.Count;
        bool hasBlendUvs = surface.BlendUvs.Count == surface.Positions.Count;
        bool hasLightmapUvs = surface.LightmapUvs.Count == surface.Positions.Count;
        float invCell = 1f / CellSize;
        for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
        {
            int idx0 = surface.Indices[i], idx1 = surface.Indices[i + 1], idx2 = surface.Indices[i + 2];
            NVec3 p0 = surface.Positions[idx0];
            NVec3 p1 = surface.Positions[idx1];
            NVec3 p2 = surface.Positions[idx2];
            ulong th = surfHeaderHash;
            th = MixExactFloat(MixExactFloat(MixExactFloat(th, p0.X), p0.Y), p0.Z);
            th = MixExactFloat(MixExactFloat(MixExactFloat(th, p1.X), p1.Y), p1.Z);
            th = MixExactFloat(MixExactFloat(MixExactFloat(th, p2.X), p2.Y), p2.Z);
            if (hasUvs)
            {
                NVec2 u0 = surface.Uvs[idx0], u1 = surface.Uvs[idx1], u2 = surface.Uvs[idx2];
                th = MixExactFloat(MixExactFloat(th, u0.X), u0.Y);
                th = MixExactFloat(MixExactFloat(th, u1.X), u1.Y);
                th = MixExactFloat(MixExactFloat(th, u2.X), u2.Y);
            }
            if (hasNormals)
            {
                NVec3 n0 = surface.Normals[idx0], n1 = surface.Normals[idx1], n2 = surface.Normals[idx2];
                th = MixExactFloat(MixExactFloat(MixExactFloat(th, n0.X), n0.Y), n0.Z);
                th = MixExactFloat(MixExactFloat(MixExactFloat(th, n1.X), n1.Y), n1.Z);
                th = MixExactFloat(MixExactFloat(MixExactFloat(th, n2.X), n2.Y), n2.Z);
            }
            if (hasBlendUvs)
            {
                NVec2 b0 = surface.BlendUvs[idx0], b1 = surface.BlendUvs[idx1], b2 = surface.BlendUvs[idx2];
                th = MixExactFloat(MixExactFloat(th, b0.X), b0.Y);
                th = MixExactFloat(MixExactFloat(th, b1.X), b1.Y);
                th = MixExactFloat(MixExactFloat(th, b2.X), b2.Y);
            }
            if (hasLightmapUvs)
            {
                NVec2 l0 = surface.LightmapUvs[idx0], l1 = surface.LightmapUvs[idx1], l2 = surface.LightmapUvs[idx2];
                th = MixExactFloat(MixExactFloat(th, l0.X), l0.Y);
                th = MixExactFloat(MixExactFloat(th, l1.X), l1.Y);
                th = MixExactFloat(MixExactFloat(th, l2.X), l2.Y);
            }
            // Match VmapGeometryBuilder.BuildSurfacesForCells and BucketSurfaceTriangles exactly: assign each
            // triangle strictly to its centroid cell so neighbor-cell triangles touching a cell seam never
            // cause a false mismatch against a dirty-cell rebuild.
            NVec3 centroid = (p0 + p1 + p2) / 3f;
            (int X, int Y, int Z) cell = (
                (int)MathF.Floor(centroid.X * invCell),
                (int)MathF.Floor(centroid.Y * invCell),
                (int)MathF.Floor(centroid.Z * invCell));
            dst.TryGetValue(cell, out var cur);
            dst[cell] = (cur.TriCount + 1, unchecked(cur.HashSum + th));
        }
    }

    /// <summary>
    /// Tessellate one source triangle for the bake by clipping it against a WORLD-ALIGNED grid on its plane,
    /// sampling light at every generated vertex.
    ///
    /// Grid clipping, not barycentric subdivision, and the difference is visible: a big floor polygon fans
    /// into long thin triangles from one corner, and splitting those barycentrically keeps them thin — one
    /// shadowed vertex then smears a dark wedge down the whole sliver, which is exactly the streaky artefact
    /// reported in playtest. Clipping against fixed world planes cuts every face into compact, roughly
    /// square pieces whose vertices sit where a lightmap's luxels would, and because the planes are the same
    /// for every face, samples agree along shared edges.
    /// </summary>
    [ThreadStatic] private static List<NVec3>? s_bakeStrip, s_bakeStrip2, s_bakePiece, s_bakeFinal, s_bakeTri;

    private static void AppendBakedTriangle(CellSurface cell, VmapSurface surface, int i0, int i1, int i2, float sampleSpacing = 0f)
    {
        NVec3 a = surface.Positions[i0], b = surface.Positions[i1], c = surface.Positions[i2];
        NVec2 ua = surface.Uvs[i0], ub = surface.Uvs[i1], uc = surface.Uvs[i2];
        bool hasBlend = cell.BlendAtlasPage >= 0 && surface.BlendUvs.Count == surface.Positions.Count;
        NVec2 ba = hasBlend ? surface.BlendUvs[i0] : default;
        NVec2 bb = hasBlend ? surface.BlendUvs[i1] : default;
        NVec2 bc = hasBlend ? surface.BlendUvs[i2] : default;
        NVec3 normal = surface.Normals[i0];
        NVec3 na = normal, nb = surface.Normals[i1], nc = surface.Normals[i2];
        Vector3 gn = Coords.ToGodot(normal);

        // The two world axes spanning the face's dominant plane.
        float ax = MathF.Abs(normal.X), ay = MathF.Abs(normal.Y), az = MathF.Abs(normal.Z);
        int axisU, axisV;
        if (az >= ax && az >= ay) { axisU = 0; axisV = 1; }
        else if (ax >= ay) { axisU = 1; axisV = 2; }
        else { axisU = 0; axisV = 2; }

        // Barycentric basis for interpolating UVs at generated vertices, in the projected plane.
        float e1u = Axis(b, axisU) - Axis(a, axisU), e1v = Axis(b, axisV) - Axis(a, axisV);
        float e2u = Axis(c, axisU) - Axis(a, axisU), e2v = Axis(c, axisV) - Axis(a, axisV);
        float det = e1u * e2v - e2u * e1v;
        bool canInterp = MathF.Abs(det) > 1e-6f;
        cell.BeginCut(surface, i0, (ub.X - ua.X) * (uc.Y - ua.Y) - (uc.X - ua.X) * (ub.Y - ua.Y) < 0f);

        float minU = MathF.Min(Axis(a, axisU), MathF.Min(Axis(b, axisU), Axis(c, axisU)));
        float maxU = MathF.Max(Axis(a, axisU), MathF.Max(Axis(b, axisU), Axis(c, axisU)));
        float minV = MathF.Min(Axis(a, axisV), MathF.Min(Axis(b, axisV), Axis(c, axisV)));
        float maxV = MathF.Max(Axis(a, axisV), MathF.Max(Axis(b, axisV), Axis(c, axisV)));

        // ONE GLOBAL GRID for every triangle in the map — never a per-triangle spacing.
        //
        // Adapting the spacing to each triangle's own size (the previous `(max-min)/40`) meant two adjacent
        // faces of different sizes were cut along DIFFERENT planes, so a vertex introduced on one face landed
        // in the middle of its neighbour's edge. That is a T-junction, and a T-junction rasterises as a
        // hairline gap — which, viewed nearly edge-on, projects into a long wedge of background. It scaled
        // with luxel density (more cuts, more junctions), which is why a coarse bake looked perfect and a
        // fine one had holes in the ceiling.
        //
        // A shared grid cannot produce them: neighbours are cut on the same planes, so their new vertices
        // coincide instead of splitting an edge.
        float spacing = sampleSpacing > 0f ? sampleSpacing : EditorLightBake.SampleSpacing;
        float spacingU = spacing;
        float spacingV = spacing;

        // The cost guard that the adaptive spacing used to provide, without breaking the shared grid: a face
        // big enough to explode into thousands of pieces is emitted WHOLE. It loses lighting detail, not
        // geometry, and at that size its neighbours are the same few map-spanning faces.
        if ((maxU - minU) / spacingU * ((maxV - minV) / spacingV) > MaxBakePieces)
        {
            cell.AddTriangle(surface, i0, i1, i2);
            return;
        }

        var strip = s_bakeStrip ??= new List<NVec3>(16);
        var strip2 = s_bakeStrip2 ??= new List<NVec3>(16);
        var piece = s_bakePiece ??= new List<NVec3>(16);
        var final = s_bakeFinal ??= new List<NVec3>(16);
        var tri = s_bakeTri ??= new List<NVec3>(4);
        tri.Clear();
        tri.Add(a); tri.Add(b); tri.Add(c);

        int u0 = (int)MathF.Floor(minU / spacingU), u1 = (int)MathF.Ceiling(maxU / spacingU);
        for (int uu = u0; uu < u1; uu++)
        {
            ClipAxis(tri, strip, axisU, uu * spacingU, keepAbove: true);
            if (strip.Count < 3) continue;
            ClipAxis(strip, strip2, axisU, (uu + 1) * spacingU, keepAbove: false);
            if (strip2.Count < 3) continue;

            int v0 = (int)MathF.Floor(minV / spacingV), v1c = (int)MathF.Ceiling(maxV / spacingV);
            for (int vv = v0; vv < v1c; vv++)
            {
                ClipAxis(strip2, piece, axisV, vv * spacingV, keepAbove: true);
                if (piece.Count < 3) continue;
                ClipAxis(piece, final, axisV, (vv + 1) * spacingV, keepAbove: false);
                if (final.Count < 3) continue;

                // Fan the (convex) piece; colours stay black here and are filled by the parallel passes.
                (Vector3, Vector3, Vector2, Vector2, Color) Vtx(NVec3 pt)
                {
                    NVec2 uv;
                    NVec2 buv = default;
                    Vector3 vn = gn;
                    if (canInterp)
                    {
                        float pu = Axis(pt, axisU) - Axis(a, axisU);
                        float pv = Axis(pt, axisV) - Axis(a, axisV);
                        float w1 = (pu * e2v - e2u * pv) / det;
                        float w2 = (e1u * pv - pu * e1v) / det;
                        uv = ua + (ub - ua) * w1 + (uc - ua) * w2;
                        if (hasBlend)
                            buv = ba + (bb - ba) * w1 + (bc - ba) * w2;

                        // The NORMAL is interpolated too, with the same weights the UV uses.
                        //
                        // Handing every generated vertex the first vertex's normal is invisible on a brush
                        // face, where all three are identical — which is why this survived. On a CURVED
                        // patch the three differ, so each clipped facet took whichever normal happened to
                        // be first: the surface shades flat instead of smooth, and each facet lands
                        // brighter or darker than it should depending on that arbitrary choice. That is the
                        // reported "patches are brighter here and darker there", and it reaches the bake as
                        // well as the render, since the bake shades from these normals.
                        NVec3 ni = na + (nb - na) * w1 + (nc - na) * w2;
                        if (ni.LengthSquared() > 1e-8f)
                            vn = Coords.ToGodot(NVec3.Normalize(ni));
                    }
                    else
                    {
                        // Degenerate in the projection (a sliver, or a triangle edge-on to the chosen
                        // plane) — patch tessellation produces plenty of these. Barycentric weights are
                        // meaningless here, but the FIRST vertex's normal is still the wrong answer: fall
                        // back to the nearest source vertex, which is at least a normal that belongs to
                        // this part of the surface.
                        float da = (pt - a).LengthSquared();
                        float db = (pt - b).LengthSquared();
                        float dc = (pt - c).LengthSquared();
                        NVec3 nn = da <= db && da <= dc ? na : db <= dc ? nb : nc;
                        uv = da <= db && da <= dc ? ua : db <= dc ? ub : uc;
                        if (hasBlend)
                            buv = da <= db && da <= dc ? ba : db <= dc ? bb : bc;
                        if (nn.LengthSquared() > 1e-8f)
                            vn = Coords.ToGodot(NVec3.Normalize(nn));
                    }
                    return (Coords.ToGodot(pt), vn, new Vector2(uv.X, uv.Y), new Vector2(buv.X, buv.Y), Colors.Black);
                }

                (Vector3, Vector3, Vector2, Vector2, Color) first = Vtx(final[0]);
                for (int t = 1; t + 1 < final.Count; t++)
                    cell.AddBakedTriangle(first, Vtx(final[t]), Vtx(final[t + 1]), hasBlend);
            }
        }
    }

    private static float Axis(NVec3 p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;

    /// <summary>Sutherland-Hodgman clip of a convex polygon against one axis-aligned plane.</summary>
    /// <summary>Most grid cells one triangle may be cut into before it is emitted whole instead.</summary>
    private const float MaxBakePieces = 4096f;

    private static void ClipAxis(List<NVec3> input, List<NVec3> output, int axis, float limit, bool keepAbove)
    {
        output.Clear();
        int n = input.Count;
        for (int i = 0; i < n; i++)
        {
            NVec3 cur = input[i];
            NVec3 nxt = input[(i + 1) % n];
            float dc = Axis(cur, axis) - limit;
            float dn = Axis(nxt, axis) - limit;
            bool inCur = keepAbove ? dc >= 0f : dc <= 0f;
            bool inNxt = keepAbove ? dn >= 0f : dn <= 0f;

            if (inCur)
                output.Add(cur);
            if (inCur != inNxt)
            {
                float t = dc / (dc - dn);
                output.Add(cur + (nxt - cur) * t);
            }
        }
    }

    /// <summary>
    /// A shader that camera-renders a portal view (<c>dpcamera</c>, e.g. <c>effects_warpzone/wavy</c>).
    /// Same authority as <see cref="MapLoader"/>: the parsed shader def, with the name patterns as the
    /// fallback for a portal-ish shader that has no script.
    /// </summary>
    /// <summary>
    /// True when <paramref name="material"/> is safe to include in a baked <see cref="ArrayOccluder3D"/> (backlog P4):
    /// opaque, solid, actually drawn, and neither a tool material nor a portal/warpzone surface. Mirrors
    /// <c>MapLoader.IsOpaqueOccluder</c> 1:1 so nothing visible through glass, grates, water, sky, or portals is
    /// ever hidden by occlusion culling.
    /// </summary>
    public static bool IsOpaqueOccluderMaterial(AssetSystem assets, string material)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (string.IsNullOrWhiteSpace(material) || VmapBrush.IsToolMaterial(material))
            return false;
        if (IsPortalCameraShader(assets, material) || IsWarpzoneDecorShader(assets, material))
            return false;

        SurfaceFlags.SurfaceInfo info = assets.GetSurfaceInfo(material);
        if (info.NoDraw || info.Sky || info.NonSolid || info.Translucent || info.Liquid)
            return false;

        // Inspect parsed shader stages as well: shaders like electro_plasma_hull declare alphaFunc GE128
        // or blendFunc blend without surfaceparm trans, so SurfaceInfo alone would treat them as opaque.
        if (assets.GetShader(material.Replace('\\', '/')) is { } shaderDef
            && !VmapOccluderBaker.IsShaderOpaqueOccluder(shaderDef))
        {
            return false;
        }
        return true;
    }

    private static bool IsPortalCameraShader(AssetSystem assets, string shaderName)
    {
        string name = (shaderName ?? string.Empty).Replace('\\', '/');
        if (assets.GetShader(name) is { } def)
            return def.Dp.Camera;
        string n = name.ToLowerInvariant();
        // A single downloaded map can lack the shared pack containing dp_camera.
        // Match only the window, never its coplanar edge art or backdrop.
        return VmapBrush.IsWarpzoneWindow(n)
            || n.Contains("/portals/") || n.StartsWith("portals/", StringComparison.Ordinal)
            || n.Contains("portals_") || n.Contains("mirror");
    }

    /// <summary>
    /// The entities of <paramref name="doc"/> that show another place on their own inline model, by its number.
    /// One drawn in the editor and not built yet has no model; its opening is then drawn with the world.
    /// </summary>
    private static SortedDictionary<int, VmapEntity> Openings(VmapDocument doc, VmapSurfaceOptions options)
    {
        var openings = new SortedDictionary<int, VmapEntity>();
        foreach (VmapEntity entity in doc.Entities)
            if (entity.ClassName is "trigger_warpzone" or "func_camera" or "func_warpzone_camera"
                && entity.Fields.TryGetValue("model", out string? model)
                && Engine.Collision.BspWarpzoneViews.TryInlineModel(model, out int index)
                && options.HiddenSubmodels?.Contains(index) != true)
                openings[index] = entity;
        return openings;
    }

    private static VmapSurfaceOptions WithoutOpenings(VmapDocument doc, VmapSurfaceOptions options,
        SortedDictionary<int, VmapEntity> openings)
    {
        if (openings.Count == 0)
            return options;
        var apart = new HashSet<int>(openings.Keys);
        HashSet<int> patches = VmapSubmodels.PatchIds(doc, apart);
        if (options.HiddenSubmodels is not null) apart.UnionWith(options.HiddenSubmodels);
        if (options.HiddenPatches is not null) patches.UnionWith(options.HiddenPatches);
        return options with { HiddenSubmodels = apart, HiddenPatches = patches };
    }

    /// <summary>
    /// The surfaces of the <paramref name="openings"/>: those that show another place or belong to its frame
    /// (<c>Portal</c>), and the ordinary ones around them, which go with the world.
    /// </summary>
    private static IEnumerable<(VmapSurface Surface, bool Portal, bool Decor, int Submodel, VmapEntity Owner)> OpeningSurfaces(
        VmapDocument doc, SortedDictionary<int, VmapEntity> openings, VmapSurfaceOptions options, AssetSystem assets)
    {
        if (openings.Count == 0)
            yield break;
        foreach ((int submodel, VmapDocument part) in VmapSubmodels.Extract(doc, openings.Keys.ToHashSet()))
        {
            VmapEntity owner = openings[submodel];
            bool screen = owner.ClassName != "trigger_warpzone";
            foreach (VmapSurface surface in VmapGeometryBuilder.BuildSurfaces(part, options with
                { HiddenSubmodels = null, HiddenPatches = null, CullOccludedFaces = false }))
            {
                bool decor = !screen && IsWarpzoneDecorShader(assets, surface.Material);
                yield return (surface, screen || decor || IsPortalCameraShader(assets, surface.Material), decor, submodel, owner);
            }
        }
    }

    /// <summary>
    /// Warpzone pocket DECOR — an <c>effects_warpzone/</c> shader WITHOUT <c>dpcamera</c> (the backdrop and the
    /// blueedge/rededge rims). Drawn normally, but it has to be addressable so the portal cameras — which sit
    /// inside the pocket, behind the exit plane — can cull it; otherwise the backdrop fills the portal view.
    /// </summary>
    private static bool IsWarpzoneDecorShader(AssetSystem assets, string shaderName)
    {
        string name = (shaderName ?? string.Empty).Replace('\\', '/');
        if (!name.ToLowerInvariant().Contains("/effects_warpzone/"))
            return false;
        return assets.GetShader(name) is not { Dp.Camera: true };
    }

    /// <summary>
    /// Emit one node per coplanar group of a portal/decor surface, carrying the metadata contract
    /// <see cref="VortexArena.Game.Client.PortalRenderer"/> matches on.
    ///
    /// Grouping by plane is what makes a window ONE node: a warpzone surface is usually several brush faces, and
    /// a node per face would give the renderer several overlapping portals for one opening. Unlike the BSP path
    /// this needs no plane quantisation to recover the grouping — a regenerated face already carries its exact
    /// plane — but the same 8-unit bucketing is kept so faces that differ by float noise still merge.
    /// </summary>
    /// <param name="submodel">The inline model the surface belongs to, or 0 for the world.</param>
    /// <param name="owner">The entity with that model: a <c>trigger_warpzone</c>, or a camera whose view it shows.</param>
    private static void AppendPortalNodes(Node3D portalRoot, VmapSurface surface, AssetSystem assets, bool decor,
        int submodel = 0, VmapEntity? owner = null)
    {
        var groups = new Dictionary<(long, long, long, long), CellSurface>();
        var planes = new Dictionary<(long, long, long, long), (NVec3 NSum, NVec3 OSum, int N)>();

        for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
        {
            int i0 = surface.Indices[i], i1 = surface.Indices[i + 1], i2 = surface.Indices[i + 2];
            NVec3 p0 = surface.Positions[i0], p1 = surface.Positions[i1], p2 = surface.Positions[i2];

            NVec3 n = surface.Normals[i0];
            n = n.LengthSquared() > 1e-9f ? NVec3.Normalize(n) : new NVec3(0f, 0f, 1f);
            NVec3 centre = (p0 + p1 + p2) / 3f;

            var key = (
                (long)MathF.Round(n.X * 32f), (long)MathF.Round(n.Y * 32f), (long)MathF.Round(n.Z * 32f),
                (long)MathF.Round(NVec3.Dot(centre, n) / 8f));

            if (!groups.TryGetValue(key, out CellSurface? group))
            {
                groups[key] = group = new CellSurface(
                    surface.Material, surface.StackKey, surface.ExtraLayers, surface.BlendAtlasPage);
                planes[key] = (NVec3.Zero, NVec3.Zero, 0);
            }
            group.AddTriangle(surface, i0, i1, i2);

            (NVec3 NSum, NVec3 OSum, int N) acc = planes[key];
            planes[key] = (acc.NSum + n, acc.OSum + centre, acc.N + 1);
        }

        foreach ((long, long, long, long) key in groups.Keys.OrderBy(k => k.Item1).ThenBy(k => k.Item2)
                     .ThenBy(k => k.Item3).ThenBy(k => k.Item4))
        {
            CellSurface group = groups[key];
            if (group.Indices.Count == 0)
                continue;

            var mesh = new ArrayMesh();
            group.Pack(mesh);
            // A rim only adds light around the opening. Lit like a wall, its sheet would cover the view.
            mesh.SurfaceSetMaterial(0, decor && UnlitOverlay(assets, surface.Material, rim: true) is { } rim
                ? rim
                : LayeredMaterial(assets, surface));

            (NVec3 NSum, NVec3 OSum, int N) acc = planes[key];
            NVec3 planeN = acc.NSum.LengthSquared() > 1e-9f ? NVec3.Normalize(acc.NSum) : new NVec3(0f, 0f, 1f);
            NVec3 planeO = acc.OSum / Math.Max(1, acc.N);

            var mi = new MeshInstance3D
            {
                Name = decor ? $"PortalDecor_{portalRoot.GetChildCount()}" : $"Portal_{portalRoot.GetChildCount()}",
                Mesh = mesh,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };

            if (decor)
            {
                mi.SetMeta("wz_decor", true);
            }
            else
            {
                // QUAKE-space plane, stored raw in a Vector3 holder — PortalRenderer reads these back as Quake
                // and matches them against WarpzoneManager's zones, which are also Quake. NOT Coords-converted.
                mi.SetMeta("wz_origin", new Vector3(planeO.X, planeO.Y, planeO.Z));
                mi.SetMeta("wz_normal", new Vector3(planeN.X, planeN.Y, planeN.Z));
            }

            if (owner is { ClassName: not "trigger_warpzone" })
                mi.SetMeta("wz_camera_model", submodel);
            else
            {
                if (!decor)
                    MapLoader.SetWindowRefraction(mi, assets, surface.Material);
                if (owner is not null)
                {
                    mi.SetMeta("wz_brush", "*" + submodel);
                    MapLoader.SetWindowFade(mi, owner.Fields);
                }
            }

            portalRoot.AddChild(mi);
        }
    }

    /// <summary>Default hemisphere ambient floor for unbaked Legacy <c>.vmap</c> play (L1-A).</summary>
    public const float DefaultUnbakedAmbientFloor = 0.85f;

    /// <summary>Whether the current build wants lit materials; set by <see cref="BuildMap"/>.</summary>
    private static bool Lit;

    /// <summary>Whether the current unlit build uses the L1-A hemisphere ambient fallback; set by <see cref="BuildMap"/>.</summary>
    public static bool UnbakedAmbientFallback { get; private set; }

    /// <summary>Active hemisphere ambient floor for L1-A fallback builds; set by <see cref="BuildMap"/>.</summary>
    public static float UnbakedAmbientFloor { get; private set; } = DefaultUnbakedAmbientFloor;


    /// <summary>
    /// Fill every cell's <see cref="CellSurface.ShadeNormals"/> by averaging the face normals that meet at
    /// each vertex, limited to those within the material's <c>q3map_shadeAngle</c> of one another.
    ///
    /// Two passes because a vertex is shared across cells and materials: the first collects the distinct
    /// normals meeting at each position in the whole map, the second decides per vertex which of them are
    /// close enough to blend with. Positions are keyed to a quarter unit so coincident vertices from
    /// different brushes actually meet.
    /// </summary>
    /// <summary>
    /// Whether the bake shades with phong-blended normals (q3map2 <c>q3map_shadeAngle</c>) or with each
    /// face's own. The isolation switch for "is this artefact the smoothing?".
    /// </summary>
    public static bool PhongShading { get; set; } = true;

    private struct SmoothNormalBucket
    {
        public NVec3 N0, N1, N2, N3;
        public List<NVec3>? Extra;
        public byte Count;

        public void AddUnique(in NVec3 n)
        {
            int c = Count;
            if (c >= 1 && NVec3.Dot(N0, n) > 0.999f) return;
            if (c >= 2 && NVec3.Dot(N1, n) > 0.999f) return;
            if (c >= 3 && NVec3.Dot(N2, n) > 0.999f) return;
            if (c >= 4 && NVec3.Dot(N3, n) > 0.999f) return;
            if (Extra is { } ex)
            {
                for (int i = 0; i < ex.Count; i++)
                    if (NVec3.Dot(ex[i], n) > 0.999f)
                        return;
            }

            switch (c)
            {
                case 0: N0 = n; Count = 1; break;
                case 1: N1 = n; Count = 2; break;
                case 2: N2 = n; Count = 3; break;
                case 3: N3 = n; Count = 4; break;
                default: (Extra ??= new List<NVec3>(2)).Add(n); break;
            }
        }

        public NVec3 Blend(in NVec3 own, float cosLimit)
        {
            int c = Count;
            if (c < 2 && Extra is null)
                return own;
            NVec3 sum = NVec3.Zero;
            if (c >= 1 && NVec3.Dot(own, N0) >= cosLimit) sum += N0;
            if (c >= 2 && NVec3.Dot(own, N1) >= cosLimit) sum += N1;
            if (c >= 3 && NVec3.Dot(own, N2) >= cosLimit) sum += N2;
            if (c >= 4 && NVec3.Dot(own, N3) >= cosLimit) sum += N3;
            if (Extra is { } ex)
            {
                for (int i = 0; i < ex.Count; i++)
                    if (NVec3.Dot(own, ex[i]) >= cosLimit)
                        sum += ex[i];
            }
            return sum.LengthSquared() > 1e-6f ? NVec3.Normalize(sum) : own;
        }
    }

    private static void SmoothShadingNormals(
        Dictionary<(int, int, int), Dictionary<string, CellSurface>> cells, AssetSystem assets)
    {
        // Only surfaces whose shader asks for smoothing need anything here: every other cell keeps no shading
        // normals and lights with its own (CellSurface.ShadeNormal).
        var smoothed = new List<(CellSurface Cell, float CosLimit)>();
        var all = new List<CellSurface>();
        int smoothedVerts = 0;
        foreach (Dictionary<string, CellSurface> byMat in cells.Values)
        foreach (CellSurface cell in byMat.Values)
        {
            if (cell.LightmapAtlasPage >= 0)
                continue;
            all.Add(cell);
            if (assets.GetShader(cell.Material.Replace('\\', '/')) is { ShadeAngle: > 0f } sh)
            {
                smoothed.Add((cell, MathF.Cos(Mathf.DegToRad(Math.Clamp(sh.ShadeAngle, 0f, 180f)))));
                smoothedVerts += cell.Positions.Count;
            }
        }
        if (smoothed.Count == 0)
            return;

        // The normals of ALL surfaces that meet at the corners of a smoothed one, including surfaces that are not.
        // Inline value-type buckets avoid millions of per-vertex List<NVec3> heap allocations on dense maps.
        var meeting = new Dictionary<(int, int, int), SmoothNormalBucket>(Math.Min(smoothedVerts, 1 << 18));
        foreach ((CellSurface cell, _) in smoothed)
        {
            List<Vector3> pos = cell.Positions;
            for (int i = 0; i < pos.Count; i++)
                System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                    meeting, SmoothKey(Coords.ToQuake(pos[i])), out _);
        }
        foreach (CellSurface cell in all)
        {
            List<Vector3> pos = cell.Positions;
            List<Vector3> nrm = cell.Normals;
            for (int i = 0; i < pos.Count; i++)
            {
                ref SmoothNormalBucket bucket = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(
                    meeting, SmoothKey(Coords.ToQuake(pos[i])));
                if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref bucket))
                    continue;
                NVec3 n = Coords.ToQuake(nrm[i]);
                bucket.AddUnique(in n);
            }
        }

        foreach ((CellSurface cell, float cosLimit) in smoothed)
        {
            List<Vector3> pos = cell.Positions;
            List<Vector3> nrm = cell.Normals;
            cell.ShadeNormals.Clear();
            if (cell.ShadeNormals.Capacity < pos.Count)
                cell.ShadeNormals.Capacity = pos.Count;
            for (int i = 0; i < pos.Count; i++)
            {
                NVec3 own = Coords.ToQuake(nrm[i]);
                ref SmoothNormalBucket bucket = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(
                    meeting, SmoothKey(Coords.ToQuake(pos[i])));
                cell.ShadeNormals.Add(System.Runtime.CompilerServices.Unsafe.IsNullRef(ref bucket)
                    ? own
                    : bucket.Blend(in own, cosLimit));
            }
        }
    }

    private static (int, int, int) SmoothKey(NVec3 p) => (
        (int)MathF.Round(p.X * 4f), (int)MathF.Round(p.Y * 4f), (int)MathF.Round(p.Z * 4f));

    // ---- recolouring a finished bake onto the world already on screen ------------------------------

    /// <summary>
    /// The cells of the world currently on screen, kept so a finished bake can be applied WITHOUT rebuilding
    /// it. A full rebuild costs ~880 ms on the main thread — a visible freeze the moment a bake lands, which
    /// is the worst possible time for one, since the whole point of baking on a worker was that the editor
    /// stays usable. Repacking vertex data skips tessellation, occlusion culling, material resolution and
    /// node creation entirely.
    /// </summary>
    private static readonly List<((int X, int Y, int Z) Key, CellPart Part)> LiveCells
        = new();

    /// <summary>Live root and per-cell node lookup from the latest <see cref="BuildMap"/> (zero-XG0001 O(1) swap for P7).</summary>
    private static Node3D? _liveWorldRoot;
    private static Node3D? _liveShadowRoot;
    private static readonly Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)> _liveCellNodes = new();
    private static readonly Dictionary<(int X, int Y, int Z), MeshInstance3D> _liveShadowNodes = new();

    /// <summary>Group 1024u world cells into 2048x2048x2048 shadow super-blocks so sun cascades and local
    /// shadow maps submit 2.5-4x fewer world-shadow draws while retaining vertical and horizontal culling.</summary>
    internal static (int X, int Y, int Z) ShadowBlockOf((int X, int Y, int Z) cell)
        => (FloorDiv(cell.X, 2), FloorDiv(cell.Y, 2), FloorDiv(cell.Z, 2));

    private static int FloorDiv(int value, int divisor)
    {
        int q = value / divisor;
        return value < 0 && value % divisor != 0 ? q - 1 : q;
    }

    private static void RebuildDirtyShadowBlocks(
        Node3D worldRoot,
        IReadOnlySet<(int X, int Y, int Z)> dirtyCells,
        bool lit)
    {
        var dirtyBlocks = new HashSet<(int X, int Y, int Z)>();
        foreach ((int X, int Y, int Z) cell in dirtyCells)
            dirtyBlocks.Add(ShadowBlockOf(cell));
        RebuildShadowBlocks(worldRoot, lit, _liveCellNodes, _liveShadowNodes, ref _liveShadowRoot, dirtyBlocks);
    }

    private static void RebuildShadowBlocks(
        Node3D worldRoot,
        bool lit,
        IReadOnlyDictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)> cellNodes,
        Dictionary<(int X, int Y, int Z), MeshInstance3D> shadowNodes,
        ref Node3D? shadowRoot,
        IReadOnlySet<(int X, int Y, int Z)>? dirtyBlocks = null)
    {
        var grouped = new Dictionary<(int X, int Y, int Z), List<(int X, int Y, int Z)>>();
        if (dirtyBlocks is not null)
        {
            foreach (var block in dirtyBlocks)
                grouped[block] = [];
        }
        foreach (var cellKey in cellNodes.Keys)
        {
            var block = ShadowBlockOf(cellKey);
            if (dirtyBlocks is not null && !dirtyBlocks.Contains(block))
                continue;
            if (!grouped.TryGetValue(block, out var list))
                grouped[block] = list = [];
            list.Add(cellKey);
        }
        if (grouped.Count == 0)
            return;

        foreach (var block in grouped.Keys)
        {
            if (shadowNodes.Remove(block, out var old) && GodotObject.IsInstanceValid(old))
            {
                if (old.GetParent() is { } parent)
                    parent.RemoveChild(old);
                old.QueueFree();
            }
        }

        foreach (var block in grouped.Keys.OrderBy(static k => k.X).ThenBy(static k => k.Y).ThenBy(static k => k.Z))
        {
            List<(int X, int Y, int Z)> keys = grouped[block];
            if (keys.Count == 0)
                continue;
            keys.Sort(static (a, b) =>
            {
                int c = a.X.CompareTo(b.X);
                if (c != 0) return c;
                c = a.Y.CompareTo(b.Y);
                return c != 0 ? c : a.Z.CompareTo(b.Z);
            });

            int vTotal = 0, iTotal = 0;
            for (int k = 0; k < keys.Count; k++)
            {
                List<CellSurface> solidCells = cellNodes[keys[k]].Parts[0].Cells;
                for (int s = 0; s < solidCells.Count; s++)
                {
                    vTotal += solidCells[s].Positions.Count;
                    iTotal += solidCells[s].Indices.Count;
                }
            }
            if (iTotal == 0)
                continue;

            var points = new Vector3[vTotal];
            var corners = new int[iTotal];
            int vOff = 0, iOff = 0;
            for (int k = 0; k < keys.Count; k++)
            {
                List<CellSurface> solidCells = cellNodes[keys[k]].Parts[0].Cells;
                for (int s = 0; s < solidCells.Count; s++)
                {
                    CellSurface cell = solidCells[s];
                    int vc = cell.Positions.Count;
                    int ic = cell.Indices.Count;
                    if (vc == 0 || ic == 0)
                        continue;
                    cell.Positions.CopyTo(points, vOff);
                    for (int j = 0; j < ic; j++)
                        corners[iOff + j] = cell.Indices[j] + vOff;
                    vOff += vc;
                    iOff += ic;
                }
            }

            if (shadowRoot is null || !GodotObject.IsInstanceValid(shadowRoot))
            {
                shadowRoot = new Node3D { Name = "VmapShadows" };
                worldRoot.AddChild(shadowRoot);
            }

            using var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = points;
            arrays[(int)Mesh.ArrayType.Index] = corners;
            var mesh = new ArrayMesh();
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
            var node = new MeshInstance3D
            {
                Name = $"VmapShadow_{block.X}_{block.Y}_{block.Z}",
                Mesh = mesh,
                MaterialOverride = _shadowMaterial ??= new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = lit ? EditorLighting.WorldLayerMask : 1u,
            };
            shadowRoot.AddChild(node);
            shadowNodes[block] = node;
        }
    }
    private static readonly Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> _livePortalCellHashes = new();
    private static readonly Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> _liveLiquidSurfaceHashes = new();
    private static (int Count, ulong HashSum) _liveLiquidBrushHash;
    private static (int Count, ulong HashSum) _liveOpeningPortalHash;
    private static int? _uploadSampledBakeGen;

    private static bool ShouldRetainVertexTangents()
        => EditorLightBake.Deferred
           || EditorLightBake.BakeBusy
           || RecolorRemaining > 0
           || (_uploadSampledBakeGen is int sampledGen
               && EditorLightBake.CacheReady
               && EditorLightBake.CacheGeneration != sampledGen);

    private static void ReleaseIdleTangents(IReadOnlyList<((int X, int Y, int Z) Key, CellPart Part)> entries, int startIndex = 0)
    {
        if (EditorLightBake.Deferred || EditorLightBake.BakeBusy)
            return;
        for (int i = startIndex; i < entries.Count; i++)
            foreach (CellSurface cell in entries[i].Part.Cells)
                cell.ReleaseTangentsIfIdle();
    }

    /// <summary>Surfaces still to recolour; 0 when idle.</summary>
    public static int RecolorRemaining { get; private set; }

    /// <summary>Cell meshes the current apply started with (for the APPLYING readout).</summary>
    public static int RecolorTotal { get; private set; }

    private static int _recolorSurfIndex;
    private static int _recolorVertIndex;
    private static bool _recolorAnyResampled;
    private static bool _recolorPendingPack;

    /// <summary>Begin applying the retained bake to the world on screen.</summary>
    public static void BeginRecolor()
    {
        RecolorTotal = RecolorRemaining = LiveCells.Count;
        _recolorSurfIndex = 0;
        _recolorVertIndex = 0;
        _recolorAnyResampled = false;
        _recolorPendingPack = false;
    }

    private static void AdjustRecolorAfterDirtySwap(int preservedDoneCount, bool preserveActiveCellProgress = false)
    {
        int clampedDone = Math.Clamp(preservedDoneCount, 0, LiveCells.Count);
        RecolorTotal = LiveCells.Count;
        RecolorRemaining = LiveCells.Count - clampedDone;
        if (!preserveActiveCellProgress || RecolorRemaining <= 0)
        {
            _recolorSurfIndex = 0;
            _recolorVertIndex = 0;
            _recolorAnyResampled = false;
            _recolorPendingPack = false;
        }
    }

    /// <summary>Schedule recoloring for only the newly appended tail cells (e.g. when a background light bake
    /// finished between a dirty-cell worker resampling colors and its main-thread commit).</summary>
    private static void BeginRecolorTail(int tailCount)
    {
        int clamped = Math.Clamp(tailCount, 0, LiveCells.Count);
        if (clamped <= 0)
            return;
        RecolorTotal = clamped;
        RecolorRemaining = clamped;
        _recolorSurfIndex = 0;
        _recolorVertIndex = 0;
        _recolorAnyResampled = false;
        _recolorPendingPack = false;
    }

    /// <summary>Abort an in-progress legacy vertex recolor (e.g. when switching to Enhanced/q3map2 lighting).</summary>
    public static void CancelRecolor()
    {
        RecolorRemaining = 0;
        RecolorTotal = 0;
        _recolorSurfIndex = 0;
        _recolorVertIndex = 0;
        _recolorAnyResampled = false;
        _recolorPendingPack = false;
    }

    /// <summary>
    /// Recolour up to <paramref name="maxMillis"/> of work per frame, resampling the retained bake onto
    /// vertices in budgeted slices so even dense mega-batched cells never cause a single-frame hitch.
    /// </summary>
    public static void RecolorStep(double maxMillis)
    {
        // A TIME budget rather than a count: cells range from dozens of vertices to tens of thousands, so a
        // fixed per-frame count was either hitchy on the big ones or needlessly slow on the small ones.
        ulong until = Time.GetTicksUsec() + (ulong)(maxMillis * 1000.0);
        while (RecolorRemaining > 0 && Time.GetTicksUsec() < until)
        {
            int index = LiveCells.Count - RecolorRemaining;
            if ((uint)index >= (uint)LiveCells.Count)
            {
                CancelRecolor();
                break;
            }
            CellPart part = LiveCells[index].Part;
            List<CellSurface> cells = part.Cells;
            if (!part.IsValid)
            {
                RecolorRemaining--;
                _recolorSurfIndex = 0;
                _recolorVertIndex = 0;
                _recolorAnyResampled = false;
                _recolorPendingPack = false;
                continue;
            }

            if (!_recolorPendingPack)
            {
                // Resample vertices in 2048-vertex slices so huge mega-batched cells stay inside maxMillis.
                bool pausedMidCell = false;
                while (_recolorSurfIndex < cells.Count)
                {
                    CellSurface cell = cells[_recolorSurfIndex];
                    if (cell.LightmapAtlasPage >= 0 || cell.Colors.Count == 0)
                    {
                        _recolorSurfIndex++;
                        _recolorVertIndex = 0;
                        continue;
                    }

                    if (_recolorVertIndex == 0)
                        cell.EnsureDeluxe();

                    int vCount = cell.Positions.Count;
                    while (_recolorVertIndex < vCount)
                    {
                        int sliceEnd = Math.Min(vCount, _recolorVertIndex + 2048);
                        cell.ResampleColorsRange(_recolorVertIndex, sliceEnd);
                        _recolorVertIndex = sliceEnd;
                        _recolorAnyResampled = true;
                        if (_recolorVertIndex < vCount && Time.GetTicksUsec() >= until)
                        {
                            pausedMidCell = true;
                            break;
                        }
                    }
                    if (pausedMidCell)
                        break;

                    _recolorSurfIndex++;
                    _recolorVertIndex = 0;
                    if (_recolorSurfIndex < cells.Count && Time.GetTicksUsec() >= until)
                    {
                        pausedMidCell = true;
                        break;
                    }
                }

                if (pausedMidCell)
                    break;

                if (_recolorAnyResampled && Time.GetTicksUsec() >= until)
                {
                    // Defer ClearSurfaces + GPU mesh upload to the next frame's budget so resampling and
                    // uploading a dense mega-batched cell never stack into a single-frame spike.
                    _recolorPendingPack = true;
                    break;
                }
            }

            RecolorRemaining--;
            bool anyResampled = _recolorAnyResampled;
            _recolorSurfIndex = 0;
            _recolorVertIndex = 0;
            _recolorAnyResampled = false;
            _recolorPendingPack = false;

            if (!anyResampled)
                continue;

            part.Repack();
            foreach (CellSurface cell in cells)
                cell.ReleaseTransientAfterRecolor();
        }
    }

    /// <summary>Cache so a shared material is built once per map build, not once per cell. Keyed by shader AND
    /// lit-ness, because the two variants of one shader are different materials.</summary>
    private static readonly Dictionary<string, Material> EditorMaterials = new(StringComparer.OrdinalIgnoreCase);

    // ---- live blend-atlas GPU textures (backlog F2) ------------------------------------------------
    // Kept alongside the packed atlas layout so a paint stroke updates the existing ImageTexture pages IN PLACE
    // via ImageTexture.Update(img) — zero mesh rebuild, zero GeometryVersion bump.
    private static VmapBlendAtlas? _blendAtlas;
    private static readonly List<ImageTexture> _blendPages = new();
    private static byte[]? _blendScratch;

    // ---- lightmap-atlas GPU textures (backlog P3) --------------------------------------------------
    private static readonly StringName MapLightingParam = "map_lighting";
    private static bool _mapLighting;
    private static bool _enhancedLighting;
    private static bool _displayFill;
    private static VmapLightmapAtlas? _activeLightmapAtlas;

    /// <summary>True when a baked per-face lightmap atlas is currently bound to the live editor world.</summary>
    public static bool HasActiveLightmapAtlas => _activeLightmapAtlas is not null;

    /// <summary>True when editable Vmap cell meshes are currently mounted in the live editor world.</summary>
    public static bool HasLiveWorld => _liveWorldRoot is not null && GodotObject.IsInstanceValid(_liveWorldRoot) && _liveCellNodes.Count > 0;

    /// <summary>Whether the currently mounted live editor world was built with lighting enabled.</summary>
    public static bool LiveWorldLit => Lit;
    private static readonly List<ImageTexture> _lightmapPages = new();
    private static readonly List<ImageTexture> _deluxemapPages = new();
    private static float _lightmapAtlasEncodeRange = EditorWorldShader.BakedColorRange;
    private static int _lightmapAtlasGeneration;

    /// <summary>
    /// Upload a baked <see cref="VmapLightmapAtlas"/>'s RGBA8 lightmap and optional deluxemap pages into
    /// GPU <see cref="ImageTexture"/> slots (backlog P3). Passing null or an unbaked atlas clears active
    /// atlas bindings without disturbing cached vertex-baked materials.
    /// </summary>
    public static void UploadLightmapAtlas(VmapLightmapAtlas? atlas)
    {
        if (atlas is not { IsEmpty: false, HasLightmapPages: true })
        {
            _activeLightmapAtlas = null;
            if (_lightmapPages.Count > 0 || _deluxemapPages.Count > 0)
            {
                _lightmapPages.Clear();
                _deluxemapPages.Clear();
                _lightmapAtlasGeneration++;
                EditorMaterials.Clear();
            }
            return;
        }

        if (ReferenceEquals(_activeLightmapAtlas, atlas)
            && _lightmapPages.Count == atlas.PageCount
            && (!atlas.HasDeluxemapPages || _deluxemapPages.Count == atlas.PageCount)
            && AllPagesValid(_lightmapPages, atlas.PageSize)
            && (!atlas.HasDeluxemapPages || AllPagesValid(_deluxemapPages, atlas.PageSize)))
        {
            return;
        }

        _activeLightmapAtlas = atlas;
        _lightmapAtlasEncodeRange = atlas.EncodeRange;

        bool invalidated = UploadRgbaPages(atlas.LightmapPages, atlas.PageSize, _lightmapPages);
        if (atlas.HasDeluxemapPages)
        {
            invalidated |= UploadRgbaPages(atlas.DeluxemapPages, atlas.PageSize, _deluxemapPages);
        }
        else if (_deluxemapPages.Count > 0)
        {
            _deluxemapPages.Clear();
            invalidated = true;
        }

        _lightmapAtlasGeneration++;
        if (invalidated)
            EditorMaterials.Clear();
    }

    private static bool AllPagesValid(List<ImageTexture> pages, int pageSize)
    {
        for (int i = 0; i < pages.Count; i++)
        {
            ImageTexture tex = pages[i];
            if (!GodotObject.IsInstanceValid(tex) || tex.GetWidth() != pageSize || tex.GetHeight() != pageSize)
                return false;
        }
        return true;
    }

    private static bool UploadRgbaPages(IReadOnlyList<byte[]> srcPages, int pageSize, List<ImageTexture> dstPages)
    {
        bool invalidated = false;
        for (int p = 0; p < srcPages.Count; p++)
        {
            using Image img = Image.CreateFromData(pageSize, pageSize, false, Image.Format.Rgba8, srcPages[p]);
            if (p < dstPages.Count
                && GodotObject.IsInstanceValid(dstPages[p])
                && dstPages[p].GetWidth() == pageSize
                && dstPages[p].GetHeight() == pageSize)
            {
                dstPages[p].Update(img);
            }
            else
            {
                ImageTexture tex = ImageTexture.CreateFromImage(img);
                if (p < dstPages.Count)
                {
                    ImageTexture old = dstPages[p];
                    dstPages[p] = tex;
                    if (GodotObject.IsInstanceValid(old))
                        old.Dispose();
                    invalidated = true;
                }
                else
                {
                    dstPages.Add(tex);
                }
            }
        }

        if (dstPages.Count > srcPages.Count)
        {
            for (int p = srcPages.Count; p < dstPages.Count; p++)
                if (GodotObject.IsInstanceValid(dstPages[p]))
                    dstPages[p].Dispose();
            dstPages.RemoveRange(srcPages.Count, dstPages.Count - srcPages.Count);
            invalidated = true;
        }

        return invalidated;
    }

    /// <summary>
    /// Build the blend atlas for <paramref name="doc"/> and upload every page into the live GPU
    /// <see cref="ImageTexture"/> pool. Existing valid pages of the same size are updated in place so cached
    /// materials retain their texture bindings.
    /// </summary>
    public static VmapBlendAtlas? UploadBlendAtlas(
        VmapDocument doc, int pageSize = VmapBlendAtlas.DefaultPageSize)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.BlendMaps.Count == 0)
        {
            _blendAtlas = null;
            if (_blendPages.Count > 0)
            {
                EditorMaterials.Clear();
                DisposeTextures(_blendPages);
            }
            return null;
        }

        VmapBlendAtlas atlas = VmapBlendAtlas.Build(doc, pageSize);
        _blendAtlas = atlas;
        if (atlas.PageCount == 0)
        {
            if (_blendPages.Count > 0)
            {
                _blendPages.Clear();
                EditorMaterials.Clear();
            }
            return atlas;
        }

        int pageBytes = atlas.PageSize * atlas.PageSize * 4;
        if (_blendScratch is null || _blendScratch.Length != pageBytes)
            _blendScratch = new byte[pageBytes];

        bool invalidatedBindings = false;
        for (int p = 0; p < atlas.PageCount; p++)
        {
            atlas.RasterizePage(doc, p, _blendScratch);
            using Image img = Image.CreateFromData(
                atlas.PageSize, atlas.PageSize, false, Image.Format.Rgba8, _blendScratch);

            if (p < _blendPages.Count
                && GodotObject.IsInstanceValid(_blendPages[p])
                && _blendPages[p].GetWidth() == atlas.PageSize
                && _blendPages[p].GetHeight() == atlas.PageSize)
            {
                _blendPages[p].Update(img);
            }
            else
            {
                ImageTexture tex = ImageTexture.CreateFromImage(img);
                if (p < _blendPages.Count)
                {
                    _blendPages[p] = tex;
                    invalidatedBindings = true;
                }
                else
                {
                    _blendPages.Add(tex);
                }
            }
        }

        if (_blendPages.Count > atlas.PageCount)
        {
            _blendPages.RemoveRange(atlas.PageCount, _blendPages.Count - atlas.PageCount);
            invalidatedBindings = true;
        }

        if (invalidatedBindings)
            EditorMaterials.Clear();

        return atlas;
    }

    /// <summary>
    /// Re-rasterize painted blend-map texels and update the live GPU <see cref="ImageTexture"/> pages in place
    /// without rebuilding any mesh or bumping <c>GeometryVersion</c>.
    ///
    /// Returns <c>true</c> when every page updated in place (normal paint strokes on existing blend maps).
    /// Returns <c>false</c> when the atlas layout or page count changed (for example, a face gained its first
    /// blend map) so the caller knows a world rebuild is needed once for the new UV2s.
    /// </summary>
    public static bool RefreshBlendAtlas(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.BlendMaps.Count == 0)
            return _blendAtlas is null || _blendAtlas.IsEmpty;

        if (_blendAtlas is null
            || _blendAtlas.PageCount == 0
            || _blendPages.Count != _blendAtlas.PageCount
            || !_blendAtlas.MatchesDocumentLayout(doc))
            return false;

        int pageSize = _blendAtlas.PageSize;
        int pageBytes = pageSize * pageSize * 4;
        if (_blendScratch is null || _blendScratch.Length != pageBytes)
            _blendScratch = new byte[pageBytes];

        for (int p = 0; p < _blendAtlas.PageCount; p++)
        {
            ImageTexture tex = _blendPages[p];
            if (!GodotObject.IsInstanceValid(tex)
                || tex.GetWidth() != pageSize
                || tex.GetHeight() != pageSize)
                return false;

            _blendAtlas.RasterizePage(doc, p, _blendScratch);
            using Image img = Image.CreateFromData(
                pageSize, pageSize, false, Image.Format.Rgba8, _blendScratch);
            tex.Update(img);
        }

        return true;
    }

    /// <summary>
    /// Average colour of a shader's albedo page, for the bounce: light reflecting off a rust floor is rust,
    /// not grey. q3map2 does exactly this (per-texture reflectivity from the image average). Cached, because
    /// GetImage round-trips the GPU and one answer per shader is all a bake needs.
    /// </summary>
    internal static Color AverageAlbedo(AssetSystem assets, string shaderName)
    {
        if (_albedoAverages.TryGetValue(shaderName, out Color cached))
            return cached;

        var fallback = new Color(0.45f, 0.45f, 0.45f);
        Color result = fallback;
        try
        {
            Texture2D? tex = assets.ResolveLightmapDiffuse(shaderName).Texture ?? assets.LoadTexture(shaderName);
            if (AssetSystem.TryGetAverageColor(tex, out Color cpuAvg))
            {
                result = cpuAvg;
            }
            else if (tex?.GetImage() is { } img)
            {
                using (img)
                {
                    if (img.IsCompressed())
                        img.Decompress();
                    img.Resize(4, 4, Image.Interpolation.Bilinear);
                    float r = 0f, g = 0f, b = 0f;
                    for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                    {
                        Color px = img.GetPixel(x, y);
                        r += px.R; g += px.G; b += px.B;
                    }
                    result = new Color(r / 16f, g / 16f, b / 16f);
                }
            }
        }
        catch (Exception)
        {
            result = fallback;   // an unreadable image must not kill the bake; grey is the honest default
        }

        _albedoAverages[shaderName] = result;
        return result;
    }

    private static readonly Dictionary<string, Color> _albedoAverages = new(StringComparer.OrdinalIgnoreCase);

    private static string ModePrefix => !Lit
        ? (UnbakedAmbientFallback ? $"fb:{UnbakedAmbientFloor:F2}:" : "flat:")
        : EditorLightBake.Active ? "baked:" : _displayFill ? "display:" : "lit:";

    /// <summary>
    /// The material for a surface, including any layers blended over its base.
    ///
    /// Extra layers become a <c>next_pass</c> chain — the same mechanism the shader compiler already uses for
    /// a multi-stage Q3 shader, so a blended layer costs nothing new on the GPU path and behaves like
    /// something the renderer already understands. Resolved stacks are cached in <see cref="EditorMaterials"/>
    /// by lighting mode plus <see cref="VmapSurface.StackKey"/> so cells sharing a stack share one GPU material.
    ///
    /// When the surface carries a blend-atlas page (<paramref name="blendAtlasPage"/> &gt;= 0) and an extra
    /// layer uses <see cref="VmapBlend.Vertex"/> with a valid weight channel (<c>0..3</c>), the overlay pass
    /// uses <see cref="EditorBlendShader"/> bound to the live atlas page <see cref="ImageTexture"/> and the
    /// channel's RGBA mask. Unpainted or non-<see cref="VmapBlend.Vertex"/> layers stay on the unweighted F1b
    /// overlay path.
    /// </summary>
    private static bool HasUploadedLightmapPage(int page)
        => Lit && page >= 0 && page < _lightmapPages.Count && GodotObject.IsInstanceValid(_lightmapPages[page]);

    private static string ModePrefixFor(int lightmapAtlasPage)
        => HasUploadedLightmapPage(lightmapAtlasPage)
            ? $"lmatlas:{_lightmapAtlasGeneration}:{lightmapAtlasPage}:"
            : ModePrefix;

    private static Material LayeredMaterial(AssetSystem assets, VmapSurface surface)
        => LayeredMaterial(assets, surface.Material, surface.ExtraLayers, surface.StackKey, surface.BlendAtlasPage, surface.LightmapAtlasPage);

    private static Material LayeredMaterial(
        AssetSystem assets,
        string baseMaterial,
        IReadOnlyList<VmapFaceLayer> extraLayers,
        string stackKey,
        int blendAtlasPage = -1,
        int lightmapAtlasPage = -1)
    {
        Material baseMat = EditorMaterial(assets, baseMaterial, lightmapAtlasPage);
        if (extraLayers.Count == 0)
            return baseMat;

        bool useLightmapAtlas = HasUploadedLightmapPage(lightmapAtlasPage);
        string cacheKey = (Lit && _enhancedLighting ? "enhanced:" : "") + ModePrefixFor(lightmapAtlasPage) + stackKey;
        if (EditorMaterials.TryGetValue(cacheKey, out Material? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        // Duplicated before the chain is attached: EditorMaterial hands back a CACHED instance shared by every
        // surface using that shader, and setting NextPass on it would blend the extra layer over all of them.
        Material chain = (Material)baseMat.Duplicate();
        Material tail = chain;
        foreach (VmapFaceLayer layer in extraLayers)
        {
            if (string.IsNullOrEmpty(layer.Material))
                continue;

            Material pass;
            if (blendAtlasPage >= 0
                && blendAtlasPage < _blendPages.Count
                && GodotObject.IsInstanceValid(_blendPages[blendAtlasPage])
                && layer.Blend == VmapBlend.Vertex
                && layer.WeightChannel is >= 0 and <= 3)
            {
                pass = CreateBlendPassMaterial(assets, layer, _blendPages[blendAtlasPage], lightmapAtlasPage);
            }
            else
            {
                pass = (Material)EditorMaterial(assets, layer.Material, lightmapAtlasPage, extraPass: true).Duplicate();
                if (pass is BaseMaterial3D pbr)
                {
                    pbr.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                    pbr.BlendMode = layer.Blend switch
                    {
                        VmapBlend.Add => BaseMaterial3D.BlendModeEnum.Add,
                        VmapBlend.Multiply => BaseMaterial3D.BlendModeEnum.Mul,
                        _ => BaseMaterial3D.BlendModeEnum.Mix,
                    };
                    // A pass sitting exactly on the surface under it z-fights with it; the depth draw belongs to
                    // the base, which has already laid it down.
                    pbr.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled;
                }
                else if (pass is ShaderMaterial sm)
                {
                    if (useLightmapAtlas)
                    {
                        sm.Shader = EditorWorldShader.LightmapAtlasOverlayInstance(layer.Blend);
                    }
                    else if (!Lit && UnbakedAmbientFallback
                        && (sm.Shader == EditorWorldShader.UnbakedFallbackInstance
                            || sm.Shader == EditorWorldShader.UnbakedFallbackMaskedInstance))
                    {
                        sm.Shader = EditorWorldShader.UnbakedFallbackOverlayInstance(layer.Blend);
                        sm.SetShaderParameter(EditorWorldShader.AmbientFloorParam, UnbakedAmbientFloor);
                    }
                    else
                    {
                        sm.Shader = EditorWorldShader.OverlayInstance(layer.Blend);
                    }
                }
            }
            tail.NextPass = pass;
            tail = pass;
        }

        EditorMaterials[cacheKey] = chain;
        return chain;
    }

    private static ShaderMaterial CreateBlendPassMaterial(
        AssetSystem assets, VmapFaceLayer layer, ImageTexture blendAtlas, int lightmapAtlasPage = -1)
    {
        bool useLightmapAtlas = HasUploadedLightmapPage(lightmapAtlasPage);
        bool baked = Lit && EditorLightBake.Active;
        bool useUnbakedFallback = !useLightmapAtlas && !baked && !Lit && UnbakedAmbientFallback;
        Shader shader = useLightmapAtlas
            ? EditorBlendShader.LightmapAtlasInstance(layer.Blend)
            : baked
                ? EditorBlendShader.BakedInstance(layer.Blend)
                : Lit
                    ? EditorBlendShader.LitInstance(layer.Blend)
                    : useUnbakedFallback
                        ? EditorBlendShader.UnbakedFallbackInstance(layer.Blend)
                        : EditorBlendShader.FlatInstance(layer.Blend);

        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(layer.Material);
        Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(layer.Material);

        var mat = new ShaderMaterial { Shader = shader };
        if (albedo is not null)
            mat.SetShaderParameter(EditorBlendShader.AlbedoTexParam, albedo);
        mat.SetShaderParameter(EditorBlendShader.AlbedoTintParam,
            albedo is null ? new Vector3(0.55f, 0.55f, 0.58f) : Vector3.One);
        mat.SetShaderParameter(EditorBlendShader.UvScaleParam,
            diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One);
        mat.SetShaderParameter(EditorBlendShader.AlphaCutoffParam, diffuse.AlphaCutoff);

        mat.SetShaderParameter(EditorBlendShader.BlendAtlasParam, blendAtlas);
        System.Numerics.Vector4 mask = VmapSurface.WeightChannelMask(layer.WeightChannel);
        mat.SetShaderParameter(EditorBlendShader.ChannelMaskParam,
            new Vector4(mask.X, mask.Y, mask.Z, mask.W));
        if (useUnbakedFallback)
            mat.SetShaderParameter(EditorBlendShader.AmbientFloorParam, UnbakedAmbientFloor);

        if (useLightmapAtlas)
        {
            mat.SetShaderParameter(EditorBlendShader.LightmapTexParam, _lightmapPages[lightmapAtlasPage]);
            bool hasDeluxe = lightmapAtlasPage < _deluxemapPages.Count
                && GodotObject.IsInstanceValid(_deluxemapPages[lightmapAtlasPage]);
            if (hasDeluxe)
                mat.SetShaderParameter(EditorBlendShader.DeluxemapTexParam, _deluxemapPages[lightmapAtlasPage]);
            mat.SetShaderParameter(EditorBlendShader.HasDeluxemapParam, hasDeluxe);
            mat.SetShaderParameter(MapLightingParam, _mapLighting);
            mat.SetShaderParameter(EditorBlendShader.AtlasEncodeRangeParam, _lightmapAtlasEncodeRange);
        }

        if (Lit)
        {
            if (diffuse.Normal is not null)
                mat.SetShaderParameter(EditorBlendShader.NormalTexParam, diffuse.Normal);
            mat.SetShaderParameter(EditorBlendShader.NormalStrengthParam, diffuse.Normal is not null ? 1f : 0f);

            float emit = SurfaceEmit(assets, layer.Material);
            if (diffuse.Glow is not null)
            {
                mat.SetShaderParameter(EditorBlendShader.GlowTexParam, diffuse.Glow);
                mat.SetShaderParameter(EditorBlendShader.GlowEnergyParam, 1.1f);
            }
            else if (emit > 0f && albedo is not null)
            {
                mat.SetShaderParameter(EditorBlendShader.GlowTexParam, albedo);
                mat.SetShaderParameter(EditorBlendShader.GlowEnergyParam, Math.Clamp(emit / 1000f, 0.3f, 1.5f));
            }
        }

        return mat;
    }

    // The editable world normally replaces the original shader with a lit
    // albedo. Doing this to a scorch mark or a scrolling glow paints an opaque
    // rectangle. These single-stage overlays composite over the lit surface.
    // A warpzone's rim is one too, though its shader does not say so.
    private static Material? UnlitOverlay(AssetSystem assets, string name, bool rim = false)
    {
        if (assets.GetShader(name) is not { Stages.Count: 1 } def) return null;
        var stage = def.Stages[0];
        // The one stage only adds light, so the surface can hide nothing: a light beam does not always say "trans".
        bool beam = stage is { BlendSrc: BlendFactor.SrcAlpha or BlendFactor.One, BlendDst: BlendFactor.One } && !def.SurfaceParms.Contains("water");
        if (!(rim || beam || def.SurfaceParms.Contains("trans"))) return null;
        if (stage is { BlendSrc: BlendFactor.One, BlendDst: BlendFactor.One, AnimMap: null } && !def.SurfaceParms.Contains("water") &&
            !string.IsNullOrEmpty(stage.MapTexture) && assets.LoadTexture(stage.MapTexture) is { } picture) return Additive(picture, def, stage);
        if (!(rim || beam || def.SurfaceParms.Contains("nolightmap"))) return null;
        if (stage.BlendMode == BlendMode.Filter) return assets.ResolveMaterial(name);
        if (stage.BlendSrc != BlendFactor.SrcAlpha || stage.BlendDst != BlendFactor.One ||
            string.IsNullOrEmpty(stage.MapTexture) || stage.AnimMap != null ||
            assets.LoadTexture(stage.MapTexture) is not { } texture) return null;
        var code = new System.Text.StringBuilder("shader_type spatial;\nrender_mode unshaded, blend_add, depth_draw_never, ");
        code.Append(def.Cull == CullMode.None ? "cull_disabled" : "cull_back");
        code.Append(";\nuniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;\n")
            .Append("void fragment() {\n    vec2 uv = UV;\n");
        foreach (var mod in stage.TcMods) Q3StageGlsl.EmitTcMod(code, mod);
        code.Append("    vec4 texel = texture(albedo_tex, uv);\n    ALBEDO = texel.rgb;\n    ALPHA = texel.a;\n}\n");
        var mat = new ShaderMaterial { Shader = ShaderCompiler.SharedShader(code.ToString()) };
        mat.SetShaderParameter(EditorWorldShader.AlbedoTexParam, texture);
        return mat;
    }

    // A sign or a pane that adds its picture to whatever lies behind it. A pane shows the picture of its surroundings,
    // which Darkplaces looks up by the direction in which the eye is mirrored, in Quake's axes.
    private static ShaderMaterial Additive(Texture2D picture, ShaderDef def, ShaderStage stage)
    {
        var code = new System.Text.StringBuilder("shader_type spatial;\nrender_mode unshaded, blend_add, depth_draw_never, ");
        code.Append(def.Cull == CullMode.None ? "cull_disabled" : "cull_back")
            .Append(";\nuniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;\nvoid fragment() {\n");
        if (stage.TcGen is { Type: TcGenType.Environment })
            code.Append("    vec3 away = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, NORMAL), 0.0)).xyz;\n    vec2 uv = 0.5 - 0.5 * away.zy;\n");
        else code.Append("    vec2 uv = UV;\n");
        foreach (var mod in stage.TcMods) Q3StageGlsl.EmitTcMod(code, mod);
        code.Append("    ALBEDO = texture(albedo_tex, uv).rgb;\n}\n");
        var mat = new ShaderMaterial { Shader = ShaderCompiler.SharedShader(code.ToString()) };
        mat.SetShaderParameter(EditorWorldShader.AlbedoTexParam, picture);
        return mat;
    }

    /// <summary>
    /// FULLBRIGHT, lit, baked-vertex, or lightmap-atlas textured material for a single editor world shader.
    ///
    /// The truth document carries no lightmap UVs — lighting is baked data derived FROM geometry, and the
    /// geometry is what is being edited — so the game's normal lit materials resolve to unlit black here and
    /// the map looks destroyed even though every surface is exactly where it should be. Editors solve this the
    /// same way Radiant does: draw the world fullbright. You lose the lighting, which is meaningless mid-edit
    /// anyway, and you can actually see what you are building.
    /// </summary>
    private static Material EditorMaterial(AssetSystem assets, string shaderName, int lightmapAtlasPage = -1,
        bool extraPass = false)
    {
        bool useLightmapAtlas = HasUploadedLightmapPage(lightmapAtlasPage);
        bool enhanced = Lit && _enhancedLighting;
        bool fill = _displayFill && !useLightmapAtlas && !EditorLightBake.Active;
        string key = (enhanced ? "enhanced:" : "") + ModePrefixFor(lightmapAtlasPage)
            + (extraPass ? "overlay:" : "") + shaderName;
        if (EditorMaterials.TryGetValue(key, out Material? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        // The compiled map's water shader needs the compiled map. Give liquids
        // their own, in every lighting mode, instead of a still picture.
        if (!extraPass && VmapLiquids.Material(assets, shaderName) is { } liquid)
            return EditorMaterials[key] = liquid;

        // The legacy lit preview and unbaked fallback share the same unlit effect surfaces. Keep
        // offline compiler materials and the fullbright editor path separate.
        if ((enhanced || (Lit && !_mapLighting) || (!Lit && UnbakedAmbientFallback))
            && UnlitOverlay(assets, shaderName) is { } overlay)
            return EditorMaterials[key] = overlay;
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);
        Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(shaderName);

        // Lightmap-atlas path (backlog P3): smooth bilinear-filtered RGBA8 lightmap + deluxemap via UV2.
        if (useLightmapAtlas)
        {
            var atlasMat = new ShaderMaterial
            {
                Shader = diffuse.AlphaCutoff > 0f
                    ? EditorWorldShader.LightmapAtlasMaskedInstance
                    : EditorWorldShader.LightmapAtlasInstance,
            };
            if (albedo is not null)
                atlasMat.SetShaderParameter(EditorWorldShader.AlbedoTexParam, albedo);
            atlasMat.SetShaderParameter(EditorWorldShader.AlbedoTintParam,
                albedo is null ? new Vector3(0.55f, 0.55f, 0.58f) : Vector3.One);
            atlasMat.SetShaderParameter(EditorWorldShader.UvScaleParam,
                diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One);
            atlasMat.SetShaderParameter(EditorWorldShader.AlphaCutoffParam, diffuse.AlphaCutoff);

            if (diffuse.Normal is not null)
                atlasMat.SetShaderParameter(EditorWorldShader.NormalTexParam, diffuse.Normal);
            atlasMat.SetShaderParameter(EditorWorldShader.NormalStrengthParam, diffuse.Normal is not null ? 1f : 0f);

            float atlasEmit = SurfaceEmit(assets, shaderName);
            if (diffuse.Glow is not null)
            {
                atlasMat.SetShaderParameter(EditorWorldShader.GlowTexParam, diffuse.Glow);
                atlasMat.SetShaderParameter(EditorWorldShader.GlowEnergyParam, 1.1f);
            }
            else if (atlasEmit > 0f && albedo is not null)
            {
                atlasMat.SetShaderParameter(EditorWorldShader.GlowTexParam, albedo);
                atlasMat.SetShaderParameter(EditorWorldShader.GlowEnergyParam, Math.Clamp(atlasEmit / 1000f, 0.3f, 1.5f));
            }

            atlasMat.SetShaderParameter(EditorWorldShader.LightmapTexParam, _lightmapPages[lightmapAtlasPage]);
            bool hasDeluxe = lightmapAtlasPage < _deluxemapPages.Count
                && GodotObject.IsInstanceValid(_deluxemapPages[lightmapAtlasPage]);
            if (hasDeluxe)
                atlasMat.SetShaderParameter(EditorWorldShader.DeluxemapTexParam, _deluxemapPages[lightmapAtlasPage]);
            atlasMat.SetShaderParameter(EditorWorldShader.HasDeluxemapParam, hasDeluxe);
            atlasMat.SetShaderParameter(MapLightingParam, _mapLighting);
            atlasMat.SetShaderParameter(EditorWorldShader.AtlasEncodeRangeParam, _lightmapAtlasEncodeRange);

            EditorMaterials[key] = atlasMat;
            return atlasMat;
        }

        // Baked vertex path: the precomputed light rides in the mesh's COLOR channel, so the surface needs a shader
        // that adds it as emission while leaving ALBEDO for the one real-time light left (the sun).
        if (Lit && EditorLightBake.Active)
        {
            var baked = new ShaderMaterial
            {
                Shader = diffuse.AlphaCutoff > 0f
                    ? EditorWorldShader.MaskedInstance
                    : EditorWorldShader.Instance,
            };
            if (albedo is not null)
                baked.SetShaderParameter(EditorWorldShader.AlbedoTexParam, albedo);
            baked.SetShaderParameter(EditorWorldShader.AlbedoTintParam,
                albedo is null ? new Vector3(0.55f, 0.55f, 0.58f) : Vector3.One);
            baked.SetShaderParameter(EditorWorldShader.UvScaleParam,
                diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One);
            baked.SetShaderParameter(EditorWorldShader.AlphaCutoffParam, diffuse.AlphaCutoff);

            // A normal map is what the deluxe term needs to have anything to say; without one the shader
            // leaves the baked light exactly as the bake computed it. EVERY surface, not just the emissive
            // ones — nesting this in the glow branch left every wall and floor in the map without one.
            if (diffuse.Normal is not null)
                baked.SetShaderParameter(EditorWorldShader.NormalTexParam, diffuse.Normal);
            baked.SetShaderParameter(EditorWorldShader.NormalStrengthParam, diffuse.Normal is not null ? 1f : 0f);

            float bakedEmit = SurfaceEmit(assets, shaderName);
            if (diffuse.Glow is not null)
            {
                baked.SetShaderParameter(EditorWorldShader.GlowTexParam, diffuse.Glow);
                baked.SetShaderParameter(EditorWorldShader.GlowEnergyParam, 1.1f);
            }
            else if (bakedEmit > 0f && albedo is not null)
            {
                baked.SetShaderParameter(EditorWorldShader.GlowTexParam, albedo);
                baked.SetShaderParameter(EditorWorldShader.GlowEnergyParam, Math.Clamp(bakedEmit / 1000f, 0.3f, 1.5f));
            }

            EditorMaterials[key] = baked;
            return baked;
        }

        if (fill && !extraPass)
            return EditorMaterials[key] = DisplayWorldMaterial(diffuse, albedo, SurfaceEmit(assets, shaderName),
                IsBareMetal(shaderName, diffuse.AlphaCutoff > 0));

        // Readable unbaked ambient/hemisphere fallback (L1-A): normal-gametype Legacy .vmap without baked lightmaps.
        // Preserves real-time lighting on ALBEDO while supplying a directional-hemisphere ambient floor so enclosed
        // rooms stay cleanly readable with distinct wall/floor/ceiling shading instead of crushing black.
        if (!Lit && UnbakedAmbientFallback && !diffuse.Translucent)
        {
            var fb = new ShaderMaterial
            {
                Shader = diffuse.AlphaCutoff > 0f
                    ? EditorWorldShader.UnbakedFallbackMaskedInstance
                    : EditorWorldShader.UnbakedFallbackInstance,
            };
            if (albedo is not null)
                fb.SetShaderParameter(EditorWorldShader.AlbedoTexParam, albedo);
            fb.SetShaderParameter(EditorWorldShader.AlbedoTintParam,
                albedo is null ? new Vector3(0.55f, 0.55f, 0.58f) : Vector3.One);
            fb.SetShaderParameter(EditorWorldShader.UvScaleParam,
                diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One);
            fb.SetShaderParameter(EditorWorldShader.AlphaCutoffParam, diffuse.AlphaCutoff);
            fb.SetShaderParameter(EditorWorldShader.AmbientFloorParam, UnbakedAmbientFloor);

            if (diffuse.Normal is not null)
                fb.SetShaderParameter(EditorWorldShader.NormalTexParam, diffuse.Normal);
            fb.SetShaderParameter(EditorWorldShader.NormalStrengthParam, diffuse.Normal is not null ? 1f : 0f);

            float fbEmit = SurfaceEmit(assets, shaderName);
            if (diffuse.Glow is not null)
            {
                fb.SetShaderParameter(EditorWorldShader.GlowTexParam, diffuse.Glow);
                fb.SetShaderParameter(EditorWorldShader.GlowEnergyParam, 1.1f);
            }
            else if (fbEmit > 0f && albedo is not null)
            {
                fb.SetShaderParameter(EditorWorldShader.GlowTexParam, albedo);
                fb.SetShaderParameter(EditorWorldShader.GlowEnergyParam, Math.Clamp(fbEmit / 1000f, 0.3f, 1.5f));
            }

            EditorMaterials[key] = fb;
            return fb;
        }

        var mat = new StandardMaterial3D
        {
            ShadingMode = Lit ? BaseMaterial3D.ShadingModeEnum.PerPixel : BaseMaterial3D.ShadingModeEnum.Unshaded,
            // Q3 world surfaces are diffuse masonry and panelling; a default-shiny PBR material would read as
            // wet plastic under real lights.
            Roughness = 0.9f,
            Metallic = 0f,
            AlbedoTexture = albedo,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic,
            // A shader we cannot resolve to an image becomes flat grey rather than invisible: unfound geometry
            // must still be visible and clickable in an editor.
            AlbedoColor = albedo is null ? new Color(0.55f, 0.55f, 0.58f) : Colors.White,
            CullMode = BaseMaterial3D.CullModeEnum.Back,
        };

        // The shader's static `tcMod scale`, which the BSP path applies as albedoUvScale. Dropping it does not
        // shift the texture, it RESIZES it — the surface is drawn at the wrong texel density and stops lining
        // up with its neighbours, which looks exactly like a broken texture alignment even though the UVs the
        // importer recovered are correct. Guarded against a zero scale, which would collapse the whole surface
        // onto one texel.
        if (diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f)
            mat.Uv1Scale = new Vector3(diffuse.UvScale.X, diffuse.UvScale.Y, 1f);

        // Alpha-tested shaders (grates, ladders, foliage cards) are cut-outs: drawn opaque they become solid
        // rectangles, which reads as geometry the mapper does not have.
        if (diffuse.AlphaCutoff > 0f)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            mat.AlphaScissorThreshold = diffuse.AlphaCutoff;
            mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;   // cut-outs are authored to be seen both ways
        }
        else if (diffuse.Translucent)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        }

        if (Lit)
        {
            // The fixture's own face must GLOW. Two sources, in order:
            //   - the shader's glow companion page (the bright part of the light-panel textures). The BSP path
            //     draws these additively; the lit editor material was dropping them entirely, which is why
            //     light fixtures rendered as dark plates — "the fixtures aren't showing at all".
            //   - for a q3map_surfaceLight shader with no glow page, the albedo itself, scaled by the emit
            //     value. Self-glow only: the light these panels THROW is EditorLighting's surface lights.
            float emit = SurfaceEmit(assets, shaderName);
            if (diffuse.Glow is not null)
            {
                mat.EmissionEnabled = true;
                mat.Emission = Colors.White;
                mat.EmissionTexture = diffuse.Glow;
                // MULTIPLY, not the default ADD. With Add, emission = emission_color + texture, and a white
                // emission colour saturates to 1.0 everywhere the texture is drawn — every light panel became
                // a featureless white rectangle regardless of what its glow page contained. Multiply makes
                // white the identity so the page's own image comes through.
                mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
                // ~1, not the 2x it briefly shipped with: the glow page is already authored at display
                // brightness, and doubling it blew every fixture out to a white rectangle.
                mat.EmissionEnergyMultiplier = 1.1f;
            }
            else if (emit > 0f)
            {
                mat.EmissionEnabled = true;
                mat.Emission = Colors.White;
                mat.EmissionTexture = albedo;
                mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
                mat.EmissionEnergyMultiplier = Math.Clamp(emit / 1000f, 0.3f, 1.5f);
            }
        }

        EditorMaterials[key] = mat;
        return mat;
    }

    private static readonly StringName DecorMetalParam = "decor_metal";
    private static readonly List<ShaderMaterial> BareMetal = new();
    private static Vector3 _bareMetal;

    // Leaves and signs are cut out too, and keep their own colours.
    private static bool IsBareMetal(string name, bool cutout) => (cutout
            ? new[] { "grate", "grill", "grid", "chainlink", "fence", "mesh" } : ["metal", "trim-", "/trim_", "pipe", "support"])
        .Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>The metal, in display values, of what the decoration leaves in place. Zero gives everything its own colours back.</summary>
    internal static void StyleMetal(Vector3 metal)
    {
        _bareMetal = metal;
        BareMetal.RemoveAll(m => !GodotObject.IsInstanceValid(m));
        foreach (var m in BareMetal) m.SetShaderParameter(DecorMetalParam, metal);
    }

    // NativeColour suppresses both ambient and directional light for lightmapped maps.
    // A runtime Enhanced import may exceed the on-load bake budget. Themed maps also
    // leave some of the source visible (grilles, jump pads and narrow recesses).
    // Give only these uncharted world faces a soft sky/ground fill in display space.
    // A scene-wide light would also relight players, baked skins and effects.
    private static ShaderMaterial DisplayWorldMaterial(AssetSystem.LightmapDiffuse diffuse,
        Texture2D? albedo, float emit, bool metal)
    {
        bool cutout = diffuse.AlphaCutoff > 0;
        string cull = cutout ? "cull_disabled" : "cull_back";
        string alpha = cutout ? "if (texel.a < alpha_cutoff) discard;"
            : diffuse.Translucent ? "ALPHA = texel.a;" : "";
        // Metal the decoration leaves in place, a grate or a model, keeps its pattern and takes the metal of the style around it.
        string restyle = metal ? $"if (decor_metal.r > 0.0) texel.rgb = decor_metal * ({(cutout ? "0.35" : "0.7")} + 1.9 * dot(texel.rgb, vec3(0.3, 0.59, 0.11)));" : "";
        // Textures already store display values. Sampling without source_color
        // avoids another gamma decode and a CPU readback of each source texture.
        var material = new ShaderMaterial { Shader = ShaderCompiler.SharedShader($$"""
            shader_type spatial;
            render_mode {{cull}}, ambient_light_disabled;
            uniform sampler2D albedo_tex : hint_default_white, filter_linear_mipmap_anisotropic;
            uniform sampler2D glow_tex : hint_default_black, filter_linear_mipmap_anisotropic;
            uniform vec2 uv_scale = vec2(1.0);
            uniform vec3 albedo_tint = vec3(1.0);
            uniform float alpha_cutoff = 0.0;
            uniform float glow_energy = 0.0;
            uniform vec3 decor_metal = vec3(0.0);
            void fragment() {
                vec2 uv = UV * uv_scale;
                vec4 texel = texture(albedo_tex, uv);
                {{alpha}}
                {{restyle}}
                vec3 n = mat3(INV_VIEW_MATRIX) * NORMAL;
                float sky = clamp(0.5 + 0.48 * n.y + 0.15 * n.x - 0.13 * n.z, 0.0, 1.0);
                vec3 fill = mix(vec3(0.38, 0.34, 0.31), vec3(0.77, 0.80, 0.84), sky);
                ALBEDO = texel.rgb * albedo_tint;
                ROUGHNESS = 0.9;
                EMISSION = ALBEDO * fill + texture(glow_tex, uv).rgb * glow_energy;
            }
            """) };
        if (albedo is not null)
            material.SetShaderParameter(EditorWorldShader.AlbedoTexParam, albedo);
        else
            material.SetShaderParameter(EditorWorldShader.AlbedoTintParam, new Vector3(.55f, .55f, .58f));
        if (diffuse.UvScale.X != 0 && diffuse.UvScale.Y != 0)
            material.SetShaderParameter(EditorWorldShader.UvScaleParam, diffuse.UvScale);
        if (cutout) material.SetShaderParameter(EditorWorldShader.AlphaCutoffParam, diffuse.AlphaCutoff);
        if (metal)
        {
            material.SetShaderParameter(DecorMetalParam, _bareMetal);
            BareMetal.RemoveAll(m => !GodotObject.IsInstanceValid(m));
            BareMetal.Add(material);
        }
        if (diffuse.Glow is not null || (emit > 0 && albedo is not null))
        {
            material.SetShaderParameter(EditorWorldShader.GlowTexParam, (diffuse.Glow ?? albedo)!);
            material.SetShaderParameter(EditorWorldShader.GlowEnergyParam,
                diffuse.Glow is not null ? 1.1f : Math.Clamp(emit / 1000, .3f, 1.5f));
        }
        return material;
    }

    /// <summary>
    /// Resolve a Godot <see cref="Material"/> for a chunked block-layer surface (backlog K2).
    /// Always uses a real-time or unshaded <see cref="StandardMaterial3D"/> (never the baked-vertex shader
    /// that requires pre-baked mesh <c>COLOR</c>/<c>CUSTOM0</c> streams) so incrementally remeshed block
    /// chunks render crisply in both flat and lit editor modes as well as P5 normal <c>.vmap</c> matches.
    /// Falls back to <see cref="BlockMaterialCatalog"/>'s preview tint when a texture is missing.
    /// </summary>
    internal static Material ResolveBlockMaterial(
        AssetSystem assets,
        string materialOrTexture,
        bool lit,
        bool unbakedAmbientFallback = false,
        float unbakedAmbientFloor = DefaultUnbakedAmbientFloor)
    {
        ArgumentNullException.ThrowIfNull(assets);
        string raw = materialOrTexture ?? string.Empty;
        bool useFallback = !lit && unbakedAmbientFallback;
        float floor = float.IsFinite(unbakedAmbientFloor)
            ? Math.Clamp(unbakedAmbientFloor, 0.15f, 1.5f)
            : DefaultUnbakedAmbientFloor;
        string cacheKey = (lit ? "blklit:" : useFallback ? $"blkfb:{floor:F2}:" : "blkflat:") + raw;
        if (EditorMaterials.TryGetValue(cacheKey, out Material? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        BlockMaterialDef def = BlockMaterialCatalog.Resolve(raw);
        string textureName = BlockMaterialCatalog.ResolveTexture(raw);
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(textureName);
        Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(textureName);

        if (useFallback && !def.IsTranslucent && !diffuse.Translucent && !def.IsEmissive)
        {
            var fb = new ShaderMaterial
            {
                Shader = diffuse.AlphaCutoff > 0f
                    ? EditorWorldShader.UnbakedFallbackMaskedInstance
                    : EditorWorldShader.UnbakedFallbackInstance,
            };
            if (albedo is not null)
                fb.SetShaderParameter(EditorWorldShader.AlbedoTexParam, albedo);
            fb.SetShaderParameter(EditorWorldShader.AlbedoTintParam,
                albedo is null ? new Vector3(def.R, def.G, def.B) : Vector3.One);
            fb.SetShaderParameter(EditorWorldShader.UvScaleParam,
                diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f ? diffuse.UvScale : Vector2.One);
            fb.SetShaderParameter(EditorWorldShader.AlphaCutoffParam, diffuse.AlphaCutoff);
            fb.SetShaderParameter(EditorWorldShader.AmbientFloorParam, floor);
            if (diffuse.Normal is not null)
                fb.SetShaderParameter(EditorWorldShader.NormalTexParam, diffuse.Normal);
            fb.SetShaderParameter(EditorWorldShader.NormalStrengthParam, diffuse.Normal is not null ? 1f : 0f);
            EditorMaterials[cacheKey] = fb;
            return fb;
        }

        var mat = new StandardMaterial3D
        {
            ShadingMode = lit ? BaseMaterial3D.ShadingModeEnum.PerPixel : BaseMaterial3D.ShadingModeEnum.Unshaded,
            Roughness = def.Meaning == BlockMeaning.Metal ? 0.45f : def.IsTranslucent ? 0.15f : 0.88f,
            Metallic = def.Meaning == BlockMeaning.Metal ? 0.35f : 0f,
            AlbedoTexture = albedo,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic,
            AlbedoColor = albedo is null
                ? new Color(def.R, def.G, def.B, def.A)
                : def.IsTranslucent
                    ? new Color(1f, 1f, 1f, MathF.Min(def.A, 0.72f))
                    : Colors.White,
            CullMode = BaseMaterial3D.CullModeEnum.Back,
        };

        if (diffuse.UvScale.X != 0f && diffuse.UvScale.Y != 0f)
            mat.Uv1Scale = new Vector3(diffuse.UvScale.X, diffuse.UvScale.Y, 1f);

        if (diffuse.AlphaCutoff > 0f)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            mat.AlphaScissorThreshold = diffuse.AlphaCutoff;
            mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        }
        else if (def.IsTranslucent || diffuse.Translucent)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        }

        if (lit)
        {
            if (diffuse.Normal is not null)
            {
                mat.NormalEnabled = true;
                mat.NormalTexture = diffuse.Normal;
            }

            float emit = SurfaceEmit(assets, textureName);
            if (diffuse.Glow is not null)
            {
                mat.EmissionEnabled = true;
                mat.Emission = Colors.White;
                mat.EmissionTexture = diffuse.Glow;
                mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
                mat.EmissionEnergyMultiplier = 1.1f;
            }
            else if (def.IsEmissive || emit > 0f)
            {
                mat.EmissionEnabled = true;
                mat.Emission = albedo is null ? new Color(def.R, def.G, def.B) : Colors.White;
                mat.EmissionTexture = albedo;
                mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
                mat.EmissionEnergyMultiplier = def.IsEmissive ? 1.25f : Math.Clamp(emit / 1000f, 0.3f, 1.5f);
            }
        }

        EditorMaterials[cacheKey] = mat;
        return mat;
    }

    /// <summary>
    /// The shader's <c>q3map_surfaceLight</c> emission value, or 0. Falls back to a modest default when the
    /// shader def is missing but the material NAME says it is a surface light (q3map2-era content sometimes
    /// references compiled-in shader variants that have no script on disk).
    /// </summary>
    internal static float SurfaceEmit(AssetSystem assets, string material)
    {
        string name = (material ?? string.Empty).Replace('\\', '/');
        if (assets.GetShader(name) is { } def)
            return def.SurfaceLight ?? 0f;
        return name.Contains("surfacelight", StringComparison.OrdinalIgnoreCase) ? 400f : 0f;
    }

    /// <summary>
    /// Pre-build 1-triangle / 1-line warmup meshes for all editor world, lightmap-atlas, blend, display-fill,
    /// and gizmo line shaders so switching into Enhanced Lighting, Lightmap Atlas, or Ortho Wireframe never
    /// triggers synchronous mid-session Vulkan pipeline compiles (eliminating the 473ms Enhanced + 22ms Ortho hitches).
    /// </summary>
    public static List<Node3D> BuildEditorShaderWarmupInstances()
        => BuildEditorShaderWarmupInstances(out _);

    public static List<Node3D> BuildEditorShaderWarmupInstances(
        out List<Node3D> enhancedOnly,
        bool includeEnhanced = true,
        bool hasPreloadedDoc = false,
        bool includeUnbakedStd = true)
    {
        var list = new List<Node3D>(48);
        var enh = new List<Node3D>(28);
        enhancedOnly = enh;

        // Double-wound 32x32 triangle pair (both CW and CCW) facing the warm camera (+Z) so EVERY cull_back
        // and shadow-casting shader actually rasterizes front-facing pixels across the 32x32..64x64 warm
        // viewports (a single 1x1 CCW triangle was back-face culled and sub-pixel, skipping PSO specialization!).
        var triVerts = new Vector3[] { new(-16f, -16f, 0f), new(16f, -16f, 0f), new(-16f, 16f, 0f) };
        var triNorms = new Vector3[] { Vector3.Back, Vector3.Back, Vector3.Back };
        var triTans = new float[] { 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f };
        var triUvs = new Vector2[] { Vector2.Zero, Vector2.Right, Vector2.Down };
        var triColors = new Color[] { Colors.White, Colors.White, Colors.White };
        var triCustom0 = new float[] { 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
        var triCustom1 = new float[] { 0f, -1f, -1f, 0f, 0f, -1f, -1f, 0f, 0f, -1f, -1f, 0f };
        var triIdx = new int[] { 0, 1, 2, 0, 2, 1 };

        // 1. Baked vertex-lightmap format (Vertex, Normal, Tangent, UV, Color, Custom0) matching CellSurface.Pack
        //    when hasColors == true.
        var bakedTri = new ArrayMesh();
        var bakedArr = new Godot.Collections.Array();
        bakedArr.Resize((int)Mesh.ArrayType.Max);
        bakedArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        bakedArr[(int)Mesh.ArrayType.Normal] = triNorms;
        bakedArr[(int)Mesh.ArrayType.Tangent] = triTans;
        bakedArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        bakedArr[(int)Mesh.ArrayType.Color] = triColors;
        bakedArr[(int)Mesh.ArrayType.Custom0] = triCustom0;
        bakedArr[(int)Mesh.ArrayType.Index] = triIdx;
        bakedTri.AddSurfaceKept(
            Mesh.PrimitiveType.Triangles,
            bakedArr,
            (Mesh.ArrayFormat)(((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                | (long)Mesh.ArrayFormat.FormatCustom0));

        // 1b. Mega-batched baked vertex-lightmap format (Vertex, Normal, Tangent, UV, Color, Custom0, Custom1).
        var megaBakedTri = new ArrayMesh();
        var megaBakedArr = new Godot.Collections.Array();
        megaBakedArr.Resize((int)Mesh.ArrayType.Max);
        megaBakedArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        megaBakedArr[(int)Mesh.ArrayType.Normal] = triNorms;
        megaBakedArr[(int)Mesh.ArrayType.Tangent] = triTans;
        megaBakedArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        megaBakedArr[(int)Mesh.ArrayType.Color] = triColors;
        megaBakedArr[(int)Mesh.ArrayType.Custom0] = triCustom0;
        megaBakedArr[(int)Mesh.ArrayType.Custom1] = triCustom1;
        megaBakedArr[(int)Mesh.ArrayType.Index] = triIdx;
        megaBakedTri.AddSurfaceKept(
            Mesh.PrimitiveType.Triangles,
            megaBakedArr,
            (Mesh.ArrayFormat)(
                ((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                | (long)Mesh.ArrayFormat.FormatCustom0
                | ((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                | (long)Mesh.ArrayFormat.FormatCustom1));

        // 2. Lightmap-atlas format (Vertex, Normal, Tangent, UV, UV2 — NO Color/Custom0!) matching CellSurface.Pack
        //    when hasLightmapUvs == true (Enhanced Lighting + Lightmap Atlas mode). Godot Forward+ keys Vulkan
        //    surface PSOs on exact vertex-attribute bitmask, so this format MUST be warmed separately!
        var atlasTri = new ArrayMesh();
        var atlasArr = new Godot.Collections.Array();
        atlasArr.Resize((int)Mesh.ArrayType.Max);
        atlasArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        atlasArr[(int)Mesh.ArrayType.Normal] = triNorms;
        atlasArr[(int)Mesh.ArrayType.Tangent] = triTans;
        atlasArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        atlasArr[(int)Mesh.ArrayType.TexUV2] = triUvs;
        atlasArr[(int)Mesh.ArrayType.Index] = triIdx;
        atlasTri.AddSurfaceKept(Mesh.PrimitiveType.Triangles, atlasArr);

        // 2b. Mega-batched lightmap-atlas format (Vertex, Normal, Tangent, UV, UV2, Custom0, Custom1).
        var megaAtlasTri = new ArrayMesh();
        var megaAtlasArr = new Godot.Collections.Array();
        megaAtlasArr.Resize((int)Mesh.ArrayType.Max);
        megaAtlasArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        megaAtlasArr[(int)Mesh.ArrayType.Normal] = triNorms;
        megaAtlasArr[(int)Mesh.ArrayType.Tangent] = triTans;
        megaAtlasArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        megaAtlasArr[(int)Mesh.ArrayType.TexUV2] = triUvs;
        megaAtlasArr[(int)Mesh.ArrayType.Custom0] = triCustom0;
        megaAtlasArr[(int)Mesh.ArrayType.Custom1] = triCustom1;
        megaAtlasArr[(int)Mesh.ArrayType.Index] = triIdx;
        megaAtlasTri.AddSurfaceKept(
            Mesh.PrimitiveType.Triangles,
            megaAtlasArr,
            (Mesh.ArrayFormat)(
                ((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                | (long)Mesh.ArrayFormat.FormatCustom0
                | ((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                | (long)Mesh.ArrayFormat.FormatCustom1));

        // 3. Plain unbaked world format (Vertex, Normal, UV — NO Tangent/UV2/Color) matching CellSurface.Pack
        //    for unlit/StandardMaterial3D/DisplayWorldMaterial fallback cells while Enhanced atlas is baking.
        var plainTri = new ArrayMesh();
        var plainArr = new Godot.Collections.Array();
        plainArr.Resize((int)Mesh.ArrayType.Max);
        plainArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        plainArr[(int)Mesh.ArrayType.Normal] = triNorms;
        plainArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        plainArr[(int)Mesh.ArrayType.Index] = triIdx;
        plainTri.AddSurfaceKept(Mesh.PrimitiveType.Triangles, plainArr);

        // 3b. Plain unbaked world format WITH Tangents (Vertex, Normal, Tangent, UV) for StandardMaterial3D
        //     lit fallback surfaces carrying a normal map or blend UVs.
        var plainTanTri = new ArrayMesh();
        var plainTanArr = new Godot.Collections.Array();
        plainTanArr.Resize((int)Mesh.ArrayType.Max);
        plainTanArr[(int)Mesh.ArrayType.Vertex] = triVerts;
        plainTanArr[(int)Mesh.ArrayType.Normal] = triNorms;
        plainTanArr[(int)Mesh.ArrayType.Tangent] = triTans;
        plainTanArr[(int)Mesh.ArrayType.TexUV] = triUvs;
        plainTanArr[(int)Mesh.ArrayType.Index] = triIdx;
        plainTanTri.AddSurfaceKept(Mesh.PrimitiveType.Triangles, plainTanArr);

        // 4. 1-line PRIMITIVE_LINES meshes for EditorGizmos overlay (vertex-colored) + ortho wireframe (uniform AlbedoColor).
        //    MUST use AddSurfaceKept (no FlagCompressAttributes) to match EditorGizmos.RebuildWorldWireframe() and
        //    EmitOverlaySurfaces() vertex layouts bit-for-bit, avoiding a synchronous SURFACE compile on first ortho toggle.
        var lineMesh = new ArrayMesh();
        var lineArr = new Godot.Collections.Array();
        lineArr.Resize((int)Mesh.ArrayType.Max);
        lineArr[(int)Mesh.ArrayType.Vertex] = new Vector3[] { Vector3.Zero, Vector3.Right };
        lineArr[(int)Mesh.ArrayType.Color] = new Color[] { Colors.White, Colors.White };
        lineMesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, lineArr);

        var wireLineMesh = new ArrayMesh();
        var wireLineArr = new Godot.Collections.Array();
        wireLineArr.Resize((int)Mesh.ArrayType.Max);
        wireLineArr[(int)Mesh.ArrayType.Vertex] = new Vector3[] { Vector3.Zero, Vector3.Right };
        wireLineMesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, wireLineArr);

        void AddMesh(string name, ArrayMesh mesh, Material mat, bool doubleSidedShadow = false, bool enhanced = false, uint layers = 1u)
        {
            var mi = new MeshInstance3D
            {
                Name = name,
                Mesh = mesh,
                MaterialOverride = mat,
                Layers = layers,
                // Match VmapCell_*: opaque VmapSolid sets CastShadow=Off (shadows come from VmapShadow),
                // while pierced/cutout VmapPierced casts DoubleSided shadows.
                CastShadow = doubleSidedShadow
                    ? GeometryInstance3D.ShadowCastingSetting.DoubleSided
                    : GeometryInstance3D.ShadowCastingSetting.Off,
            };
            list.Add(mi);
            if (enhanced) enh.Add(mi);
        }

        // Single bare double-sided shadow caster matching VmapCell_*/VmapShadow (ShadowsOnly) bit-for-bit.
        var vmapShadowWarm = new MeshInstance3D
        {
            Name = "WarmVmapShadow",
            Mesh = plainTri,
            MaterialOverride = _shadowMaterial ??= new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
        };
        list.Add(vmapShadowWarm);
        enh.Add(vmapShadowWarm);

        // Baked vertex world shader (Legacy mode only — never rendered in Enhanced Lighting PostFx viewports):
        // opaque runs in VmapSolid (CastShadow=Off); masked runs in VmapPierced (CastShadow=DoubleSided).
        var bakedMat = new ShaderMaterial { Shader = EditorWorldShader.Instance };
        bakedMat.SetShaderParameter(EditorWorldShader.NormalStrengthParam, 1f);
        AddMesh("WarmEditorBakedWorld", bakedTri, bakedMat);
        var bakedMaskedMat = new ShaderMaterial { Shader = EditorWorldShader.MaskedInstance };
        bakedMaskedMat.SetShaderParameter(EditorWorldShader.NormalStrengthParam, 1f);
        AddMesh("WarmEditorBakedWorldMasked", bakedTri, bakedMaskedMat, doubleSidedShadow: true);
        AddMesh("WarmEditorMegaBaked", megaBakedTri, new ShaderMaterial { Shader = EditorWorldShader.MegaBatchInstance });
        AddMesh("WarmEditorMegaBakedMasked", megaBakedTri, new ShaderMaterial { Shader = EditorWorldShader.MegaBatchMaskedInstance }, doubleSidedShadow: true);
        AddMesh("WarmEditorBakedOverlayMix", bakedTri, new ShaderMaterial { Shader = EditorWorldShader.OverlayInstance(VmapBlend.Alpha) });
        AddMesh("WarmEditorBakedOverlayAdd", bakedTri, new ShaderMaterial { Shader = EditorWorldShader.OverlayInstance(VmapBlend.Add) });
        AddMesh("WarmEditorBakedOverlayMul", bakedTri, new ShaderMaterial { Shader = EditorWorldShader.OverlayInstance(VmapBlend.Multiply) });

        // Lightmap atlas world shader (opaque + masked) + mega-batch atlas shaders (Enhanced Lighting + Lightmap Atlas mode).
        // Runtime uniforms (has_deluxemap, map_lighting, normal_strength) do not alter Vulkan PSO keys, so
        // warm each unique Shader + vertex-format + shadow combination once. Skipped on Legacy Baked editor boot
        // (warmed on demand if the mapper switches to Enhanced Lighting or Lightmap Atlas) to avoid multiplying
        // cold/warm Vulkan pipeline compilations across unused post-process/shadow states.
        var warmTex = ImageTexture.CreateFromImage(Image.CreateEmpty(2, 2, false, Image.Format.Rgba8));
        if (includeEnhanced)
        {
            foreach (bool masked in new[] { false, true })
            {
                var atlasMat = new ShaderMaterial
                {
                    Shader = masked ? EditorWorldShader.LightmapAtlasMaskedInstance : EditorWorldShader.LightmapAtlasInstance,
                };
                atlasMat.SetShaderParameter(EditorWorldShader.AlbedoTexParam, warmTex);
                atlasMat.SetShaderParameter(EditorWorldShader.NormalTexParam, warmTex);
                atlasMat.SetShaderParameter(EditorWorldShader.GlowTexParam, warmTex);
                atlasMat.SetShaderParameter(EditorWorldShader.LightmapTexParam, warmTex);
                atlasMat.SetShaderParameter(EditorWorldShader.DeluxemapTexParam, warmTex);
                atlasMat.SetShaderParameter(EditorWorldShader.HasDeluxemapParam, true);
                atlasMat.SetShaderParameter(MapLightingParam, true);
                atlasMat.SetShaderParameter(EditorWorldShader.NormalStrengthParam, 1f);
                AddMesh($"WarmEditorAtlasWorld_{(masked ? "M" : "O")}", atlasTri, atlasMat, doubleSidedShadow: masked, enhanced: true);
            }

            foreach (bool masked in new[] { false, true })
            {
                var megaAtlasMat = new ShaderMaterial
                {
                    Shader = masked ? EditorWorldShader.MegaBatchAtlasMaskedInstance : EditorWorldShader.MegaBatchAtlasInstance,
                };
                megaAtlasMat.SetShaderParameter("albedo_arr", EditorWorldMegaBatch.DummyBlackArray);
                megaAtlasMat.SetShaderParameter("normal_arr", EditorWorldMegaBatch.DummyNormalArray);
                megaAtlasMat.SetShaderParameter("glow_arr", EditorWorldMegaBatch.DummyBlackArray);
                megaAtlasMat.SetShaderParameter(EditorWorldShader.LightmapTexParam, warmTex);
                megaAtlasMat.SetShaderParameter(EditorWorldShader.DeluxemapTexParam, warmTex);
                megaAtlasMat.SetShaderParameter(EditorWorldShader.HasDeluxemapParam, true);
                megaAtlasMat.SetShaderParameter(MapLightingParam, true);
                AddMesh($"WarmEditorMegaAtlas_{(masked ? "M" : "O")}", megaAtlasTri, megaAtlasMat, doubleSidedShadow: masked, enhanced: true);
            }
            AddMesh("WarmEditorAtlasOverlayMix", atlasTri, new ShaderMaterial { Shader = EditorWorldShader.LightmapAtlasOverlayInstance(VmapBlend.Alpha) }, enhanced: true);
            AddMesh("WarmEditorAtlasOverlayAdd", atlasTri, new ShaderMaterial { Shader = EditorWorldShader.LightmapAtlasOverlayInstance(VmapBlend.Add) }, enhanced: true);
            AddMesh("WarmEditorAtlasOverlayMul", atlasTri, new ShaderMaterial { Shader = EditorWorldShader.LightmapAtlasOverlayInstance(VmapBlend.Multiply) }, enhanced: true);
        }

        // Blend-map overlay shaders.
        AddMesh("WarmEditorBlendBaked", bakedTri, new ShaderMaterial { Shader = EditorBlendShader.BakedInstance(VmapBlend.Vertex) });
        if (includeEnhanced || includeUnbakedStd)
            AddMesh("WarmEditorBlendLit", atlasTri, new ShaderMaterial { Shader = EditorBlendShader.LitInstance(VmapBlend.Vertex) }, enhanced: includeEnhanced);
        if (includeEnhanced)
        {
            AddMesh("WarmEditorBlendAtlas", atlasTri, new ShaderMaterial { Shader = EditorBlendShader.LightmapAtlasInstance(VmapBlend.Vertex) }, enhanced: true);

            // Display-space world fill shader variants (opaque, cutout, translucent) used while Enhanced atlas builds.
            ShaderMaterial displayOpaque = DisplayWorldMaterial(default, null, 0f, metal: false);
            ShaderMaterial displayMetal = DisplayWorldMaterial(default, null, 0f, metal: true);
            ShaderMaterial displayCutout = DisplayWorldMaterial(new AssetSystem.LightmapDiffuse { AlphaCutoff = 0.5f }, null, 0f, metal: false);
            ShaderMaterial displayCutoutMetal = DisplayWorldMaterial(new AssetSystem.LightmapDiffuse { AlphaCutoff = 0.5f }, null, 0f, metal: true);
            ShaderMaterial displayTrans = DisplayWorldMaterial(new AssetSystem.LightmapDiffuse { Translucent = true }, null, 0f, metal: false);
            AddMesh("WarmEditorDisplayFillOpaque", plainTri, displayOpaque, enhanced: true);
            AddMesh("WarmEditorDisplayFillMetal", plainTri, displayMetal, enhanced: true);
            AddMesh("WarmEditorDisplayFillCutout", plainTri, displayCutout, doubleSidedShadow: true, enhanced: true);
            AddMesh("WarmEditorDisplayFillCutoutMetal", plainTri, displayCutoutMetal, doubleSidedShadow: true, enhanced: true);
            AddMesh("WarmEditorDisplayFillTrans", plainTri, displayTrans, enhanced: true);
        }

        // Generic UnlitOverlay additive/env fallbacks: skipped when a preloaded document already warms its exact
        // UnlitOverlay shaders via BuildEditorDocumentOverlayWarmups().
        if (!hasPreloadedDoc)
        {
            foreach (string cullMode in new[] { "cull_back", "cull_disabled" })
            {
                var addFlat = new ShaderMaterial
                {
                    Shader = ShaderCompiler.SharedShader(
                        $"shader_type spatial;\nrender_mode unshaded, blend_add, depth_draw_never, {cullMode};\n"
                        + "uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;\n"
                        + "void fragment() {\n    vec2 uv = UV;\n    ALBEDO = texture(albedo_tex, uv).rgb;\n}\n"),
                };
                var addEnv = new ShaderMaterial
                {
                    Shader = ShaderCompiler.SharedShader(
                        $"shader_type spatial;\nrender_mode unshaded, blend_add, depth_draw_never, {cullMode};\n"
                        + "uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;\n"
                        + "void fragment() {\n    vec3 away = (INV_VIEW_MATRIX * vec4(reflect(-VIEW, NORMAL), 0.0)).xyz;\n"
                        + "    vec2 uv = 0.5 - 0.5 * away.zy;\n    ALBEDO = texture(albedo_tex, uv).rgb;\n}\n"),
                };
                var addAlpha = new ShaderMaterial
                {
                    Shader = ShaderCompiler.SharedShader(
                        $"shader_type spatial;\nrender_mode unshaded, blend_add, depth_draw_never, {cullMode};\n"
                        + "uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic;\n"
                        + "void fragment() {\n    vec2 uv = UV;\n    vec4 texel = texture(albedo_tex, uv);\n    ALBEDO = texel.rgb;\n    ALPHA = texel.a;\n}\n"),
                };
                AddMesh($"WarmUnlitAddPlain_{cullMode}", plainTri, addFlat, enhanced: includeEnhanced);
                AddMesh($"WarmUnlitEnvPlain_{cullMode}", plainTri, addEnv, enhanced: includeEnhanced);
                AddMesh($"WarmUnlitAlphaPlain_{cullMode}", plainTri, addAlpha, enhanced: includeEnhanced);
                if (includeEnhanced)
                {
                    AddMesh($"WarmUnlitAddAtlas_{cullMode}", atlasTri, addFlat, enhanced: true);
                    AddMesh($"WarmUnlitEnvAtlas_{cullMode}", atlasTri, addEnv, enhanced: true);
                    AddMesh($"WarmUnlitAlphaAtlas_{cullMode}", atlasTri, addAlpha, enhanced: true);
                }
            }
        }

        // StandardMaterial3D fallback surfaces: keep the cutout, alpha, and multiply-emission variants even in
        // Legacy Baked mode because block surfaces (EditorBlockWorld / EditorMaterial) can still draw with them.
        // Only gate the unbaked-only normal/no-tex variants behind includeUnbakedStd (and atlas variants behind includeEnhanced).
        var dummyTex = warmTex;
        const BaseMaterial3D.TextureFilterEnum aniso = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
        var stdUnshaded = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex };
        var stdLit = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex };
        var stdLitEmit = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, EmissionEnabled = true, EmissionTexture = dummyTex, EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply };
        var stdLitCutout = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var stdLitCutoutEmit = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled, EmissionEnabled = true, EmissionTexture = dummyTex, EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply };
        var stdLitAlpha = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.Alpha };
        var stdLitAlphaEmit = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, EmissionEnabled = true, EmissionTexture = dummyTex, EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply };
        var stdCutout = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var stdAlpha = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, Transparency = BaseMaterial3D.TransparencyEnum.Alpha };

        AddMesh("WarmEditorStdUnshaded", plainTri, stdUnshaded);
        AddMesh("WarmEditorStdLit", plainTri, stdLit);
        AddMesh("WarmEditorStdLitEmit", plainTri, stdLitEmit);
        AddMesh("WarmEditorStdLitCutout", plainTri, stdLitCutout, doubleSidedShadow: true);
        AddMesh("WarmEditorStdLitCutoutEmit", plainTri, stdLitCutoutEmit, doubleSidedShadow: true);
        AddMesh("WarmEditorStdLitAlpha", plainTri, stdLitAlpha);
        AddMesh("WarmEditorStdLitAlphaEmit", plainTri, stdLitAlphaEmit);
        AddMesh("WarmEditorStdCutout", plainTri, stdCutout, doubleSidedShadow: true);
        AddMesh("WarmEditorStdAlpha", plainTri, stdAlpha);
        if (includeEnhanced)
        {
            AddMesh("WarmEditorStdLitAtlas", atlasTri, stdLit);
            AddMesh("WarmEditorStdLitEmitAtlas", atlasTri, stdLitEmit);
        }
        if (includeUnbakedStd)
        {
            var stdUnshadedNoTex = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Roughness = 0.9f, TextureFilter = aniso, AlbedoColor = new Color(0.55f, 0.55f, 0.58f) };
            var stdLitNoTex = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoColor = new Color(0.55f, 0.55f, 0.58f) };
            var stdLitNorm = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, NormalEnabled = true, NormalTexture = dummyTex };
            var stdLitNormEmit = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel, Roughness = 0.9f, TextureFilter = aniso, AlbedoTexture = dummyTex, NormalEnabled = true, NormalTexture = dummyTex, EmissionEnabled = true, EmissionTexture = dummyTex, EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply };

            AddMesh("WarmEditorStdUnshadedNoTex", plainTri, stdUnshadedNoTex);
            AddMesh("WarmEditorStdLitNoTex", plainTri, stdLitNoTex);
            AddMesh("WarmEditorStdLitNorm", plainTanTri, stdLitNorm);
            AddMesh("WarmEditorStdLitNormEmit", plainTanTri, stdLitNormEmit);
        }

        // Gizmo overlay (NoDepthTest, vertex colors) and ortho wireframe (DepthTest, uniform AlbedoColor).
        AddMesh("WarmEditorLineOverlay", lineMesh, EditorGizmos.LineMaterial(depthTest: false), enhanced: includeEnhanced);
        var wireWarmMat = EditorGizmos.LineMaterial(depthTest: true);
        wireWarmMat.VertexColorUseAsAlbedo = false;
        AddMesh("WarmEditorLineWireframe", wireLineMesh, wireWarmMat, enhanced: includeEnhanced);

        return list;
    }

    /// <summary>Warm the current document's exact map-specific <see cref="UnlitOverlay"/> shaders (including
    /// any per-shader <c>tcMod</c> scroll/turb/scale GLSL) on <c>plainTri</c> (and <c>atlasTri</c> when
    /// <paramref name="includeAtlas"/> is true) so entering the editor compiles zero mid-session SURFACE pipelines.</summary>
    public static List<Node3D> BuildEditorDocumentOverlayWarmups(VmapDocument doc, AssetSystem assets, bool includeAtlas = true)
    {
        var list = new List<Node3D>();
        var matNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int b = 0; b < doc.Brushes.Count; b++)
        {
            var faces = doc.Brushes[b].Faces;
            for (int f = 0; f < faces.Count; f++)
                if (!string.IsNullOrEmpty(faces[f].Material))
                    matNames.Add(faces[f].Material);
        }
        for (int p = 0; p < doc.Patches.Count; p++)
            if (!string.IsNullOrEmpty(doc.Patches[p].Material))
                matNames.Add(doc.Patches[p].Material);
        if (matNames.Count == 0)
            return list;

        var seenShaders = new HashSet<ulong>();
        var seenStdKeys = new HashSet<int>();
        ArrayMesh? plainTri = null, atlasTri = null;
        void EnsureTris()
        {
            if (plainTri is not null)
                return;
            var triVerts = new Vector3[] { new(-16f, -16f, 0f), new(16f, -16f, 0f), new(-16f, 16f, 0f) };
            var triNorms = new Vector3[] { Vector3.Back, Vector3.Back, Vector3.Back };
            var triTans = new float[] { 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f };
            var triUvs = new Vector2[] { Vector2.Zero, Vector2.Right, Vector2.Down };
            var triIdx = new int[] { 0, 1, 2, 0, 2, 1 };

            plainTri = new ArrayMesh();
            var pArr = new Godot.Collections.Array();
            pArr.Resize((int)Mesh.ArrayType.Max);
            pArr[(int)Mesh.ArrayType.Vertex] = triVerts;
            pArr[(int)Mesh.ArrayType.Normal] = triNorms;
            pArr[(int)Mesh.ArrayType.TexUV] = triUvs;
            pArr[(int)Mesh.ArrayType.Index] = triIdx;
            plainTri.AddSurfaceKept(Mesh.PrimitiveType.Triangles, pArr);

            atlasTri = new ArrayMesh();
            var aArr = new Godot.Collections.Array();
            aArr.Resize((int)Mesh.ArrayType.Max);
            aArr[(int)Mesh.ArrayType.Vertex] = triVerts;
            aArr[(int)Mesh.ArrayType.Normal] = triNorms;
            aArr[(int)Mesh.ArrayType.Tangent] = triTans;
            aArr[(int)Mesh.ArrayType.TexUV] = triUvs;
            aArr[(int)Mesh.ArrayType.TexUV2] = triUvs;
            aArr[(int)Mesh.ArrayType.Index] = triIdx;
            atlasTri.AddSurfaceKept(Mesh.PrimitiveType.Triangles, aArr);
        }

        // StandardMaterial3D feature variants are already warmed in BuildEditorShaderWarmupInstances();
        // here we warm only the map-specific custom UnlitOverlay shaders (per-shader tcMod GLSL).
        foreach (string name in matNames)
        {
            if (UnlitOverlay(assets, name) is { } mat)
            {
                ulong sid = mat is ShaderMaterial sm && sm.Shader is not null ? sm.Shader.GetInstanceId() : mat.GetInstanceId();
                if (seenShaders.Add(sid))
                {
                    EnsureTris();
                    int idx = seenShaders.Count;
                    list.Add(new MeshInstance3D { Name = $"WarmDocOverlayPlainOff_{idx}", Mesh = plainTri!, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
                    if (includeAtlas)
                        list.Add(new MeshInstance3D { Name = $"WarmDocOverlayAtlasOff_{idx}", Mesh = atlasTri!, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
                }
            }
        }
        return list;
    }

    private static void DisposeTextures(List<ImageTexture> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (GodotObject.IsInstanceValid(list[i]))
                list[i].Dispose();
        list.Clear();
    }

    /// <summary>Drop cached materials and live blend/lightmap atlas textures (called when a session closes so textures are not pinned forever).</summary>
    public static void ClearMaterialCache()
    {
        EditorMaterials.Clear();
        BareMetal.Clear();
        VmapLiquids.ClearSurfaceMaterials();
        EditorWorldMegaBatch.ClearPlanCache();
        _blendAtlas = null;
        _blendScratch = null;
        ClearLiveWorld();
        DisposeTextures(_blendPages);
        DisposeTextures(_lightmapPages);
        DisposeTextures(_deluxemapPages);
        _activeLightmapAtlas = null;
        _lightmapAtlasEncodeRange = EditorWorldShader.BakedColorRange;
        _lightmapAtlasGeneration++;
        UnbakedAmbientFallback = false;
        UnbakedAmbientFloor = DefaultUnbakedAmbientFloor;
    }

    /// <summary>
    /// Per-(cell, material stack) vertex accumulator. Vertices are re-indexed as triangles are added, because a
    /// source surface's vertices are shared across cells and each cell needs its own compact buffer.
    /// </summary>
    private sealed class CellSurface
    {
        private readonly Dictionary<int, int> _remap = new();
        private VmapSurface? _mapSource;

        public CellSurface(
            string material, string stackKey, IReadOnlyList<VmapFaceLayer> extraLayers,
            int blendAtlasPage = -1, int lightmapAtlasPage = -1)
        {
            Material = material;
            StackKey = stackKey;
            ExtraLayers = extraLayers;
            BlendAtlasPage = blendAtlasPage;
            LightmapAtlasPage = lightmapAtlasPage;
        }

        public string Material { get; }
        public string StackKey { get; }
        public IReadOnlyList<VmapFaceLayer> ExtraLayers { get; }
        public int BlendAtlasPage { get; }
        public int LightmapAtlasPage { get; }
        public List<Vector3> Positions { get; } = new();
        public List<Vector3> Normals { get; } = new();
        public List<Vector2> Uvs { get; } = new();
        public List<Vector2> BlendUvs { get; } = new();
        public List<Vector2> LightmapUvs { get; } = new();
        public List<Color> Colors { get; } = new();
        public List<int> Indices { get; } = new();

        /// <summary>The face each run of vertices came from, as in <see cref="VmapSurface.Sources"/>.</summary>
        public List<(int FirstVertex, int BrushId, int FaceIndex)> Sources { get; } = new();

        public (int BrushId, int FaceIndex) SourceOf(int vertex) => VmapSurface.SourceOf(Sources, vertex);

        public void AddTriangle(VmapSurface source, int i0, int i1, int i2)
        {
            Indices.Add(Map(source, i0));
            Indices.Add(Map(source, i1));
            Indices.Add(Map(source, i2));
        }

        /// <summary>Triangles waiting to be cut to the light grid.</summary>
        public List<(VmapSurface Source, int I0, int I1, int I2)> Uncut = [];

        private float[]? _tangents;

        /// <summary>Work the tangents out ahead of <see cref="Pack"/>, which runs on the main thread.</summary>
        public void PrepareTangents() => _tangents = BuildTangents();

        // Vertices already made for the source surface being cut. A grid corner is reached by about six triangles,
        // and one vertex for all of them is what keeps a large map's build time and memory in hand.
        private readonly Dictionary<(int, int, int, int, int, int, int), int> _cut = new();
        private VmapSurface? _cutSource;
        private (int BrushId, int FaceIndex) _cutFace;
        private bool _cutMirrored;

        /// <summary>Begin the source triangle at <paramref name="vertex"/>: its cut corners are shared with earlier
        /// triangles of the same face, but never across a mirrored texture, where one tangent cannot serve both sides.
        /// </summary>
        public void BeginCut(VmapSurface source, int vertex, bool mirrored)
        {
            (int BrushId, int FaceIndex) face = source.SourceOf(vertex);
            if (!ReferenceEquals(source, _cutSource) || face != _cutFace)
                _cut.Clear();
            _cutSource = source;
            _cutFace = face;
            _cutMirrored = mirrored;
            MarkSource(face);
        }

        /// <summary>Vertices added from here on belong to <paramref name="face"/>.</summary>
        private void MarkSource((int BrushId, int FaceIndex) face)
        {
            if (Sources.Count > 0 && (Sources[^1].BrushId, Sources[^1].FaceIndex) == face)
                return;
            if (Sources.Count > 0 && Sources[^1].FirstVertex == Positions.Count)
                Sources.RemoveAt(Sources.Count - 1);
            Sources.Add((Positions.Count, face.BrushId, face.FaceIndex));
        }

        /// <summary>Release the baked-cut vertex deduplication dictionary immediately after cutting a cell so
        /// dense maps do not keep hundreds of cut dictionaries alive concurrently across Parallel.For.</summary>
        public void ClearCutTable()
        {
            _cut.Clear();
            _cut.TrimExcess();
            _cutSource = null;
        }

        /// <summary>Drop retained vertex tangents when no deferred bake, pending bake result, or recolor needs them.</summary>
        public void ReleaseTangentsIfIdle()
        {
            if (LightmapAtlasPage < 0 && !EditorLightBake.Deferred && !EditorLightBake.BakeBusy)
                _tangents = null;
        }

        /// <summary>Drop bake-only shading arrays once post-bake recolouring finishes on this cell.</summary>
        public void ReleaseTransientAfterRecolor()
        {
            if (ShadeNormals.Count > 0) { ShadeNormals.Clear(); ShadeNormals.TrimExcess(); }
            if (Dirt.Count > 0) { Dirt.Clear(); Dirt.TrimExcess(); }
            if (PerVertexAlbedos is not null) { PerVertexAlbedos.Clear(); PerVertexAlbedos = null; }
            if (LightmapAtlasPage < 0 && !EditorLightBake.BakeBusy)
                _tangents = null;
        }

        public ShaderMaterial? MegaBucketMaterial;
        public List<float>? MegaCustom1;
        public List<float>? MegaAlphaCutoffs;
        public List<float>? MegaTangents;
        public List<Color>? PerVertexAlbedos;
        private PrepackedArrays? _prepacked;
        public bool IsTrimmed { get; private set; }

        private sealed class PrepackedArrays
        {
            public bool Lit;
            public float EncodeRange;
            public int VertexCount;
            public int IndexCount;
            public uint CustomFormat;
            public Vector3[] Positions = Array.Empty<Vector3>();
            public Vector3[] Normals = Array.Empty<Vector3>();
            public Vector2[] Uvs = Array.Empty<Vector2>();
            public Vector2[]? Uv2;
            public Color[]? Colors;
            public float[]? Tangents;
            public float[]? Custom0;
            public float[]? Custom1;
            public int[] Indices = Array.Empty<int>();
        }

        public void AppendFromForMegaBatch(CellSurface src, EditorWorldMegaBatch.Slot slot, bool retainPerVertexAlbedo)
        {
            _prepacked = null;
            IsTrimmed = false;
            int vBase = Positions.Count;
            int vCount = src.Positions.Count;
            if (vCount == 0 || src.Indices.Count == 0)
                return;

            if (src.Sources.Count > 0)
            {
                Sources.EnsureCapacity(Sources.Count + src.Sources.Count);
                for (int i = 0; i < src.Sources.Count; i++)
                {
                    var s = src.Sources[i];
                    Sources.Add((s.FirstVertex + vBase, s.BrushId, s.FaceIndex));
                }
            }
            else if (Sources.Count > 0)
            {
                Sources.Add((vBase, 0, -1));
            }

            Positions.AddRange(src.Positions);
            Normals.AddRange(src.Normals);
            Vector2 uvScale = slot.UvScale;
            if (uvScale == Vector2.One)
            {
                Uvs.AddRange(src.Uvs);
            }
            else
            {
                Uvs.EnsureCapacity(Uvs.Count + vCount);
                for (int i = 0; i < vCount; i++)
                    Uvs.Add(src.Uvs[i] * uvScale);
            }
            if (src.LightmapUvs.Count == vCount)
                LightmapUvs.AddRange(src.LightmapUvs);
            if (src.Colors.Count > 0)
                Colors.AddRange(src.Colors);

            // Preserve ShadeNormals aligned across merged surfaces when any contributor has smoothed normals.
            if (src.ShadeNormals.Count == vCount || ShadeNormals.Count > 0)
            {
                if (ShadeNormals.Count < vBase)
                {
                    ShadeNormals.EnsureCapacity(vBase + vCount);
                    for (int i = ShadeNormals.Count; i < vBase; i++)
                        ShadeNormals.Add(Coords.ToQuake(Normals[i]));
                }
                if (src.ShadeNormals.Count == vCount)
                {
                    ShadeNormals.AddRange(src.ShadeNormals);
                }
                else
                {
                    for (int i = 0; i < vCount; i++)
                        ShadeNormals.Add(Coords.ToQuake(src.Normals[i]));
                }
            }

            if (LightmapAtlasPage < 0)
            {
                src.EnsureDeluxe();
                Deluxe.AddRange(src.Deluxe);
            }

            float[] srcTan = src._tangents ?? src.BuildTangents();
            src._tangents = null;
            MegaTangents!.AddRange(srcTan);

            List<float> c1 = MegaCustom1!;
            List<float> cuts = MegaAlphaCutoffs!;
            float lA = slot.AlbedoLayer, lN = slot.NormalLayer, lGw = slot.GlowLayer, gE = slot.GlowEnergy;
            float cutoff = slot.AlphaCutoff;
            c1.EnsureCapacity(c1.Count + vCount * 4);
            cuts.EnsureCapacity(cuts.Count + vCount);
            for (int i = 0; i < vCount; i++)
            {
                c1.Add(lA); c1.Add(lN); c1.Add(lGw); c1.Add(gE);
                cuts.Add(cutoff);
            }

            if (retainPerVertexAlbedo && PerVertexAlbedos is { } albList)
            {
                Color avg = src.AlbedoAverage;
                albList.EnsureCapacity(albList.Count + vCount);
                for (int i = 0; i < vCount; i++)
                    albList.Add(avg);
            }

            Indices.EnsureCapacity(Indices.Count + src.Indices.Count);
            for (int i = 0; i < src.Indices.Count; i++)
                Indices.Add(vBase + src.Indices[i]);

            // Release source lists immediately so folding large maps (e.g. catharsis) does not keep 2x
            // vertex data live simultaneously across all cells before Trim()/GC.
            src.Positions.Clear(); src.Positions.TrimExcess();
            src.Normals.Clear(); src.Normals.TrimExcess();
            src.Uvs.Clear(); src.Uvs.TrimExcess();
            src.Colors.Clear(); src.Colors.TrimExcess();
            src.Indices.Clear(); src.Indices.TrimExcess();
            src.ShadeNormals.Clear(); src.ShadeNormals.TrimExcess();
            src.Deluxe.Clear(); src.Deluxe.TrimExcess();
            src.Dirt.Clear(); src.Dirt.TrimExcess();
        }

        /// <summary>Worker-thread-safe list trim: compacts backing capacities without touching main-thread bake/recolor state.</summary>
        public void TrimForWorker()
        {
            _cut.Clear();
            _cut.TrimExcess();
            _cutSource = _mapSource = null;
            _remap.Clear();
            _remap.TrimExcess();
            Positions.TrimExcess();
            Normals.TrimExcess();
            Uvs.TrimExcess();
            BlendUvs.TrimExcess();
            LightmapUvs.TrimExcess();
            Colors.TrimExcess();
            Indices.TrimExcess();
            ShadeNormals.TrimExcess();
            Deluxe.TrimExcess();
            Dirt.TrimExcess();
            MegaCustom1?.TrimExcess();
            MegaAlphaCutoffs?.TrimExcess();
            MegaTangents?.TrimExcess();
            PerVertexAlbedos?.TrimExcess();
            IsTrimmed = true;
        }

        /// <summary>Forget the build's lookup tables and spare list capacity: the cell lives as long as the world.</summary>
        public void Trim()
        {
            // A cell lit from the atlas is packed again when a decoration covers some of its faces, and a cell
            // awaiting a deferred/background vertex bake or pending recolor is repacked by RecolorStep — keep tangents until then.
            if (LightmapAtlasPage < 0 && !ShouldRetainVertexTangents())
                _tangents = null;
            TrimForWorker();
        }

        /// <summary>
        /// Pre-pack all managed mesh attribute arrays (including HDR color encoding, Godot-space deluxe
        /// normalization, and tangent extraction) on a background worker thread so main-thread
        /// <see cref="Pack"/> submits directly to Godot with near-zero CPU time and allocation.
        /// </summary>
        public void PreparePackedBuffers(bool lit, float encodeRange)
        {
            if (Indices.Count == 0 || Positions.Count == 0)
                return;
            int vCount = Positions.Count;
            bool hasLightmapUvs = LightmapAtlasPage >= 0 && LightmapUvs.Count == vCount && LightmapUvs.Count > 0;
            bool hasBlendUvs = BlendAtlasPage >= 0 && BlendUvs.Count == vCount && BlendUvs.Count > 0;
            bool hasColors = !hasLightmapUvs && Colors.Count == vCount && Colors.Count > 0;

            uint customFmt = 0;
            Vector2[]? uv2 = null;
            Color[]? colors = null;
            float[]? tangents = null;
            float[]? custom0 = null;
            float[]? custom1 = null;

            if (hasLightmapUvs)
            {
                uv2 = LightmapUvs.ToArray();
                tangents = _tangents ??= (MegaTangents is { Count: > 0 } mt && mt.Count == vCount * 4
                    ? mt.ToArray()
                    : BuildTangents());
                if (MegaTangents is not null) { MegaTangents.Clear(); MegaTangents = null; }
                if (MegaCustom1 is { Count: > 0 } mc1 && mc1.Count == vCount * 4)
                {
                    custom0 = new float[vCount * 4];
                    List<float>? cuts = MegaAlphaCutoffs;
                    bool hasCuts = cuts is not null && cuts.Count == vCount;
                    for (int i = 0; i < vCount; i++)
                        custom0[i * 4 + 3] = hasCuts ? cuts![i] : 0f;
                    custom1 = mc1.ToArray();
                    customFmt |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom0
                        | ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }
                else if (hasBlendUvs)
                {
                    custom1 = new float[vCount * 2];
                    for (int i = 0; i < vCount; i++)
                    {
                        custom1[i * 2] = BlendUvs[i].X;
                        custom1[i * 2 + 1] = BlendUvs[i].Y;
                    }
                    customFmt |= ((uint)Mesh.ArrayCustomFormat.RgFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }
            }
            else if (hasBlendUvs)
            {
                uv2 = BlendUvs.ToArray();
            }

            if (hasColors)
            {
                colors = new Color[Colors.Count];
                float inv = 1f / encodeRange;
                for (int i = 0; i < Colors.Count; i++)
                {
                    Color c = Colors[i];
                    colors[i] = new Color(
                        MathF.Sqrt(Math.Clamp(c.R * inv, 0f, 1f)),
                        MathF.Sqrt(Math.Clamp(c.G * inv, 0f, 1f)),
                        MathF.Sqrt(Math.Clamp(c.B * inv, 0f, 1f)));
                }
                if (Deluxe.Count == vCount)
                {
                    custom0 = new float[vCount * 4];
                    List<float>? cuts = MegaAlphaCutoffs;
                    bool hasCuts = cuts is not null && cuts.Count == vCount;
                    for (int i = 0; i < vCount; i++)
                    {
                        Vector3 d = Coords.ToGodot(Deluxe[i]).Normalized();
                        custom0[i * 4] = d.X;
                        custom0[i * 4 + 1] = d.Y;
                        custom0[i * 4 + 2] = d.Z;
                        custom0[i * 4 + 3] = hasCuts ? cuts![i] : 1f;
                    }
                    customFmt |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom0;
                }
                if (MegaCustom1 is { Count: > 0 } mc1 && mc1.Count == vCount * 4)
                {
                    custom1 = mc1.ToArray();
                    customFmt |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }
                tangents = _tangents ?? (MegaTangents is { Count: > 0 } mt && mt.Count == vCount * 4
                    ? mt.ToArray()
                    : BuildTangents());
                if (MegaTangents is not null) { MegaTangents.Clear(); MegaTangents = null; }
            }
            else if (!hasLightmapUvs && lit && hasBlendUvs)
            {
                tangents = BuildTangents();
            }

            _prepacked = new PrepackedArrays
            {
                Lit = lit,
                EncodeRange = encodeRange,
                VertexCount = vCount,
                IndexCount = Indices.Count,
                CustomFormat = customFmt,
                Positions = Positions.ToArray(),
                Normals = Normals.ToArray(),
                Uvs = Uvs.ToArray(),
                Uv2 = uv2,
                Colors = colors,
                Tangents = tangents,
                Custom0 = custom0,
                Custom1 = custom1,
                Indices = Indices.ToArray(),
            };
        }

        /// <summary>
        /// Append one already-subdivided triangle with its own positions — the baked path, where vertices are
        /// generated rather than referenced, so they cannot be shared through the source index remap.
        /// </summary>
        public void AddBakedTriangle(
            (Vector3 P, Vector3 N, Vector2 Uv, Vector2 BlendUv, Color C) a,
            (Vector3 P, Vector3 N, Vector2 Uv, Vector2 BlendUv, Color C) b,
            (Vector3 P, Vector3 N, Vector2 Uv, Vector2 BlendUv, Color C) c,
            bool hasBlendUv)
        {
            foreach ((Vector3 P, Vector3 N, Vector2 Uv, Vector2 BlendUv, Color C) v in stackalloc[] { a, b, c })
            {
                var key = ((int)MathF.Round(v.P.X * 256f), (int)MathF.Round(v.P.Y * 256f),
                    (int)MathF.Round(v.P.Z * 256f), (int)MathF.Round(v.Uv.X * 4096f), (int)MathF.Round(v.Uv.Y * 4096f),
                    HashCode.Combine(MathF.Round(v.N.X * 256f), MathF.Round(v.N.Y * 256f), MathF.Round(v.N.Z * 256f)),
                    _cutMirrored ? 1 : 0);
                if (_cut.TryGetValue(key, out int shared))
                {
                    Indices.Add(shared);
                    continue;
                }
                _cut[key] = Positions.Count;
                Indices.Add(Positions.Count);
                Positions.Add(v.P);
                Normals.Add(v.N);
                Uvs.Add(v.Uv);
                if (hasBlendUv)
                    BlendUvs.Add(v.BlendUv);
                Colors.Add(v.C);
            }
        }

        private int Map(VmapSurface source, int sourceIndex)
        {
            // The world and an opening set apart from it can bring a surface each of one material.
            if (!ReferenceEquals(source, _mapSource))
                _remap.Clear();
            _mapSource = source;
            if (_remap.TryGetValue(sourceIndex, out int local))
                return local;

            local = Positions.Count;
            _remap[sourceIndex] = local;
            MarkSource(source.SourceOf(sourceIndex));

            Positions.Add(Coords.ToGodot(source.Positions[sourceIndex]));
            Normals.Add(Coords.ToGodot(source.Normals[sourceIndex]));
            NVec2 uv = source.Uvs[sourceIndex];
            Uvs.Add(new Vector2(uv.X, uv.Y));
            if (BlendAtlasPage >= 0 && sourceIndex < source.BlendUvs.Count)
            {
                NVec2 buv = source.BlendUvs[sourceIndex];
                BlendUvs.Add(new Vector2(buv.X, buv.Y));
            }
            if (LightmapAtlasPage >= 0 && sourceIndex < source.LightmapUvs.Count)
            {
                NVec2 lmuv = source.LightmapUvs[sourceIndex];
                LightmapUvs.Add(new Vector2(lmuv.X, lmuv.Y));
            }
            return local;
        }

        /// <summary>
        /// Fill every vertex colour from the light bake. Called on a worker thread — it touches only this
        /// cell's own lists and the bake's read-only indices.
        /// </summary>
        public void BakeColors()
        {
            _prepacked = null;
            IsTrimmed = false;
            // A face too big to cut up brings its corners without colours.
            while (Colors.Count < Positions.Count)
                Colors.Add(Godot.Colors.Black);

            // DEFERRED: hand these vertices to the background bake and show the retained lighting meanwhile.
            // The background bake reads them itself (Capture).
            if (EditorLightBake.Deferred || EditorLightBake.Resampling)
            {
                EnsureDeluxe();
                // Before the first bake finishes there is no light to read: the world is shown fully lit
                // (EditorLightBake.WorldUnlit) and these colours are filled when the bake lands.
                if (EditorLightBake.CacheReady)
                    ResampleColors();
                return;
            }

            if (Dirt.Count != Positions.Count)
            {
                Dirt.Clear();
                for (int i = 0; i < Positions.Count; i++)
                    Dirt.Add(1f);
            }

            EnsureDeluxe();
            for (int i = 0; i < Positions.Count; i++)
            {
                NVec3 p = Coords.ToQuake(Positions[i]);
                NVec3 n = ShadeNormal(i);
                Colors[i] = EditorLightBake.Sample(
                    p, n, Coords.ToQuake(Normals[i]), AlbedoAverage, out float dirt);
                Dirt[i] = dirt;
                Deluxe[i] = EditorLightBake.Resample(p, out NVec3 ld) is var _ && ld.LengthSquared() > 1e-8f
                    ? ld : n;
            }
        }

        /// <summary>Hand every vertex to the background bake. Runs on its worker: the lists it reads are final once
        /// the world is built.</summary>
        public void Capture(EditorLightBake.SampleSet set)
        {
            List<Color>? perVertAlb = PerVertexAlbedos;
            bool hasPerVert = perVertAlb is not null && perVertAlb.Count == Positions.Count;
            for (int i = 0; i < Positions.Count; i++)
                EditorLightBake.Capture(set,
                    Coords.ToQuake(Positions[i]), ShadeNormal(i), Coords.ToQuake(Normals[i]),
                    hasPerVert ? perVertAlb![i] : AlbedoAverage);
        }

        /// <summary>Per-vertex openness from the direct pass, reused so the bounce is occluded the same way.</summary>
        public readonly List<float> Dirt = new();

        /// <summary>
        /// Per-vertex normals for LIGHTING, phong-blended across adjacent faces (q3map_shadeAngle). Quake
        /// space, and separate from the mesh normals on purpose: the geometry is still faceted.
        /// </summary>
        public readonly List<NVec3> ShadeNormals = new();

        /// <summary>
        /// Per-vertex dominant light direction (Quake space) — the deluxemap. Rides in the mesh's CUSTOM0
        /// channel so the shader can shade a NORMAL-MAPPED pixel against it.
        /// </summary>
        public readonly List<NVec3> Deluxe = new();

        internal void EnsureDeluxe()
        {
            if (Deluxe.Count == Positions.Count)
                return;
            Deluxe.Clear();
            for (int i = 0; i < Positions.Count; i++)
                Deluxe.Add(ShadeNormal(i));
        }

        /// <summary>The lighting normal for vertex i — the smoothed one when there is one.</summary>
        private NVec3 ShadeNormal(int i) =>
            i < ShadeNormals.Count ? ShadeNormals[i] : Coords.ToQuake(Normals[i]);

        /// <summary>Average albedo of this cell's shader — the colour its bounce light carries.</summary>
        public Color AlbedoAverage = new(0.45f, 0.45f, 0.45f);

        /// <summary>
        /// Refill colours and deluxe directions from the retained bake, for a surface already on screen.
        /// The geometry has not moved, so the exact-position cache returns each vertex's own baked value.
        /// </summary>
        public void ResampleColors()
        {
            EnsureDeluxe();
            ResampleColorsRange(0, Positions.Count);
        }

        internal void ResampleColorsRange(int start, int endExclusive)
        {
            _prepacked = null;
            int limit = Math.Min(endExclusive, Positions.Count);
            for (int i = start; i < limit; i++)
            {
                NVec3 p = Coords.ToQuake(Positions[i]);
                Colors[i] = EditorLightBake.Resample(p, out NVec3 ld);
                if (ld.LengthSquared() > 1e-8f)
                    Deluxe[i] = ld;
            }
        }

        /// <summary>Add the bounce gather on top of the direct colours (worker-thread safe, own lists only).</summary>
        public void AddBounceColors()
        {
            _prepacked = null;
            for (int i = 0; i < Positions.Count; i++)
            {
                NVec3 p = Coords.ToQuake(Positions[i]);
                NVec3 n = ShadeNormal(i);
                Color bounce = EditorLightBake.SampleBounce(p, n);
                // Bounce is occluded by the SAME dirt the direct pass measured. Without this the indirect
                // pass floods exactly the enclosed corners dirt just darkened, and the depth cancels out.
                float d = i < Dirt.Count ? Dirt[i] : 1f;
                Color c = Colors[i];
                Colors[i] = new Color(c.R + bounce.R * d, c.G + bounce.G * d, c.B + bounce.B * d);
            }
        }

        private uint _customFormat;

        /// <summary>
        /// Per-vertex tangents from the UV parameterisation (Lengyel's method): accumulate each triangle's
        /// tangent weighted by its UV area, then orthonormalise against the vertex normal. Godot expects
        /// four floats per vertex, the fourth being the bitangent's handedness.
        /// </summary>
        private float[] BuildTangents()
        {
            var tan = new Vector3[Positions.Count];
            var bit = new Vector3[Positions.Count];

            for (int t = 0; t + 2 < Indices.Count; t += 3)
            {
                int i0 = Indices[t], i1 = Indices[t + 1], i2 = Indices[t + 2];
                Vector3 e1 = Positions[i1] - Positions[i0];
                Vector3 e2 = Positions[i2] - Positions[i0];
                Vector2 d1 = Uvs[i1] - Uvs[i0];
                Vector2 d2 = Uvs[i2] - Uvs[i0];

                float det = d1.X * d2.Y - d2.X * d1.Y;
                if (MathF.Abs(det) < 1e-12f)
                    continue;   // degenerate UVs carry no tangent frame
                float r = 1f / det;

                Vector3 tdir = (e1 * d2.Y - e2 * d1.Y) * r;
                Vector3 bdir = (e2 * d1.X - e1 * d2.X) * r;
                tan[i0] += tdir; tan[i1] += tdir; tan[i2] += tdir;
                bit[i0] += bdir; bit[i1] += bdir; bit[i2] += bdir;
            }

            var packed = new float[Positions.Count * 4];
            for (int i = 0; i < Positions.Count; i++)
            {
                Vector3 n = Normals[i];
                Vector3 t = tan[i] - n * n.Dot(tan[i]);            // Gram-Schmidt against the normal
                t = t.LengthSquared() > 1e-12f ? t.Normalized() : n.Cross(Vector3.Up).Normalized();
                if (t.LengthSquared() < 0.5f)
                    t = n.Cross(Vector3.Right).Normalized();       // the normal was parallel to up
                float w = n.Cross(t).Dot(bit[i]) < 0f ? -1f : 1f;
                packed[i * 4] = t.X;
                packed[i * 4 + 1] = t.Y;
                packed[i * 4 + 2] = t.Z;
                packed[i * 4 + 3] = w;
            }
            return packed;
        }

        public void Pack(ArrayMesh mesh, List<int>? indices = null)
        {
            PrepackedArrays? pre = _prepacked;
            _prepacked = null;
            if (indices is null && pre is not null
                && pre.Lit == Lit
                && pre.EncodeRange == EditorLightBake.EncodeRange
                && pre.VertexCount == Positions.Count
                && pre.IndexCount == Indices.Count)
            {
                _customFormat = pre.CustomFormat;
                using var fastArrays = new Godot.Collections.Array();
                fastArrays.Resize((int)Mesh.ArrayType.Max);
                fastArrays[(int)Mesh.ArrayType.Vertex] = pre.Positions;
                fastArrays[(int)Mesh.ArrayType.Normal] = pre.Normals;
                fastArrays[(int)Mesh.ArrayType.TexUV] = pre.Uvs;
                if (pre.Uv2 is not null)
                    fastArrays[(int)Mesh.ArrayType.TexUV2] = pre.Uv2;
                if (pre.Colors is not null)
                    fastArrays[(int)Mesh.ArrayType.Color] = pre.Colors;
                if (pre.Custom0 is not null)
                    fastArrays[(int)Mesh.ArrayType.Custom0] = pre.Custom0;
                if (pre.Custom1 is not null)
                    fastArrays[(int)Mesh.ArrayType.Custom1] = pre.Custom1;
                if (pre.Tangents is not null)
                {
                    fastArrays[(int)Mesh.ArrayType.Tangent] = pre.Tangents;
                    bool keepTan = (LightmapAtlasPage >= 0 && LightmapUvs.Count == Positions.Count && LightmapUvs.Count > 0)
                        || (pre.Colors is not null && ShouldRetainVertexTangents());
                    _tangents = keepTan ? pre.Tangents : null;
                }
                fastArrays[(int)Mesh.ArrayType.Index] = pre.Indices;
                mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, fastArrays, (Mesh.ArrayFormat)_customFormat);
                return;
            }

            _customFormat = 0;
            using var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = Positions.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = Normals.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = Uvs.ToArray();
            bool hasLightmapUvs = LightmapAtlasPage >= 0 && LightmapUvs.Count == Positions.Count && LightmapUvs.Count > 0;
            bool hasBlendUvs = BlendAtlasPage >= 0 && BlendUvs.Count == Positions.Count && BlendUvs.Count > 0;
            bool hasColors = !hasLightmapUvs && Colors.Count == Positions.Count && Colors.Count > 0;

            if (hasLightmapUvs)
            {
                // Atlas-lit surfaces place lightmap/deluxemap coordinates in UV2 and, when painted with an F2
                // blend map, carry blend-atlas UVs in CUSTOM1.xy so both atlases coexist cleanly.
                arrays[(int)Mesh.ArrayType.TexUV2] = LightmapUvs.ToArray();
                float[] tangents = _tangents ??= (MegaTangents is { Count: > 0 } mt && mt.Count == Positions.Count * 4
                    ? mt.ToArray()
                    : BuildTangents());
                arrays[(int)Mesh.ArrayType.Tangent] = tangents;
                if (MegaTangents is not null) { MegaTangents.Clear(); MegaTangents = null; }
                if (MegaCustom1 is { Count: > 0 } mc1 && mc1.Count == Positions.Count * 4)
                {
                    var custom0 = new float[Positions.Count * 4];
                    List<float>? cuts = MegaAlphaCutoffs;
                    bool hasCuts = cuts is not null && cuts.Count == Positions.Count;
                    for (int i = 0; i < Positions.Count; i++)
                        custom0[i * 4 + 3] = hasCuts ? cuts![i] : 0f;
                    arrays[(int)Mesh.ArrayType.Custom0] = custom0;
                    arrays[(int)Mesh.ArrayType.Custom1] = mc1.ToArray();
                    _customFormat |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom0
                        | ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }
                else if (hasBlendUvs)
                {
                    var blendCustom = new float[Positions.Count * 2];
                    for (int i = 0; i < Positions.Count; i++)
                    {
                        blendCustom[i * 2] = BlendUvs[i].X;
                        blendCustom[i * 2 + 1] = BlendUvs[i].Y;
                    }
                    arrays[(int)Mesh.ArrayType.Custom1] = blendCustom;
                    _customFormat |= ((uint)Mesh.ArrayCustomFormat.RgFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }
            }
            else if (hasBlendUvs)
            {
                arrays[(int)Mesh.ArrayType.TexUV2] = BlendUvs.ToArray();
            }

            if (hasColors)
            {
                // The mesh COLOR channel is stored 8-bit and CLAMPED to [0,1] — and baked light is not: a
                // fixture-adjacent vertex routinely carries 2-6. Packed raw, everything bright saturates to
                // flat white and every downstream knob appears dead (measured: three different bounce
                // calibrations produced identical statistics to the hundredth). Store at 1/RANGE and let the
                // shader expand: a poor man's HDR vertex lightmap.
                var packed = new Color[Colors.Count];
                float inv = 1f / EditorLightBake.EncodeRange;
                float Enc(float v) => MathF.Sqrt(Math.Clamp(v * inv, 0f, 1f));
                for (int i = 0; i < Colors.Count; i++)
                {
                    Color c = Colors[i];
                    packed[i] = new Color(Enc(c.R), Enc(c.G), Enc(c.B));
                }
                arrays[(int)Mesh.ArrayType.Color] = packed;

                // Deluxe direction in CUSTOM0 (plus optional per-vertex alpha cutoff in CUSTOM0.w for mega-batches),
                // converted to Godot space to match the shader's world basis.
                if (Deluxe.Count == Positions.Count)
                {
                    var custom = new float[Positions.Count * 4];
                    List<float>? cuts = MegaAlphaCutoffs;
                    bool hasCuts = cuts is not null && cuts.Count == Positions.Count;
                    for (int i = 0; i < Positions.Count; i++)
                    {
                        Vector3 d = Coords.ToGodot(Deluxe[i]).Normalized();
                        custom[i * 4] = d.X;
                        custom[i * 4 + 1] = d.Y;
                        custom[i * 4 + 2] = d.Z;
                        custom[i * 4 + 3] = hasCuts ? cuts![i] : 1f;
                    }
                    arrays[(int)Mesh.ArrayType.Custom0] = custom;
                    _customFormat |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom0;
                }

                if (MegaCustom1 is { Count: > 0 } mc1 && mc1.Count == Positions.Count * 4)
                {
                    arrays[(int)Mesh.ArrayType.Custom1] = mc1.ToArray();
                    _customFormat |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom1;
                }

                // Tangents, because a normal map without them has no frame to be expressed in — the deluxe
                // term would then shade every pixel against the flat normal and change nothing.
                // Retain _tangents while a deferred/background bake is pending so RecolorStep never stalls the
                // main thread recomputing tangents synchronously for hundreds of thousands of vertices.
                float[] tangents = _tangents ?? (MegaTangents is { Count: > 0 } mt && mt.Count == Positions.Count * 4
                    ? mt.ToArray()
                    : BuildTangents());
                arrays[(int)Mesh.ArrayType.Tangent] = tangents;
                bool keepTangents = ShouldRetainVertexTangents();
                _tangents = keepTangents ? tangents : null;
                // Always drop MegaTangents once extracted into _tangents so we never retain duplicate tangent buffers.
                if (MegaTangents is not null)
                {
                    MegaTangents.Clear();
                    MegaTangents = null;
                }
            }
            else if (!hasLightmapUvs && Lit && hasBlendUvs)
            {
                // Real-time lit blend overlays sample NORMAL_MAP, so provide an orthonormal tangent frame.
                arrays[(int)Mesh.ArrayType.Tangent] = BuildTangents();
            }
            arrays[(int)Mesh.ArrayType.Index] = (indices ?? Indices).ToArray();
            // The custom channel's FORMAT has to be declared in the surface flags or the attribute is
            // silently dropped — the mesh builds fine and the shader reads zeros.
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, (Mesh.ArrayFormat)_customFormat);
        }
    }
}
