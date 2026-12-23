using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Vmap;

public static partial class VmapMapBuilder
{
    /// <summary>
    /// Maps below this brush count build synchronously in a few tens of milliseconds; above it, replacing an
    /// already-visible editor world runs geometry generation on a worker thread and streams GPU mesh uploads
    /// over a small per-frame budget so undoing a style or toggling view modes never freezes the editor.
    /// </summary>
    public const int BackgroundBuildBrushThreshold = 1024;

    /// <summary>
    /// One full editor world build in flight: Phase 1 computes surfaces, spatial bucketing, baked-grid cuts,
    /// phong normals, and tangents on a worker thread against an immutable <see cref="VmapSurfaceSnapshot"/>;
    /// Phase 2 uploads cells into a detached <see cref="Node3D"/> across frames and swaps it onto screen atomically.
    /// </summary>
    public sealed class BackgroundWorldBuild
    {
        private sealed record WorkerOutput(
            ((int X, int Y, int Z) Key, Dictionary<string, CellSurface> ByStack)[] OrderedCells,
            List<(VmapSurface Surface, bool IsDecor, int Submodel, VmapEntity? Owner)> PortalSurfaces,
            IReadOnlyList<VmapSurface> Surfaces,
            EditorShadowTrace? ShadowTrace,
            bool ColorsPrecomputed);

        private readonly CancellationTokenSource _cts = new();
        private readonly Task<WorkerOutput?> _workerTask;
        private readonly AssetSystem _assets;
        private readonly LightingPath _lightingPath;
        private readonly int _blendPageSize;
        private readonly bool _bakeExpected;

        private WorkerOutput? _output;
        private bool _workerCollected;
        private bool _workerFailed;
        private EditorShadowTrace? _shadowTrace;
        private Node3D? _stagedRoot;
        private Node3D? _stagedPortalRoot;
        private List<((int X, int Y, int Z) Key, CellPart Part)>? _stagedLiveCells;
        private Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>? _stagedCellNodes;
        private HashSet<(int X, int Y, int Z)>? _stagedPortalCells;
        private int _uploadIndex;
        private bool _prepared;
        private bool _canceled;

        internal BackgroundWorldBuild(
            VmapDocument doc,
            AssetSystem assets,
            VmapSurfaceOptions options,
            bool lit,
            VmapLightmapAtlas? activeAtlas,
            bool bakeExpected,
            bool phongShading,
            float sampleSpacing,
            bool buildShadowTrace,
            bool resampleCached,
            int viewKey,
            int modeKey,
            int geometryVersion,
            int blendVersion)
        {
            Document = doc;
            _assets = assets;
            LitRequested = lit;
            ActiveAtlas = activeAtlas is { IsEmpty: false, HasLightmapPages: true } ? activeAtlas : null;
            _bakeExpected = bakeExpected;
            ViewKey = viewKey;
            ModeKey = modeKey;
            GeometryVersion = geometryVersion;
            BlendVersion = blendVersion;
            _lightingPath = MapLighting.Read(doc).Path;
            _blendPageSize = options.BlendAtlasPageSize > 0 ? options.BlendAtlasPageSize : VmapBlendAtlas.DefaultPageSize;

            bool repainted = DecorRuntimePolicy.ShouldRenderDecoration(doc);
            VmapSurfaceSnapshot surfaceSnapshot = VmapSurfaceSnapshot.Capture(doc, options);

            var workerOptions = new VmapSurfaceOptions
            {
                IncludeSky = options.IncludeSky,
                PatchSubdivisions = options.PatchSubdivisions,
                IncludeToolBrushes = true, // already filtered during VmapSurfaceSnapshot.Capture
                CullOccludedFaces = options.CullOccludedFaces,
                BlendAtlasPageSize = _blendPageSize,
                LightmapAtlas = ActiveAtlas,
            };
            // The snapshot holds the openings too: they are drawn apart, and still cast shadows.
            var openings = new SortedDictionary<int, VmapEntity>();
            foreach ((int submodel, VmapEntity owner) in Openings(doc, options))
                openings[submodel] = owner.Clone();
            VmapSurfaceOptions worldOptions = WithoutOpenings(doc, workerOptions, openings);

            CancellationToken token = _cts.Token;
            _workerTask = Task.Run<WorkerOutput?>(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    VmapDocument snapshot = surfaceSnapshot.Hydrate(token);
                    token.ThrowIfCancellationRequested();
                    IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(snapshot, worldOptions);
                    token.ThrowIfCancellationRequested();

                    var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>>();
                    var portalSurfaces = new List<(VmapSurface Surface, bool IsDecor, int Submodel, VmapEntity? Owner)>();
                    Func<VmapSurface, CellSurface> createCell = static s =>
                        new CellSurface(s.Material, s.StackKey, s.ExtraLayers, s.BlendAtlasPage, s.LightmapAtlasPage);
                    Action<CellSurface, VmapSurface, int, int, int> addTriangle = bakeExpected
                        ? static (cell, s, i0, i1, i2) =>
                        {
                            if (cell.LightmapAtlasPage >= 0)
                                cell.AddTriangle(s, i0, i1, i2);
                            else
                                cell.Uncut.Add((s, i0, i1, i2));
                        }
                        : static (cell, s, i0, i1, i2) => cell.AddTriangle(s, i0, i1, i2);

                    foreach (VmapSurface surface in surfaces)
                    {
                        if (repainted && MapInterpreter.IsPaintedMark(surface.Material))
                            continue;
                        if (IsPortalCameraShader(assets, surface.Material))
                        {
                            portalSurfaces.Add((surface, false, 0, null));
                            continue;
                        }
                        if (IsWarpzoneDecorShader(assets, surface.Material))
                        {
                            portalSurfaces.Add((surface, true, 0, null));
                            continue;
                        }

                        VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
                    }
                    snapshot.Entities.AddRange(openings.Values);
                    foreach (var (surface, portal, decor, submodel, owner) in OpeningSurfaces(snapshot, openings, worldOptions, assets))
                    {
                        if (portal)
                            portalSurfaces.Add((surface, decor, submodel, owner));
                        else
                            VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
                    }

                    token.ThrowIfCancellationRequested();

                    // Build the shadow-ray occluder grid off-thread against the already-hydrated snapshot
                    // (whose brushes already carry cached winding bounds from BuildSurfaces above).
                    EditorShadowTrace? shadowTrace = null;
                    if (buildShadowTrace)
                    {
                        shadowTrace = new EditorShadowTrace(snapshot);
                        token.ThrowIfCancellationRequested();
                    }

                    bool colorsPrecomputed = false;
                    if (bakeExpected)
                    {
                        CellSurface[] uncut = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.Uncut.Count > 0)];
                        if (uncut.Length > 0)
                        {
                            Parallel.For(0, uncut.Length, new ParallelOptions { CancellationToken = token }, i =>
                            {
                                CellSurface cell = uncut[i];
                                foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                                    AppendBakedTriangle(cell, s, i0, i1, i2, sampleSpacing);
                                cell.Uncut = [];
                                cell.PrepareTangents();
                            });
                        }

                        token.ThrowIfCancellationRequested();
                        if (phongShading)
                            SmoothShadingNormals(cells, assets);

                        token.ThrowIfCancellationRequested();
                        if (uncut.Length > 0)
                        {
                            bool canResample = resampleCached && EditorLightBake.CacheReady && !EditorLightBake.BakeRunning;
                            Parallel.For(0, uncut.Length, new ParallelOptions { CancellationToken = token }, i =>
                            {
                                if (canResample)
                                    uncut[i].ResampleColors();
                                else
                                    uncut[i].EnsureDeluxe();
                            });
                            colorsPrecomputed = canResample;
                        }
                    }
                    else if (ActiveAtlas is not null)
                    {
                        CellSurface[] atlasCells = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.LightmapAtlasPage >= 0)];
                        if (atlasCells.Length > 0)
                        {
                            Parallel.For(0, atlasCells.Length, new ParallelOptions { CancellationToken = token }, i =>
                                atlasCells[i].PrepareTangents());
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    var ordered = cells.Keys
                        .OrderBy(static k => k.X)
                        .ThenBy(static k => k.Y)
                        .ThenBy(static k => k.Z)
                        .Select(k => (k, cells[k]))
                        .ToArray();

                    return new WorkerOutput(ordered, portalSurfaces, surfaces, shadowTrace, colorsPrecomputed);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            });
        }

        public VmapDocument Document { get; }
        public bool LitRequested { get; }
        public VmapLightmapAtlas? ActiveAtlas { get; }
        public int ViewKey { get; }
        public int ModeKey { get; }
        public int GeometryVersion { get; }
        public int BlendVersion { get; }
        public bool IsWorkerCompleted => _workerTask.IsCompleted;
        public bool IsPrepared => _prepared;
        public bool IsCanceled => _canceled;

        /// <summary>Cancel worker computation and dispose any partially uploaded detached scene nodes.</summary>
        public void Cancel()
        {
            _canceled = true;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }

            if (_stagedRoot is not null && GodotObject.IsInstanceValid(_stagedRoot))
                _stagedRoot.QueueFree();
            _stagedRoot = null;
            if (_stagedPortalRoot is not null && GodotObject.IsInstanceValid(_stagedPortalRoot) && _stagedPortalRoot.GetParent() is null)
                _stagedPortalRoot.QueueFree();
            _stagedPortalRoot = null;
            _stagedLiveCells = null;
            _stagedCellNodes = null;
            _stagedPortalCells = null;
            _shadowTrace = null;
            _output = null;
        }

        private bool TryCollectWorkerOutput(out bool fallbackToSync)
        {
            fallbackToSync = false;
            if (_workerCollected)
            {
                fallbackToSync = _workerFailed;
                return _output is not null && !_canceled;
            }
            if (!_workerTask.IsCompleted || _canceled)
                return false;

            _workerCollected = true;
            try
            {
                _output = _workerTask.GetAwaiter().GetResult();
                _shadowTrace = _output?.ShadowTrace;
            }
            catch (Exception ex)
            {
                VortexArena.Common.Diagnostics.Log.Warn($"[VmapMapBuilder] background world build failed ({ex.Message}); falling back to sync.");
                _workerFailed = true;
                fallbackToSync = true;
                return false;
            }
            finally
            {
                _cts.Dispose();
            }

            return _output is not null && !_canceled;
        }

        /// <summary>
        /// Take ownership of the <see cref="EditorShadowTrace"/> built on the worker thread (if any) once
        /// <see cref="IsWorkerCompleted"/> is true, so lighting setup does not rebuild it on the main thread.
        /// </summary>
        public EditorShadowTrace? TakeShadowTrace()
        {
            if (!TryCollectWorkerOutput(out _))
                return null;
            EditorShadowTrace? trace = _shadowTrace;
            _shadowTrace = null;
            return trace;
        }

        /// <summary>
        /// Finish the main-thread lighting preparation once <see cref="IsWorkerCompleted"/> is true, before
        /// streaming GPU mesh uploads. Returns <c>false</c> with <paramref name="fallbackToSync"/> when the
        /// lighting state changed mid-flight and a fresh synchronous build is safer.
        /// </summary>
        public bool PrepareForUpload(VmapDocument liveDoc, out bool fallbackToSync)
        {
            fallbackToSync = false;
            if (_prepared)
                return true;
            if (!TryCollectWorkerOutput(out fallbackToSync) || _output is not { } output)
                return false;

            if (EditorLightBake.Active != _bakeExpected)
            {
                fallbackToSync = true;
                return false;
            }

            ApplyStaticBuildFlags();
            UploadLightmapAtlas(ActiveAtlas);
            if (liveDoc.BlendMaps.Count > 0 || _blendPages.Count > 0)
                UploadBlendAtlas(liveDoc, _blendPageSize);

            if (EditorLightBake.Active)
            {
                var bakeCells = new List<CellSurface>();
                foreach ((_, Dictionary<string, CellSurface> byMat) in output.OrderedCells)
                foreach (CellSurface cs in byMat.Values)
                {
                    if (cs.LightmapAtlasPage < 0)
                    {
                        cs.AlbedoAverage = AverageAlbedo(_assets, cs.Material);
                        bakeCells.Add(cs);
                    }
                }

                if (bakeCells.Count > 0)
                {
                    bool wasResampled = EditorLightBake.Resampling || EditorLightBake.Deferred;
                    if (EditorLightBake.Deferred)
                        EditorLightBake.CaptureLater(set => { foreach (CellSurface cs in bakeCells) cs.Capture(set); });

                    // Worker already ran EnsureDeluxe() (and ResampleColors() when resampling a retained bake).
                    // Skip the synchronous main-thread pass when nothing remains to fill.
                    bool skipColorPass = (EditorLightBake.Deferred && (!EditorLightBake.CacheReady || output.ColorsPrecomputed))
                        || (EditorLightBake.Resampling && output.ColorsPrecomputed);
                    if (!skipColorPass)
                        EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());

                    if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                        EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());

                    if (!wasResampled)
                    {
                        EditorLightBake.CacheReset();
                        foreach (CellSurface cs in bakeCells)
                            for (int i = 0; i < cs.Positions.Count; i++)
                                EditorLightBake.CacheStore(Coords.ToQuake(cs.Positions[i]), cs.Colors[i]);
                    }
                }
            }

            _stagedRoot = new Node3D { Name = "VmapWorld" };
            _stagedPortalRoot = new Node3D { Name = "Portals" };
            _stagedLiveCells = new List<((int X, int Y, int Z) Key, CellPart Part)>(output.OrderedCells.Length);
            _stagedCellNodes = new Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>(output.OrderedCells.Length);
            _stagedPortalCells = new HashSet<(int X, int Y, int Z)>();
            _uploadIndex = 0;
            _prepared = true;
            return true;
        }

        /// <summary>
        /// Upload as many spatial cells as fit inside <paramref name="budgetMs"/> into the detached world root.
        /// Returns <c>true</c> once every cell and portal is attached and ready to swap onto screen.
        /// </summary>
        public bool StepUpload(double budgetMs)
        {
            if (!_prepared || _canceled || _output is null || _stagedRoot is null || _stagedPortalRoot is null
                || _stagedLiveCells is null || _stagedCellNodes is null || _stagedPortalCells is null)
                return false;

            ApplyStaticBuildFlags();
            long start = Stopwatch.GetTimestamp();
            var ordered = _output.OrderedCells;
            while (_uploadIndex < ordered.Length)
            {
                ((int X, int Y, int Z) key, Dictionary<string, CellSurface> byStack) = ordered[_uploadIndex++];
                BuildAndAttachCellNode(_stagedRoot, key, byStack, _assets, LitRequested, _stagedLiveCells, _stagedCellNodes);
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                    return false;
            }

            foreach ((VmapSurface surface, bool isDecor, int submodel, VmapEntity? owner) in _output.PortalSurfaces)
            {
                RecordPortalCells(surface, _stagedPortalCells);
                AppendPortalNodes(_stagedPortalRoot, surface, _assets, isDecor, submodel, owner);
            }
            if (_stagedPortalRoot.GetChildCount() > 0)
                _stagedRoot.AddChild(_stagedPortalRoot);
            else
                _stagedPortalRoot.QueueFree();
            _stagedPortalRoot = null;
            if (VmapLiquids.Volumes(Document, _assets, _output.Surfaces) is { } liquids)
                _stagedRoot.AddChild(liquids);
            _output = null;
            return true;
        }

        /// <summary>
        /// Atomically promote the finished detached world into <see cref="VmapMapBuilder"/>'s live cell tables
        /// and return the ready <see cref="Node3D"/> root for the caller to attach to the scene tree.
        /// </summary>
        public Node3D CommitStagedWorld()
        {
            if (_stagedRoot is null || _stagedLiveCells is null || _stagedCellNodes is null || _stagedPortalCells is null)
                throw new InvalidOperationException("BackgroundWorldBuild is not ready to commit.");

            LiveCells.Clear();
            LiveCells.AddRange(_stagedLiveCells);
            _liveCellNodes.Clear();
            _coveredVisible = true;
            foreach (var kv in _stagedCellNodes)
                _liveCellNodes[kv.Key] = kv.Value;
            _livePortalCells.Clear();
            foreach (var cell in _stagedPortalCells)
                _livePortalCells.Add(cell);
            _liveWorldRoot = _stagedRoot;
            RecolorRemaining = 0;
            RecolorTotal = 0;

            Node3D root = _stagedRoot;
            _stagedRoot = null;
            _stagedLiveCells = null;
            _stagedCellNodes = null;
            _stagedPortalCells = null;
            return root;
        }

        private void ApplyStaticBuildFlags()
        {
            Lit = LitRequested;
            _mapLighting = _lightingPath != LightingPath.Legacy;
            _enhancedLighting = _lightingPath == LightingPath.Enhanced;
            _displayFill = false;
        }
    }

    public static BackgroundWorldBuild BeginBackgroundBuild(
        VmapDocument doc,
        AssetSystem assets,
        VmapSurfaceOptions options,
        bool lit,
        VmapLightmapAtlas? activeAtlas,
        bool bakeExpected,
        bool phongShading,
        float sampleSpacing,
        int viewKey,
        int modeKey,
        int geometryVersion,
        int blendVersion,
        bool buildShadowTrace = false,
        bool resampleCached = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(options);
        return new BackgroundWorldBuild(
            doc, assets, options, lit, activeAtlas, bakeExpected, phongShading, sampleSpacing,
            buildShadowTrace, resampleCached,
            viewKey, modeKey, geometryVersion, blendVersion);
    }
}
