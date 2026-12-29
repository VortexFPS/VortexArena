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
            bool ColorsPrecomputed,
            int SampledBakeGen);

        private readonly CancellationTokenSource _cts = new();
        private Task<WorkerOutput?>? _workerTask;
        private VmapSurfaceSnapshot.IncrementalFullCapture? _capture;
        private readonly AssetSystem _assets;
        private readonly LightingPath _lightingPath;
        private readonly int _blendPageSize;
        private readonly bool _bakeExpected;
        private readonly bool _phongShading;
        private readonly float _sampleSpacing;
        private readonly bool _buildShadowTrace;
        private readonly bool _resampleCached;
        private readonly bool _repainted;
        private readonly SortedDictionary<int, VmapEntity> _openings;
        private readonly VmapSurfaceOptions _worldOptions;

        private WorkerOutput? _output;
        private bool _workerCollected;
        private bool _workerFailed;
        private int _sampledBakeGen;
        private EditorShadowTrace? _shadowTrace;
        private Node3D? _stagedRoot;
        private Node3D? _stagedShadowRoot;
        private Node3D? _stagedPortalRoot;
        private List<((int X, int Y, int Z) Key, CellPart Part)>? _stagedLiveCells;
        private Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>? _stagedCellNodes;
        private Dictionary<(int X, int Y, int Z), MeshInstance3D>? _stagedShadowNodes;
        private Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>? _stagedPortalCellHashes;
        private Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>? _stagedLiquidSurfaceHashes;
        private (int Count, ulong HashSum) _stagedLiquidBrushHash;
        private (int Count, ulong HashSum) _stagedOpeningPortalHash;
        private EditorWorldMegaBatch.Plan? _stagedMegaPlan;
        private bool _deferMegaFoldToStepUpload;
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
            int blendVersion,
            Func<int>? geometryRevisionProvider = null)
        {
            Document = doc;
            _assets = assets;
            LitRequested = lit;
            ActiveAtlas = activeAtlas is { IsEmpty: false, HasLightmapPages: true } ? activeAtlas : null;
            _bakeExpected = bakeExpected;
            _phongShading = phongShading;
            _sampleSpacing = sampleSpacing;
            _buildShadowTrace = buildShadowTrace;
            _resampleCached = resampleCached;
            ViewKey = viewKey;
            ModeKey = modeKey;
            GeometryVersion = geometryVersion;
            BlendVersion = blendVersion;
            _lightingPath = MapLighting.Read(doc).Path;
            _blendPageSize = options.BlendAtlasPageSize > 0 ? options.BlendAtlasPageSize : VmapBlendAtlas.DefaultPageSize;

            _repainted = DecorRuntimePolicy.ShouldRenderDecoration(doc);

            var workerOptions = new VmapSurfaceOptions
            {
                IncludeSky = options.IncludeSky,
                PatchSubdivisions = options.PatchSubdivisions,
                IncludeToolBrushes = true, // already filtered during VmapSurfaceSnapshot capture
                CullOccludedFaces = options.CullOccludedFaces,
                BlendAtlasPageSize = _blendPageSize,
                LightmapAtlas = ActiveAtlas,
            };
            // The snapshot holds the openings too: they are drawn apart, and still cast shadows.
            _openings = new SortedDictionary<int, VmapEntity>();
            foreach ((int submodel, VmapEntity owner) in Openings(doc, options))
                _openings[submodel] = owner.Clone();
            _stagedOpeningPortalHash = ComputeOpeningPortalHash(doc, _openings);
            _worldOptions = WithoutOpenings(doc, workerOptions, _openings);

            if (doc.Brushes.Count >= VmapDocumentSnapshot.IncrementalCaptureThreshold)
            {
                _capture = new VmapSurfaceSnapshot.IncrementalFullCapture(
                    doc,
                    options,
                    () => HashCode.Combine(
                        geometryRevisionProvider?.Invoke() ?? geometryVersion,
                        doc.Brushes.Count, doc.Patches.Count, doc.Meshes.Count, doc.BlendMaps.Count,
                        doc.Decor.DecorVersion, doc.Blocks.BlockVersion));
                if (_capture.Step(8192, maxMillis: 1.5))
                {
                    VmapSurfaceSnapshot snap = _capture.Result!;
                    _capture = null;
                    StartWorker(snap);
                }
            }
            else
            {
                VmapSurfaceSnapshot surfaceSnapshot = VmapSurfaceSnapshot.Capture(doc, options);
                StartWorker(surfaceSnapshot);
            }
        }

        /// <summary>Advance time-sliced full-document snapshot capture on the main thread for huge maps.</summary>
        public void StepCapture(int brushBudget = 8192, double maxMillis = 1.5)
        {
            if (_canceled || _capture is null)
                return;
            if (_capture.Step(brushBudget, maxMillis))
            {
                VmapSurfaceSnapshot snap = _capture.Result!;
                _capture = null;
                StartWorker(snap);
            }
        }

        private void StartWorker(VmapSurfaceSnapshot surfaceSnapshot)
        {
            AssetSystem assets = _assets;
            bool bakeExpected = _bakeExpected;
            bool phongShading = _phongShading;
            float sampleSpacing = _sampleSpacing;
            bool buildShadowTrace = _buildShadowTrace;
            bool resampleCached = _resampleCached;
            bool repainted = _repainted;
            SortedDictionary<int, VmapEntity> openings = _openings;
            VmapSurfaceOptions worldOptions = _worldOptions;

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

                    var parallelOpts = new ParallelOptions
                    {
                        CancellationToken = token,
                        MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount - 1, 4)),
                    };
                    bool colorsPrecomputed = false;
                    int sampledBakeGen = 0;
                    if (bakeExpected)
                    {
                        CellSurface[] uncut = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.Uncut.Count > 0)];
                        if (uncut.Length > 0)
                        {
                            Parallel.For(0, uncut.Length, parallelOpts, i =>
                            {
                                CellSurface cell = uncut[i];
                                foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                                    AppendBakedTriangle(cell, s, i0, i1, i2, sampleSpacing);
                                cell.Uncut = [];
                                cell.ClearCutTable();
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
                            if (canResample)
                                sampledBakeGen = EditorLightBake.CacheGeneration;
                            Parallel.For(0, uncut.Length, parallelOpts, i =>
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
                            Parallel.For(0, atlasCells.Length, parallelOpts, i =>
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

                    return new WorkerOutput(ordered, portalSurfaces, surfaces, shadowTrace, colorsPrecomputed, sampledBakeGen);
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
        public bool IsWorkerCompleted => _workerTask is { IsCompleted: true };
        public bool IsPrepared => _prepared;
        public bool IsCanceled => _canceled;

        /// <summary>Cancel worker computation and dispose any partially uploaded detached scene nodes.</summary>
        public void Cancel()
        {
            _canceled = true;
            _capture = null;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }

            if (_stagedRoot is not null && GodotObject.IsInstanceValid(_stagedRoot))
                _stagedRoot.QueueFree();
            _stagedRoot = null;
            _stagedShadowRoot = null;
            if (_stagedPortalRoot is not null && GodotObject.IsInstanceValid(_stagedPortalRoot) && _stagedPortalRoot.GetParent() is null)
                _stagedPortalRoot.QueueFree();
            _stagedPortalRoot = null;
            _stagedLiveCells = null;
            _stagedCellNodes = null;
            _stagedShadowNodes = null;
            _stagedPortalCellHashes = null;
            _stagedLiquidSurfaceHashes = null;
            _stagedLiquidBrushHash = default;
            _stagedOpeningPortalHash = default;
            _stagedMegaPlan = null;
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
            if (_workerTask is null || !_workerTask.IsCompleted || _canceled)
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

            EditorWorldMegaBatch.Plan? megaPlan = null;
            if (LitRequested && (EditorLightBake.Active || ActiveAtlas is not null))
                megaPlan = BuildEditorMegaBatchPlan(output.OrderedCells.Select(static c => c.ByStack), _assets,
                    atlasMode: ActiveAtlas is not null);

            _sampledBakeGen = output.SampledBakeGen;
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

                    // Worker already ran EnsureDeluxe() (and ResampleColors() when resampling a retained bake).
                    // Skip the synchronous main-thread pass when nothing remains to fill — including when
                    // resampling while the initial bake is still in flight (!CacheReady, where BakeColors would
                    // only re-run EnsureDeluxe on the main thread).
                    bool skipColorPass = (EditorLightBake.Deferred || EditorLightBake.Resampling)
                        && (!EditorLightBake.CacheReady || output.ColorsPrecomputed);
                    if (!skipColorPass)
                    {
                        _sampledBakeGen = EditorLightBake.CacheGeneration;
                        EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());
                    }

                    if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                        EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());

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
                        _sampledBakeGen = EditorLightBake.CacheGeneration;
                    }
                }
            }

            bool deferFold = megaPlan is not null && !EditorLightBake.Deferred;
            if (megaPlan is not null && !deferFold)
            {
                bool retainAlb = EditorLightBake.Active && EditorLightBake.Deferred;
                for (int i = 0; i < output.OrderedCells.Length; i++)
                    FoldCellWithMegaBatch(output.OrderedCells[i].ByStack, megaPlan, retainAlb);
            }
            _stagedMegaPlan = megaPlan;
            _deferMegaFoldToStepUpload = deferFold;

            if (EditorLightBake.Active && EditorLightBake.Deferred)
            {
                var deferredCells = new List<CellSurface>();
                foreach ((_, Dictionary<string, CellSurface> byMat) in output.OrderedCells)
                foreach (CellSurface cs in byMat.Values)
                    if (cs.LightmapAtlasPage < 0)
                        deferredCells.Add(cs);
                if (deferredCells.Count > 0)
                    EditorLightBake.CaptureLater(set => { foreach (CellSurface cs in deferredCells) cs.Capture(set); });
            }

            _stagedRoot = new Node3D { Name = "VmapWorld" };
            _stagedShadowRoot = null;
            _stagedPortalRoot = new Node3D { Name = "Portals" };
            _stagedLiveCells = new List<((int X, int Y, int Z) Key, CellPart Part)>(output.OrderedCells.Length);
            _stagedCellNodes = new Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>(output.OrderedCells.Length);
            _stagedShadowNodes = new Dictionary<(int X, int Y, int Z), MeshInstance3D>();
            _stagedPortalCellHashes = new Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>();
            _stagedLiquidSurfaceHashes = new Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>();
            _stagedLiquidBrushHash = ComputeLiquidBrushHash(Document);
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
                || _stagedLiveCells is null || _stagedCellNodes is null || _stagedPortalCellHashes is null
                || _stagedLiquidSurfaceHashes is null)
                return false;

            ApplyStaticBuildFlags();
            // If an ongoing background vertex bake completed between upload slices and its poller called
            // EditorLightBake.End(), temporarily re-arm cached mode so remaining non-mega cells still build
            // with baked-light shaders matching earlier cells (CommitStagedWorld will recolor if gen moved).
            bool rearmCached = _bakeExpected && ActiveAtlas is null && !EditorLightBake.Active;
            if (rearmCached)
                EditorLightBake.BeginCached();
            int? prevUploadGen = _uploadSampledBakeGen;
            _uploadSampledBakeGen = _bakeExpected && ActiveAtlas is null ? _sampledBakeGen : null;
            try
            {
                long start = Stopwatch.GetTimestamp();
                var ordered = _output.OrderedCells;
                while (_uploadIndex < ordered.Length)
                {
                    ((int X, int Y, int Z) key, Dictionary<string, CellSurface> byStack) = ordered[_uploadIndex++];
                    if (_deferMegaFoldToStepUpload && _stagedMegaPlan is not null)
                        FoldCellWithMegaBatch(byStack, _stagedMegaPlan, retainPerVertexAlbedo: false);
                    BuildAndAttachCellNode(_stagedRoot, key, byStack, _assets, LitRequested, _stagedLiveCells, _stagedCellNodes);
                    if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                        return false;
                }
                if (_stagedShadowNodes is not null)
                    RebuildShadowBlocks(_stagedRoot, LitRequested, _stagedCellNodes, _stagedShadowNodes, ref _stagedShadowRoot);

                foreach ((VmapSurface surface, bool isDecor, int submodel, VmapEntity? owner) in _output.PortalSurfaces)
                {
                    if (submodel == 0 && owner is null)
                        RecordPortalCells(surface, _stagedPortalCellHashes);
                    AppendPortalNodes(_stagedPortalRoot, surface, _assets, isDecor, submodel, owner);
                }
                if (_stagedPortalRoot.GetChildCount() > 0)
                    _stagedRoot.AddChild(_stagedPortalRoot);
                else
                    _stagedPortalRoot.QueueFree();
                _stagedPortalRoot = null;
                for (int i = 0; i < _output.Surfaces.Count; i++)
                {
                    if (VmapLiquids.KindOf(_assets, _output.Surfaces[i].Material) != LiquidKind.None)
                        RecordPortalCells(_output.Surfaces[i], _stagedLiquidSurfaceHashes);
                }
                if (VmapLiquids.Volumes(Document, _assets, _output.Surfaces, out _) is { } liquids)
                    _stagedRoot.AddChild(liquids);
                _output = null;
                return true;
            }
            finally
            {
                _uploadSampledBakeGen = prevUploadGen;
                if (rearmCached)
                    EditorLightBake.End();
            }
        }

        /// <summary>
        /// Atomically promote the finished detached world into <see cref="VmapMapBuilder"/>'s live cell tables
        /// and return the ready <see cref="Node3D"/> root for the caller to attach to the scene tree.
        /// </summary>
        public Node3D CommitStagedWorld()
        {
            if (_stagedRoot is null || _stagedLiveCells is null || _stagedCellNodes is null
                || _stagedPortalCellHashes is null || _stagedLiquidSurfaceHashes is null)
                throw new InvalidOperationException("BackgroundWorldBuild is not ready to commit.");

            LiveCells.Clear();
            LiveCells.AddRange(_stagedLiveCells);
            _liveCellNodes.Clear();
            _liveShadowNodes.Clear();
            _liveShadowRoot = _stagedShadowRoot;
            _coveredVisible = true;
            foreach (var kv in _stagedCellNodes)
                _liveCellNodes[kv.Key] = kv.Value;
            if (_stagedShadowNodes is not null)
                foreach (var kv in _stagedShadowNodes)
                    _liveShadowNodes[kv.Key] = kv.Value;
            _livePortalCellHashes.Clear();
            foreach (var kv in _stagedPortalCellHashes)
                _livePortalCellHashes[kv.Key] = kv.Value;
            _liveLiquidSurfaceHashes.Clear();
            foreach (var kv in _stagedLiquidSurfaceHashes)
                _liveLiquidSurfaceHashes[kv.Key] = kv.Value;
            _liveLiquidBrushHash = _stagedLiquidBrushHash;
            _liveOpeningPortalHash = _stagedOpeningPortalHash;
            _liveMegaPlan = _stagedMegaPlan;
            _liveWorldRoot = _stagedRoot;
            CancelRecolor();
            if (_bakeExpected && ActiveAtlas is null && EditorLightBake.CacheReady
                && EditorLightBake.CacheGeneration != _sampledBakeGen)
            {
                BeginRecolor();
            }
            else
            {
                ReleaseIdleTangents(LiveCells);
            }

            Node3D root = _stagedRoot;
            _stagedRoot = null;
            _stagedShadowRoot = null;
            _stagedLiveCells = null;
            _stagedCellNodes = null;
            _stagedShadowNodes = null;
            _stagedPortalCellHashes = null;
            _stagedLiquidSurfaceHashes = null;
            _stagedLiquidBrushHash = default;
            _stagedOpeningPortalHash = default;
            _stagedMegaPlan = null;
            return root;
        }

        private void ApplyStaticBuildFlags()
        {
            Lit = LitRequested;
            _mapLighting = _lightingPath != LightingPath.Legacy;
            _enhancedLighting = _lightingPath == LightingPath.Enhanced;
            _displayFill = false;
            UnbakedAmbientFallback = false;
            UnbakedAmbientFloor = DefaultUnbakedAmbientFloor;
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
        bool resampleCached = false,
        Func<int>? geometryRevisionProvider = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(options);
        return new BackgroundWorldBuild(
            doc, assets, options, lit, activeAtlas, bakeExpected, phongShading, sampleSpacing,
            buildShadowTrace, resampleCached,
            viewKey, modeKey, geometryVersion, blendVersion, geometryRevisionProvider);
    }

    /// <summary>
    /// Asynchronous incremental dirty-cell rebuild for large maps (<see cref="BackgroundBuildBrushThreshold"/>+
    /// brushes): evaluates <see cref="VmapGeometryBuilder.BuildSurfacesForCells"/>, cuts baked triangles, smooths
    /// phong normals, and resamples cached lighting on a worker thread, then swaps ONLY the dirty
    /// <c>VmapCell_X_Y_Z</c> nodes on the main thread in ~1-2 ms instead of stalling 70-870 ms on brush edits.
    /// </summary>
    public sealed class BackgroundDirtyCellBuild
    {
        private sealed record DirtyWorkerOutput(
            bool FullRebuildRequired,
            ((int X, int Y, int Z) Key, Dictionary<string, CellSurface> ByStack)[] OrderedCells,
            bool ColorsPrecomputed,
            bool MegaFolded,
            int SampledBakeGen,
            string? FallbackDetail = null);

        private readonly CancellationTokenSource _cts = new();
        private Task<DirtyWorkerOutput?>? _workerTask;
        private VmapSurfaceSnapshot.IncrementalCellCapture? _capture;
        private readonly AssetSystem _assets;
        private readonly HashSet<(int X, int Y, int Z)> _dirtyCells;
        private readonly int _blendPageSize;
        private readonly bool _bakeExpected;
        private readonly bool _phongShading;
        private readonly float _sampleSpacing;
        private readonly bool _repainted;
        private readonly Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> _oldPortalHashes;
        private readonly Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> _oldLiquidHashes;
        private readonly SortedDictionary<int, VmapEntity> _openings;
        private readonly List<(int Submodel, VmapSurfaceSnapshot Snapshot)>? _openingSnapshots;
        private readonly VmapSurfaceOptions _workerOptions;
        private readonly EditorWorldMegaBatch.Plan? _workerMegaPlan;
        private DirtyWorkerOutput? _output;
        private bool _prepared;
        private int _sampledBakeGen;
        private Node3D? _stagedRoot;
        private List<((int X, int Y, int Z) Key, CellPart Part)>? _stagedLiveCells;
        private Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>? _stagedCellNodes;
        private int _uploadIndex;
        private bool _canceled;

        internal BackgroundDirtyCellBuild(
            VmapDocument doc,
            AssetSystem assets,
            IReadOnlySet<(int X, int Y, int Z)> dirtyCells,
            VmapSurfaceOptions options,
            bool lit,
            bool bakeExpected,
            bool phongShading,
            float sampleSpacing,
            int viewKey,
            int modeKey,
            int geometryVersion,
            int blendVersion,
            Func<int>? geometryRevisionProvider = null)
        {
            Document = doc;
            _assets = assets;
            LitRequested = lit;
            _bakeExpected = bakeExpected;
            _phongShading = phongShading;
            _sampleSpacing = sampleSpacing;
            ViewKey = viewKey;
            ModeKey = modeKey;
            GeometryVersion = geometryVersion;
            BlendVersion = blendVersion;
            _dirtyCells = new HashSet<(int X, int Y, int Z)>(dirtyCells);
            _blendPageSize = options.BlendAtlasPageSize > 0 ? options.BlendAtlasPageSize : VmapBlendAtlas.DefaultPageSize;
            _repainted = DecorRuntimePolicy.ShouldRenderDecoration(doc);
            _oldPortalHashes = new Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>(_dirtyCells.Count);
            _oldLiquidHashes = new Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)>(_dirtyCells.Count);
            foreach (var c in _dirtyCells)
            {
                if (_livePortalCellHashes.TryGetValue(c, out var hv))
                    _oldPortalHashes[c] = hv;
                if (_liveLiquidSurfaceHashes.TryGetValue(c, out var lv))
                    _oldLiquidHashes[c] = lv;
            }

            _workerOptions = new VmapSurfaceOptions
            {
                IncludeSky = options.IncludeSky,
                PatchSubdivisions = options.PatchSubdivisions,
                IncludeToolBrushes = true, // already filtered during VmapSurfaceSnapshot capture
                CullOccludedFaces = options.CullOccludedFaces,
                BlendAtlasPageSize = _blendPageSize,
            };
            _workerMegaPlan = lit && bakeExpected && _liveMegaPlan is { AtlasMode: false } mp ? mp : null;

            // Only fall back to a full rebuild when a liquid-contents brush or warpzone/camera opening actually
            // changed anywhere in the document; world-brush portal and liquid diffs in dirtyCells are verified
            // per-cell below on the worker thread.
            SortedDictionary<int, VmapEntity> openings = Openings(doc, options);
            _openings = new SortedDictionary<int, VmapEntity>();
            foreach ((int submodel, VmapEntity owner) in openings)
                _openings[submodel] = owner.Clone();
            bool liqBrushChanged = ComputeLiquidBrushHash(doc) != _liveLiquidBrushHash;
            bool openingChanged = ComputeOpeningPortalHash(doc, openings) != _liveOpeningPortalHash;
            if (liqBrushChanged || openingChanged)
            {
                string detail = liqBrushChanged ? "liquid-brush-changed" : "opening-portal-changed";
                _workerTask = Task.FromResult<DirtyWorkerOutput?>(new DirtyWorkerOutput(
                    true, Array.Empty<((int, int, int), Dictionary<string, CellSurface>)>(), false, false, 0, detail));
                return;
            }
            if (_openings.Count > 0 && _dirtyCells.Count > 0)
            {
                // Only extract & snapshot opening submodels whose geometry can overlap _dirtyCells so edits
                // elsewhere on a portal map avoid cloning opening documents & blend maps on every edit.
                int minCx = int.MaxValue, minCy = int.MaxValue, minCz = int.MaxValue;
                int maxCx = int.MinValue, maxCy = int.MinValue, maxCz = int.MinValue;
                foreach ((int cx, int cy, int cz) in _dirtyCells)
                {
                    if (cx < minCx) minCx = cx;
                    if (cy < minCy) minCy = cy;
                    if (cz < minCz) minCz = cz;
                    if (cx > maxCx) maxCx = cx;
                    if (cy > maxCy) maxCy = cy;
                    if (cz > maxCz) maxCz = cz;
                }
                var uMin = new System.Numerics.Vector3(minCx * CellSize - 1f, minCy * CellSize - 1f, minCz * CellSize - 1f);
                var uMax = new System.Numerics.Vector3((maxCx + 1) * CellSize + 1f, (maxCy + 1) * CellSize + 1f, (maxCz + 1) * CellSize + 1f);
                var uCenter = (uMin + uMax) * 0.5f;
                var uExtent = (uMax - uMin) * 0.5f;

                HashSet<int>? relevantOpenings = null;
                for (int bi = 0; bi < doc.Brushes.Count; bi++)
                {
                    VmapBrush b = doc.Brushes[bi];
                    if (b.SubmodelIndex <= 0 || !_openings.ContainsKey(b.SubmodelIndex))
                        continue;
                    if (relevantOpenings is not null && relevantOpenings.Contains(b.SubmodelIndex))
                        continue;
                    if (!VmapIncrementalTracker.BoxIsOutsideBrush(b, uCenter, uExtent, tolerance: 0.5f))
                        (relevantOpenings ??= new HashSet<int>()).Add(b.SubmodelIndex);
                }
                for (int mi = 0; mi < doc.Meshes.Count; mi++)
                {
                    int sm = doc.Meshes[mi].SubmodelIndex;
                    if (sm > 0 && _openings.ContainsKey(sm))
                        (relevantOpenings ??= new HashSet<int>()).Add(sm);
                }
                if (doc.Patches.Count > 0)
                {
                    foreach (VmapEntity e in _openings.Values)
                    {
                        if (e.PatchIds.Count > 0
                            && e.Fields.TryGetValue("model", out string? m)
                            && Engine.Collision.BspWarpzoneViews.TryInlineModel(m, out int sm))
                            (relevantOpenings ??= new HashSet<int>()).Add(sm);
                    }
                }

                if (relevantOpenings is { Count: > 0 })
                {
                    // Snapshot each overlapping opening submodel on the main thread with the exact visibility
                    // filters used by full capture so the background worker never reads live document objects.
                    VmapSurfaceOptions openCaptureOpts = options with
                    {
                        HiddenSubmodels = null,
                        HiddenPatches = null,
                        CullOccludedFaces = false,
                        BlendAtlasPageSize = _blendPageSize,
                    };
                    _openingSnapshots = new List<(int Submodel, VmapSurfaceSnapshot Snapshot)>(relevantOpenings.Count);
                    foreach ((int submodel, VmapDocument part) in VmapSubmodels.Extract(doc, relevantOpenings))
                        _openingSnapshots.Add((submodel, VmapSurfaceSnapshot.Capture(part, openCaptureOpts)));
                }
            }
            VmapSurfaceOptions captureOptions = WithoutOpenings(doc, options, openings);

            if (doc.Brushes.Count >= VmapDocumentSnapshot.IncrementalCaptureThreshold)
            {
                _capture = new VmapSurfaceSnapshot.IncrementalCellCapture(
                    doc, captureOptions, _dirtyCells, CellSize,
                    () => HashCode.Combine(
                        geometryRevisionProvider?.Invoke() ?? geometryVersion,
                        doc.Brushes.Count, doc.Patches.Count, doc.Meshes.Count, doc.BlendMaps.Count,
                        doc.Decor.DecorVersion, doc.Blocks.BlockVersion));
                if (_capture.Step(8192, maxMillis: 1.5))
                {
                    VmapSurfaceSnapshot snap = _capture.Result!;
                    _capture = null;
                    StartWorker(snap);
                }
            }
            else
            {
                VmapSurfaceSnapshot surfaceSnapshot = VmapSurfaceSnapshot.CaptureForCells(doc, captureOptions, _dirtyCells, CellSize);
                StartWorker(surfaceSnapshot);
            }
        }

        /// <summary>Advance time-sliced dirty-cell brush capture on the main thread for huge maps.</summary>
        public void StepCapture(int brushBudget = 8192, double maxMillis = 1.5)
        {
            if (_canceled || _capture is null)
                return;
            if (_capture.Step(brushBudget, maxMillis))
            {
                VmapSurfaceSnapshot snap = _capture.Result!;
                _capture = null;
                StartWorker(snap);
            }
        }

        private void StartWorker(VmapSurfaceSnapshot surfaceSnapshot)
        {
            HashSet<(int X, int Y, int Z)> dirtyCopy = _dirtyCells;
            AssetSystem assets = _assets;
            VmapSurfaceOptions workerOptions = _workerOptions;
            Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> oldPortalHashes = _oldPortalHashes;
            Dictionary<(int X, int Y, int Z), (int TriCount, ulong HashSum)> oldLiquidHashes = _oldLiquidHashes;
            SortedDictionary<int, VmapEntity> openings = _openings;
            List<(int Submodel, VmapSurfaceSnapshot Snapshot)>? openingSnapshots = _openingSnapshots;
            bool bakeExpected = _bakeExpected;
            bool phongShading = _phongShading;
            float sampleSpacing = _sampleSpacing;
            bool repainted = _repainted;
            EditorWorldMegaBatch.Plan? megaPlan = _workerMegaPlan;
            int maxWorkers = EditorLightBake.BakeRunning
                ? 1
                : Math.Max(1, Math.Min(System.Environment.ProcessorCount - 1, 2));
            CancellationToken token = _cts.Token;
            _workerTask = Task.Run<DirtyWorkerOutput?>(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    VmapDocument snapshot = surfaceSnapshot.Hydrate(token);
                    token.ThrowIfCancellationRequested();
                    IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfacesForCells(
                        snapshot, workerOptions, dirtyCopy, CellSize, maxWorkers);
                    token.ThrowIfCancellationRequested();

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
                    if (newPortalHashes is not null || oldPortalHashes.Count > 0)
                    {
                        foreach (var cell in dirtyCopy)
                        {
                            oldPortalHashes.TryGetValue(cell, out var oldVal);
                            (int TriCount, ulong HashSum) newVal = default;
                            if (newPortalHashes is not null)
                                newPortalHashes.TryGetValue(cell, out newVal);
                            if (oldVal != newVal)
                                return new DirtyWorkerOutput(true, Array.Empty<((int, int, int), Dictionary<string, CellSurface>)>(), false, false, 0,
                                    $"world-portal-cell:{cell} old={oldVal.TriCount}/{oldVal.HashSum:X} new={newVal.TriCount}/{newVal.HashSum:X}");
                        }
                    }
                    if (newLiquidHashes is not null || oldLiquidHashes.Count > 0)
                    {
                        foreach (var cell in dirtyCopy)
                        {
                            oldLiquidHashes.TryGetValue(cell, out var oldVal);
                            (int TriCount, ulong HashSum) newVal = default;
                            if (newLiquidHashes is not null)
                                newLiquidHashes.TryGetValue(cell, out newVal);
                            if (oldVal != newVal)
                                return new DirtyWorkerOutput(true, Array.Empty<((int, int, int), Dictionary<string, CellSurface>)>(), false, false, 0,
                                    $"liquid-surface-cell:{cell} old={oldVal.TriCount}/{oldVal.HashSum:X} new={newVal.TriCount}/{newVal.HashSum:X}");
                        }
                    }

                    var cells = new Dictionary<(int X, int Y, int Z), Dictionary<string, CellSurface>>();
                    Func<VmapSurface, CellSurface> createCell = static s =>
                        new CellSurface(s.Material, s.StackKey, s.ExtraLayers, s.BlendAtlasPage);
                    Action<CellSurface, VmapSurface, int, int, int> addTriangle = bakeExpected
                        ? static (cell, s, i0, i1, i2) => cell.Uncut.Add((s, i0, i1, i2))
                        : static (cell, s, i0, i1, i2) => cell.AddTriangle(s, i0, i1, i2);

                    for (int i = 0; i < surfaces.Count; i++)
                    {
                        if (isPortalSurf is not null && isPortalSurf[i])
                            continue;
                        if (!repainted || !MapInterpreter.IsPaintedMark(surfaces[i].Material))
                            VmapGeometryBuilder.BucketSurfaceTriangles(cells, surfaces[i], CellSize, createCell, addTriangle);
                    }
                    if (openingSnapshots is { Count: > 0 })
                    {
                        VmapSurfaceOptions openOpts = workerOptions with
                        {
                            HiddenSubmodels = null,
                            HiddenPatches = null,
                            CullOccludedFaces = false,
                        };
                        foreach ((int submodel, VmapSurfaceSnapshot openSnap) in openingSnapshots)
                        {
                            token.ThrowIfCancellationRequested();
                            VmapDocument part = openSnap.Hydrate(token);
                            VmapEntity owner = openings[submodel];
                            bool screen = owner.ClassName != "trigger_warpzone";
                            foreach (VmapSurface surface in VmapGeometryBuilder.BuildSurfaces(part, openOpts))
                            {
                                bool isPortal = screen || IsWarpzoneDecorShader(assets, surface.Material)
                                    || IsPortalCameraShader(assets, surface.Material);
                                if (!isPortal)
                                    VmapGeometryBuilder.BucketSurfaceTriangles(cells, surface, CellSize, createCell, addTriangle);
                            }
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    var parallelOpts = new ParallelOptions
                    {
                        CancellationToken = token,
                        MaxDegreeOfParallelism = maxWorkers,
                    };
                    bool colorsPrecomputed = false;
                    int sampledBakeGen = 0;
                    if (bakeExpected && cells.Count > 0)
                    {
                        CellSurface[] uncut = [.. cells.Values.SelectMany(static c => c.Values).Where(static c => c.Uncut.Count > 0)];
                        if (uncut.Length > 0)
                        {
                            if (maxWorkers == 1)
                            {
                                for (int i = 0; i < uncut.Length; i++)
                                {
                                    token.ThrowIfCancellationRequested();
                                    CellSurface cell = uncut[i];
                                    foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                                        AppendBakedTriangle(cell, s, i0, i1, i2, sampleSpacing);
                                    cell.Uncut = [];
                                    cell.ClearCutTable();
                                    cell.PrepareTangents();
                                }
                            }
                            else
                            {
                                Parallel.For(0, uncut.Length, parallelOpts, i =>
                                {
                                    CellSurface cell = uncut[i];
                                    foreach ((VmapSurface s, int i0, int i1, int i2) in cell.Uncut)
                                        AppendBakedTriangle(cell, s, i0, i1, i2, sampleSpacing);
                                    cell.Uncut = [];
                                    cell.ClearCutTable();
                                    cell.PrepareTangents();
                                });
                            }
                        }

                        token.ThrowIfCancellationRequested();
                        if (phongShading)
                            SmoothShadingNormals(cells, assets);

                        token.ThrowIfCancellationRequested();
                        if (uncut.Length > 0)
                        {
                            bool canResample = EditorLightBake.CacheReady && !EditorLightBake.BakeRunning;
                            if (canResample)
                                sampledBakeGen = EditorLightBake.CacheGeneration;
                            if (maxWorkers == 1)
                            {
                                for (int i = 0; i < uncut.Length; i++)
                                {
                                    if (canResample)
                                        uncut[i].ResampleColors();
                                    else
                                        uncut[i].EnsureDeluxe();
                                }
                            }
                            else
                            {
                                Parallel.For(0, uncut.Length, parallelOpts, i =>
                                {
                                    if (canResample)
                                        uncut[i].ResampleColors();
                                    else
                                        uncut[i].EnsureDeluxe();
                                });
                            }
                            colorsPrecomputed = canResample;
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    var ordered = cells.Keys
                        .Where(dirtyCopy.Contains)
                        .OrderBy(static k => k.X)
                        .ThenBy(static k => k.Y)
                        .ThenBy(static k => k.Z)
                        .Select(k => (k, cells[k]))
                        .ToArray();

                    bool megaFolded = false;
                    if (megaPlan is not null)
                    {
                        for (int i = 0; i < ordered.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            FoldCellWithMegaBatch(ordered[i].Item2, megaPlan, retainPerVertexAlbedo: false);
                        }
                        megaFolded = true;
                    }

                    // Pre-pack vertex/color/deluxe/tangent arrays and trim retained lists off the main thread
                    // whenever main-thread StepCommit won't need to re-bake colors — eliminates the ~18 MB /
                    // ~31 ms single-cell upload hitch on huge maps like catharsis.
                    bool colorsReady = !bakeExpected || colorsPrecomputed;
                    if (colorsReady && ordered.Length > 0)
                    {
                        float encodeRange = EditorLightBake.EncodeRange;
                        bool litReq = LitRequested;
                        for (int i = 0; i < ordered.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            foreach (CellSurface cs in ordered[i].Item2.Values)
                            {
                                cs.PreparePackedBuffers(litReq, encodeRange);
                                if (litReq)
                                    cs.TrimForWorker();
                            }
                        }
                    }

                    return new DirtyWorkerOutput(false, ordered, colorsPrecomputed, megaFolded, sampledBakeGen);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            });
        }

        public VmapDocument Document { get; }
        public bool LitRequested { get; }
        public int ViewKey { get; }
        public int ModeKey { get; }
        public int GeometryVersion { get; }
        public int BlendVersion { get; }
        public bool IsWorkerCompleted => _workerTask is { IsCompleted: true };

        public void Cancel()
        {
            _canceled = true;
            _capture = null;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            if (_stagedRoot is not null && GodotObject.IsInstanceValid(_stagedRoot))
                _stagedRoot.QueueFree();
            _stagedRoot = null;
            _stagedLiveCells = null;
            _stagedCellNodes = null;
            _output = null;
        }

        /// <summary>
        /// Incrementally stage and commit the finished dirty cells onto <paramref name="worldRoot"/> within
        /// <paramref name="budgetMs"/> per frame so edits touching dozens of cells on huge maps never create a
        /// single-frame upload hitch. Returns <c>true</c> once all dirty cells are swapped onto screen; returns
        /// <c>false</c> with <paramref name="fallbackToFull"/> false while still staging, or true if a full build
        /// is needed.
        /// </summary>
        public bool StepCommit(
            Node3D worldRoot,
            VmapDocument liveDoc,
            bool resampleBake,
            double budgetMs,
            out bool fallbackToFull)
        {
            fallbackToFull = false;
            if (_canceled || _workerTask is null || !_workerTask.IsCompleted)
                return false;

            if (!_prepared)
            {
                DirtyWorkerOutput? output;
                try
                {
                    output = _workerTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    VortexArena.Common.Diagnostics.Log.Warn($"[VmapMapBuilder] background dirty-cell build failed ({ex.Message}); falling back.");
                    fallbackToFull = true;
                    return false;
                }
                finally
                {
                    _cts.Dispose();
                }

                if (_canceled || output is null || output.FullRebuildRequired
                    || !GodotObject.IsInstanceValid(worldRoot)
                    || !ReferenceEquals(worldRoot, _liveWorldRoot)
                    || _activeLightmapAtlas is not null
                    || (output.MegaFolded && !ReferenceEquals(_liveMegaPlan, _workerMegaPlan))
                    || !IsBlendAtlasCompatible(liveDoc, _blendPageSize))
                {
                    if (!_canceled)
                    {
                        string reason = output is null ? "null-output"
                            : output.FullRebuildRequired ? (output.FallbackDetail ?? "portal-or-liquid-changed")
                            : !GodotObject.IsInstanceValid(worldRoot) ? "invalid-root"
                            : !ReferenceEquals(worldRoot, _liveWorldRoot) ? "root-changed"
                            : _activeLightmapAtlas is not null ? "atlas-active"
                            : "blend-atlas-changed";
                        VortexArena.Common.Diagnostics.Log.Warn($"[VmapMapBuilder] dirty-cell commit fallback ({reason}); rebuilding full world.");
                    }
                    fallbackToFull = !_canceled;
                    return false;
                }

                if (resampleBake)
                    EditorLightBake.BeginCached();
                try
                {
                    if (EditorLightBake.Active != _bakeExpected)
                    {
                        VortexArena.Common.Diagnostics.Log.Warn(
                            $"[VmapMapBuilder] dirty-cell commit fallback (bakeActive={EditorLightBake.Active} != expected={_bakeExpected}); rebuilding full world.");
                        fallbackToFull = true;
                        return false;
                    }

                    Lit = LitRequested;
                    _sampledBakeGen = output.SampledBakeGen;
                    if (EditorLightBake.Active && output.OrderedCells.Length > 0)
                    {
                        var bakeCells = new List<CellSurface>();
                        foreach ((_, Dictionary<string, CellSurface> byMat) in output.OrderedCells)
                        foreach (CellSurface cs in byMat.Values)
                        {
                            cs.AlbedoAverage = AverageAlbedo(_assets, cs.Material);
                            bakeCells.Add(cs);
                        }
                        bool skipColorPass = (EditorLightBake.Deferred || EditorLightBake.Resampling)
                            && (!EditorLightBake.CacheReady || output.ColorsPrecomputed);
                        if (!skipColorPass && bakeCells.Count > 0)
                        {
                            _sampledBakeGen = EditorLightBake.CacheGeneration;
                            EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].BakeColors());
                            if (!EditorLightBake.Deferred && EditorLightBake.BounceActive && EditorLightBake.BuildBounceLights() > 0)
                                EditorLightBake.RunBudgeted(bakeCells.Count, i => bakeCells[i].AddBounceColors());
                        }
                    }
                }
                finally
                {
                    if (resampleBake)
                        EditorLightBake.End();
                }

                _output = output;
                _stagedRoot = new Node3D { Name = "VmapDirtyStage" };
                _stagedLiveCells = new List<((int X, int Y, int Z) Key, CellPart Part)>(output.OrderedCells.Length);
                _stagedCellNodes = new Dictionary<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)>(output.OrderedCells.Length);
                _uploadIndex = 0;
                _prepared = true;
            }

            if (_canceled || _output is null || _stagedRoot is null || _stagedLiveCells is null || _stagedCellNodes is null
                || !GodotObject.IsInstanceValid(worldRoot) || !ReferenceEquals(worldRoot, _liveWorldRoot))
            {
                fallbackToFull = !_canceled;
                return false;
            }

            if (resampleBake)
                EditorLightBake.BeginCached();
            int? prevUploadGen = _uploadSampledBakeGen;
            _uploadSampledBakeGen = _bakeExpected ? _sampledBakeGen : null;
            try
            {
                Lit = LitRequested;
                bool foldMega = LitRequested && _bakeExpected && _liveMegaPlan is not null && !_liveMegaPlan.AtlasMode && !_output.MegaFolded;
                long start = Stopwatch.GetTimestamp();
                var ordered = _output.OrderedCells;
                while (_uploadIndex < ordered.Length)
                {
                    ((int X, int Y, int Z) key, Dictionary<string, CellSurface> byStack) = ordered[_uploadIndex++];
                    if (foldMega)
                        FoldCellWithMegaBatch(byStack, _liveMegaPlan!, retainPerVertexAlbedo: false);
                    BuildAndAttachCellNode(_stagedRoot, key, byStack, _assets, LitRequested, _stagedLiveCells, _stagedCellNodes);
                    if (_uploadIndex < ordered.Length && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                        return false;
                }

                // Atomically swap staged dirty cell nodes onto the live world root.
                foreach ((int X, int Y, int Z) key in _dirtyCells)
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
                    && !_dirtyCells.Contains(LiveCells[doneBeforeSwap].Key);
                int removedBeforeCursor = 0;
                if (RecolorRemaining > 0)
                {
                    for (int i = 0; i < doneBeforeSwap && i < LiveCells.Count; i++)
                        if (_dirtyCells.Contains(LiveCells[i].Key))
                            removedBeforeCursor++;
                }

                LiveCells.RemoveAll(entry => _dirtyCells.Contains(entry.Key));

                foreach (KeyValuePair<(int X, int Y, int Z), (Node3D Node, CellPart[] Parts)> kv in _stagedCellNodes)
                {
                    _stagedRoot.RemoveChild(kv.Value.Node);
                    worldRoot.AddChild(kv.Value.Node);
                    _liveCellNodes[kv.Key] = kv.Value;
                }
                RebuildDirtyShadowBlocks(worldRoot, _dirtyCells, LitRequested);
                int addedCount = _stagedLiveCells.Count;
                LiveCells.AddRange(_stagedLiveCells);
                _stagedRoot.QueueFree();
                _stagedRoot = null;
                _stagedLiveCells = null;
                _stagedCellNodes = null;
                _output = null;

                if (RecolorRemaining > 0)
                    AdjustRecolorAfterDirtySwap(doneBeforeSwap - removedBeforeCursor, preserveActiveCellProgress);
                else if (_bakeExpected && EditorLightBake.CacheReady
                    && EditorLightBake.CacheGeneration != _sampledBakeGen && addedCount > 0)
                    BeginRecolorTail(addedCount);
                else if (addedCount > 0)
                    ReleaseIdleTangents(LiveCells, LiveCells.Count - addedCount);
                return true;
            }
            finally
            {
                _uploadSampledBakeGen = prevUploadGen;
                if (resampleBake)
                    EditorLightBake.End();
            }
        }
    }

    public static BackgroundDirtyCellBuild BeginBackgroundDirtyCellsBuild(
        VmapDocument doc,
        AssetSystem assets,
        IReadOnlySet<(int X, int Y, int Z)> dirtyCells,
        VmapSurfaceOptions options,
        bool lit,
        bool bakeExpected,
        bool phongShading,
        float sampleSpacing,
        int viewKey,
        int modeKey,
        int geometryVersion,
        int blendVersion,
        Func<int>? geometryRevisionProvider = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(dirtyCells);
        ArgumentNullException.ThrowIfNull(options);
        return new BackgroundDirtyCellBuild(
            doc, assets, dirtyCells, options, lit, bakeExpected, phongShading, sampleSpacing,
            viewKey, modeKey, geometryVersion, blendVersion, geometryRevisionProvider);
    }
}
