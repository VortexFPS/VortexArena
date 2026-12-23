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
        VmapLightmapAtlas? lightmapAtlas = null, bool runtime = false)
    {
        Lit = lit;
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
            bakedBlobAtlas = VmapLightmapAtlas.Deserialize(lmBlob);
        }

        VmapLightmapAtlas? requestedAtlas = lit ? (lightmapAtlas ?? options?.LightmapAtlas ?? bakedBlobAtlas) : null;
        VmapLightmapAtlas? activeAtlas = requestedAtlas is { IsEmpty: false, HasLightmapPages: true } ? requestedAtlas : null;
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
        _coveredVisible = true;
        _livePortalCells.Clear();
        _liveWorldRoot = root;
        RecolorRemaining = 0;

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
            RecordPortalCells(surface);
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
                if (EditorLightBake.Deferred)
                    EditorLightBake.CaptureLater(set => { foreach (CellSurface cs in bakeCells) cs.Capture(set); });
                EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());

                // Radiosity's shoot/gather, once: what the direct pass RECEIVED becomes virtual emitters, and a
                // second pass adds their glow. This is what keeps traced shadows from being pitch black.
                if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                    EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());

                // Retain the finished light in world space so the next EDIT can resample it instead of paying
                // for a bake. Only a real bake refills this — a resampled build must not overwrite its own source.
                if (!wasResampled)
                {
                    EditorLightBake.CacheReset();
                    foreach (CellSurface cs in bakeCells)
                        for (int i = 0; i < cs.Positions.Count; i++)
                            EditorLightBake.CacheStore(Coords.ToQuake(cs.Positions[i]), cs.Colors[i]);
                }
            }
        }

        // Deterministic node order so two builds of the same document produce an identical tree.
        foreach ((int X, int Y, int Z) key in cells.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z))
            BuildAndAttachCellNode(root, key, cells[key], assets, lit, LiveCells, _liveCellNodes);

        if (portalRoot.GetChildCount() > 0)
            root.AddChild(portalRoot);
        else
            portalRoot.QueueFree();

        if (VmapLiquids.Volumes(doc, assets, surfaces) is { } liquids)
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

        // If any dirty cell overlaps an existing portal/warpzone node, fall back so PortalRenderer rebinds cleanly.
        if (_livePortalCells.Count > 0)
        {
            foreach ((int X, int Y, int Z) cell in dirtyCells)
                if (_livePortalCells.Contains(cell))
                    return false;
        }

        IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfacesForCells(
            doc, options, dirtyCells, CellSize);

        // If any newly generated surface in the dirty region is a portal/warpzone surface, fall back to BuildMap.
        for (int i = 0; i < surfaces.Count; i++)
        {
            string mat = surfaces[i].Material;
            if (IsPortalCameraShader(assets, mat) || IsWarpzoneDecorShader(assets, mat))
                return false;
            // The light around a pool and the view inside it are built from the pool as a whole.
            if (VmapLiquids.KindOf(assets, mat) != LiquidKind.None)
                return false;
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
            if (!repainted || !MapInterpreter.IsPaintedMark(surfaces[i].Material))
                VmapGeometryBuilder.BucketSurfaceTriangles(cells, surfaces[i], CellSize, createCell, addTriangle);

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
                    cell.PrepareTangents();
                });
            }
        }

        if (baked && PhongShading && cells.Count > 0)
            SmoothShadingNormals(cells, assets);

        if (baked && cells.Count > 0)
        {
            var bakeCells = new List<CellSurface>();
            foreach (Dictionary<string, CellSurface> byMat in cells.Values)
                bakeCells.AddRange(byMat.Values);
            if (bakeCells.Count > 0)
            {
                EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());
                if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                    EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());
            }
        }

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

        LiveCells.RemoveAll(entry => dirtyCells.Contains(entry.Key));

        // Attach fresh cell nodes ONLY for occupied dirty cells, keeping deterministic order.
        foreach ((int X, int Y, int Z) key in cells.Keys.OrderBy(k => k.X).ThenBy(k => k.Y).ThenBy(k => k.Z))
        {
            if (!dirtyCells.Contains(key))
                continue;
            BuildAndAttachCellNode(worldRoot, key, cells[key], assets, lit, LiveCells, _liveCellNodes);
        }

        // Keep an in-progress post-bake recolor valid after LiveCells changed.
        if (RecolorRemaining > 0)
            RecolorTotal = RecolorRemaining = LiveCells.Count;

        return true;
    }

    /// <summary>Drop live cell-node references when leaving the editor world without freeing cached materials.</summary>
    public static void ClearLiveWorld()
    {
        _liveWorldRoot = null;
        _liveCellNodes.Clear();
        _livePortalCells.Clear();
        LiveCells.Clear();
        RecolorRemaining = 0;
        RecolorTotal = 0;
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
        var points = new List<Vector3>();
        var corners = new List<int>();

        foreach (string stackKey in byStack.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            CellSurface cell = byStack[stackKey];
            if (cell.Indices.Count == 0)
                continue;
            Material material = LayeredMaterial(
                assets, cell.Material, cell.ExtraLayers, cell.StackKey, cell.BlendAtlasPage, cell.LightmapAtlasPage);
            bool plain = ThrowsWholeShadow(material);
            CellPart part = plain ? solid : ReadsScreen(material) ? liquid : pierced;
            part.Cells.Add(cell);
            part.Materials.Add(material);
            if (!plain)
                continue;
            int first = points.Count;
            points.AddRange(cell.Positions);
            foreach (int index in cell.Indices)
                corners.Add(first + index);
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
        foreach (CellSurface cell in byStack.Values)
            cell.Trim();
        if (corners.Count > 0)
        {
            using var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = points.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = corners.ToArray();
            var mesh = new ArrayMesh();
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
            node.AddChild(new MeshInstance3D
            {
                Name = "VmapShadow",
                Mesh = mesh,
                MaterialOverride = _shadowMaterial ??= new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Layers = Lit ? EditorLighting.WorldLayerMask : 1u,
            });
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

    private static void RecordPortalCells(VmapSurface surface, HashSet<(int X, int Y, int Z)>? target = null)
    {
        HashSet<(int X, int Y, int Z)> dst = target ?? _livePortalCells;
        for (int i = 0; i + 2 < surface.Indices.Count; i += 3)
        {
            NVec3 p0 = surface.Positions[surface.Indices[i]];
            NVec3 p1 = surface.Positions[surface.Indices[i + 1]];
            NVec3 p2 = surface.Positions[surface.Indices[i + 2]];
            NVec3 lo = NVec3.Min(p0, NVec3.Min(p1, p2));
            NVec3 hi = NVec3.Max(p0, NVec3.Max(p1, p2));
            var region = new VmapDirtyRegion(lo, hi);
            region.TryAddCells(dst, CellSize, VmapIncrementalTracker.BoundaryPadding);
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

        var strip = new List<NVec3>(8);
        var strip2 = new List<NVec3>(8);
        var piece = new List<NVec3>(8);
        var final = new List<NVec3>(8);
        var tri = new List<NVec3> { a, b, c };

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

    /// <summary>Whether the current build wants lit materials; set by <see cref="BuildMap"/>.</summary>
    private static bool Lit;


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

    private static void SmoothShadingNormals(
        Dictionary<(int, int, int), Dictionary<string, CellSurface>> cells, AssetSystem assets)
    {
        // Only surfaces whose shader asks for smoothing need anything here: every other cell keeps no shading
        // normals and lights with its own (CellSurface.ShadeNormal).
        var smoothed = new List<(CellSurface Cell, float CosLimit)>();
        var all = new List<CellSurface>();
        foreach (Dictionary<string, CellSurface> byMat in cells.Values)
        foreach (CellSurface cell in byMat.Values)
        {
            if (cell.LightmapAtlasPage >= 0)
                continue;
            all.Add(cell);
            if (assets.GetShader(cell.Material.Replace('\\', '/')) is { ShadeAngle: > 0f } sh)
                smoothed.Add((cell, MathF.Cos(Mathf.DegToRad(Math.Clamp(sh.ShadeAngle, 0f, 180f)))));
        }
        if (smoothed.Count == 0)
            return;

        // The normals of ALL surfaces that meet at the corners of a smoothed one, including surfaces that are not.
        var meeting = new Dictionary<(int, int, int), List<NVec3>>();
        foreach ((CellSurface cell, _) in smoothed)
            foreach (Vector3 p in cell.Positions)
                meeting.TryAdd(SmoothKey(Coords.ToQuake(p)), new List<NVec3>(2));
        foreach (CellSurface cell in all)
        {
            for (int i = 0; i < cell.Positions.Count; i++)
            {
                if (!meeting.TryGetValue(SmoothKey(Coords.ToQuake(cell.Positions[i])), out List<NVec3>? list))
                    continue;
                NVec3 n = Coords.ToQuake(cell.Normals[i]);
                bool seen = false;
                foreach (NVec3 have in list)
                    if (NVec3.Dot(have, n) > 0.999f)
                    {
                        seen = true;
                        break;
                    }
                if (!seen)
                    list.Add(n);
            }
        }

        foreach ((CellSurface cell, float cosLimit) in smoothed)
        {
            cell.ShadeNormals.Clear();
            for (int i = 0; i < cell.Positions.Count; i++)
            {
                NVec3 own = Coords.ToQuake(cell.Normals[i]);
                List<NVec3> list = meeting[SmoothKey(Coords.ToQuake(cell.Positions[i]))];
                if (list.Count < 2)
                {
                    cell.ShadeNormals.Add(own);
                    continue;
                }

                NVec3 sum = NVec3.Zero;
                foreach (NVec3 n in list)
                    if (NVec3.Dot(own, n) >= cosLimit)
                        sum += n;

                cell.ShadeNormals.Add(sum.LengthSquared() > 1e-6f ? NVec3.Normalize(sum) : own);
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
    private static readonly Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)> _liveCellNodes = new();
    private static readonly HashSet<(int X, int Y, int Z)> _livePortalCells = new();

    /// <summary>Surfaces still to recolour; 0 when idle.</summary>
    public static int RecolorRemaining { get; private set; }

    /// <summary>Cell meshes the current apply started with (for the APPLYING readout).</summary>
    public static int RecolorTotal { get; private set; }

    /// <summary>Begin applying the retained bake to the world on screen.</summary>
    public static void BeginRecolor() => RecolorTotal = RecolorRemaining = LiveCells.Count;

    /// <summary>
    /// Recolour up to <paramref name="budget"/> surfaces, resampling the retained bake onto their vertices.
    /// Called once a frame with a small budget so the cost is spread instead of landing as one hitch.
    /// </summary>
    public static void RecolorStep(double maxMillis)
    {
        // A TIME budget rather than a count: cells range from dozens of vertices to tens of thousands, so a
        // fixed per-frame count was either hitchy on the big ones or needlessly slow on the small ones.
        ulong until = Time.GetTicksUsec() + (ulong)(maxMillis * 1000.0);
        while (RecolorRemaining > 0 && Time.GetTicksUsec() < until)
        {
            int index = LiveCells.Count - RecolorRemaining;
            RecolorRemaining--;
            if ((uint)index >= (uint)LiveCells.Count)
                continue;
            CellPart part = LiveCells[index].Part;

            // A cell's mesh holds one surface per material, and surfaces are immutable — so the whole mesh
            // is repacked together and its materials reattached in the order they were built.
            bool anyResampled = false;
            foreach (CellSurface cell in part.Cells)
            {
                if (cell.LightmapAtlasPage >= 0 || cell.Colors.Count == 0)
                    continue;
                cell.ResampleColors();
                anyResampled = true;
            }
            if (!anyResampled)
                continue;

            part.Repack();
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
                    dstPages[p] = tex;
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
                _blendPages.Clear();
                EditorMaterials.Clear();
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
            if (tex?.GetImage() is { } img)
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
        catch (Exception)
        {
            result = fallback;   // an unreadable image must not kill the bake; grey is the honest default
        }

        _albedoAverages[shaderName] = result;
        return result;
    }

    private static readonly Dictionary<string, Color> _albedoAverages = new(StringComparer.OrdinalIgnoreCase);

    private static string ModePrefix => !Lit ? "flat:" : EditorLightBake.Active ? "baked:" : _displayFill ? "display:" : "lit:";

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
                    sm.Shader = useLightmapAtlas
                        ? EditorWorldShader.LightmapAtlasOverlayInstance(layer.Blend)
                        : EditorWorldShader.OverlayInstance(layer.Blend);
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
        Shader shader = useLightmapAtlas
            ? EditorBlendShader.LightmapAtlasInstance(layer.Blend)
            : baked
                ? EditorBlendShader.BakedInstance(layer.Blend)
                : Lit
                    ? EditorBlendShader.LitInstance(layer.Blend)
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
            + (fill && extraPass ? "overlay:" : "") + shaderName;
        if (EditorMaterials.TryGetValue(key, out Material? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        // The compiled map's water shader needs the compiled map. Give liquids
        // their own, in every lighting mode, instead of a still picture.
        if (!extraPass && VmapLiquids.Material(assets, shaderName) is { } liquid)
            return EditorMaterials[key] = liquid;

        // The legacy lit preview has the same unlit effect surfaces. Keep
        // offline compiler materials and the fullbright editor path separate.
        if ((enhanced || (Lit && !_mapLighting)) && UnlitOverlay(assets, shaderName) is { } overlay)
            return EditorMaterials[key] = overlay;
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(shaderName);
        Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(shaderName);

        // Lightmap-atlas path (backlog P3): smooth bilinear-filtered RGBA8 lightmap + deluxemap via UV2.
        if (useLightmapAtlas)
        {
            var atlasMat = new ShaderMaterial { Shader = EditorWorldShader.LightmapAtlasInstance };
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
            var baked = new ShaderMaterial { Shader = EditorWorldShader.Instance };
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
    internal static Material ResolveBlockMaterial(AssetSystem assets, string materialOrTexture, bool lit)
    {
        ArgumentNullException.ThrowIfNull(assets);
        string raw = materialOrTexture ?? string.Empty;
        string cacheKey = (lit ? "blklit:" : "blkflat:") + raw;
        if (EditorMaterials.TryGetValue(cacheKey, out Material? cached) && GodotObject.IsInstanceValid(cached))
            return cached;

        BlockMaterialDef def = BlockMaterialCatalog.Resolve(raw);
        string textureName = BlockMaterialCatalog.ResolveTexture(raw);
        AssetSystem.LightmapDiffuse diffuse = assets.ResolveLightmapDiffuse(textureName);
        Texture2D? albedo = diffuse.Texture ?? assets.LoadTexture(textureName);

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

    /// <summary>Drop cached materials and live blend/lightmap atlas textures (called when a session closes so textures are not pinned forever).</summary>
    public static void ClearMaterialCache()
    {
        EditorMaterials.Clear();
        _blendPages.Clear();
        _blendAtlas = null;
        _blendScratch = null;
        ClearLiveWorld();
        _lightmapPages.Clear();
        _deluxemapPages.Clear();
        _activeLightmapAtlas = null;
        _lightmapAtlasEncodeRange = EditorWorldShader.BakedColorRange;
        _lightmapAtlasGeneration++;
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

        /// <summary>Forget the build's lookup tables and spare list capacity: the cell lives as long as the world.</summary>
        public void Trim()
        {
            _cut.Clear();
            _cut.TrimExcess();
            _cutSource = _mapSource = null;
            // A cell lit from the atlas is packed again when a decoration covers some of its faces, so it keeps them.
            if (LightmapAtlasPage < 0)
                _tangents = null;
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
            for (int i = 0; i < Positions.Count; i++)
                EditorLightBake.Capture(set,
                    Coords.ToQuake(Positions[i]), ShadeNormal(i), Coords.ToQuake(Normals[i]), AlbedoAverage);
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
            for (int i = 0; i < Positions.Count; i++)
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
            _customFormat = 0;
            var arrays = new Godot.Collections.Array();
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
                arrays[(int)Mesh.ArrayType.Tangent] = _tangents ??= BuildTangents();
                if (hasBlendUvs)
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

                // Deluxe direction in CUSTOM0, converted to Godot space to match the shader's world basis.
                if (Deluxe.Count == Positions.Count)
                {
                    var custom = new float[Positions.Count * 4];
                    for (int i = 0; i < Positions.Count; i++)
                    {
                        Vector3 d = Coords.ToGodot(Deluxe[i]).Normalized();
                        custom[i * 4] = d.X;
                        custom[i * 4 + 1] = d.Y;
                        custom[i * 4 + 2] = d.Z;
                        custom[i * 4 + 3] = 1f;
                    }
                    arrays[(int)Mesh.ArrayType.Custom0] = custom;
                    _customFormat |= ((uint)Mesh.ArrayCustomFormat.RgbaFloat
                            << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                        | (uint)Mesh.ArrayFormat.FormatCustom0;
                }

                // Tangents, because a normal map without them has no frame to be expressed in — the deluxe
                // term would then shade every pixel against the flat normal and change nothing.
                arrays[(int)Mesh.ArrayType.Tangent] = _tangents ?? BuildTangents();
                _tangents = null;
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
