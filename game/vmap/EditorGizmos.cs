using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Draws the editor's overlay geometry (design doc §11.4): the hover highlight, the selection outline, the
/// ghost preview of an in-flight drag, the snap hint, and the wireframe the orthographic view is made of.
///
/// Everything is line geometry rebuilt into one <see cref="ImmediateMesh"/>. Lines rather than shaded
/// handles because an editor overlay has to be legible against arbitrary level art, and because a line mesh
/// costs one draw call for the whole overlay. The material is unshaded with depth testing OFF, so a selection
/// stays visible through the wall in front of it — the standard editor behaviour, and the reason you can grab
/// a face you know is there without first flying around to see it.
///
/// The world wireframe is expensive to build (every brush's windings) so it is cached and only rebuilt when
/// <see cref="EditorController.GeometryVersion"/> changes, i.e. after an actual edit rather than every frame.
/// </summary>
public sealed partial class EditorGizmos : Node3D
{
    private static readonly Color HoverColor = new(1f, 0.85f, 0.3f, 0.9f);
    private static readonly Color SelectionColor = new(0.35f, 0.9f, 1f, 0.95f);
    private static readonly Color StartGhostColor = new(0.60f, 0.78f, 0.96f, 0.34f);
    private static readonly Color GhostColor = new(0.4f, 1f, 0.55f, 0.85f);
    private static readonly Color SnapColor = new(1f, 0.4f, 0.85f, 1f);
    private static readonly Color SnapGuideColor = new(0.55f, 0.80f, 1f, 0.95f);
    private static readonly Color PlayerGhostWireColor = new(0.42f, 0.88f, 1f, 0.85f);
    private static readonly Color PlayerGhostEyeColor = new(1f, 0.78f, 0.25f, 0.95f);
    private static readonly Color PlayerGhostCrouchColor = new(0.42f, 0.88f, 1f, 0.40f);
    private static readonly Color ReachRefFloorColor = new(0.75f, 0.90f, 1f, 0.75f);
    private static readonly Color WireColor = new(0.55f, 0.65f, 0.75f, 0.5f);

    /// <summary>Half-size of the cross drawn at a picked vertex, in world units.</summary>
    private const float VertexMarker = 4f;

    private EditorController? _controller;
    private MeshInstance3D _overlay = null!;
    private MeshInstance3D _wireframe = null!;
    private ArrayMesh _overlayMesh = null!;
    private StandardMaterial3D _wireframeMat = null!;
    private int _builtGeometryVersion = -1;
    private VmapDocument? _builtWireDoc;
    private bool _builtWireTools;
    private int _builtWireVisVersion = -1;
    private float _builtWireAlpha = -1f;
    private bool _wireframeVisible;
    private bool _hasOverlaySig;
    private ulong _lastOverlaySig;

    // Async chunked wireframe builder for huge maps (>= 2048 brushes) so toggling ortho view never freezes
    // the main thread for ~1.4s building millions of edge vertices on 75,000-brush maps like catharsis.
    private const int AsyncWireframeBrushThreshold = 2048;
    private WireframeBuildJob? _wireframeJob;

    private sealed class WireframeBuildJob
    {
        private readonly record struct BrushItem(
            NVec3[][]? CachedWindings,
            int PlaneStart,
            int PlaneCount,
            ulong DrawableMask,
            bool[]? DrawableOverflow);

        private readonly VmapDocument _doc;
        private readonly bool _includeTools;
        private readonly HashSet<int> _hiddenSubmodels;
        private readonly VmapVisibility? _visibility;
        private readonly List<BrushItem> _items;
        private readonly List<VmapPlane> _planes = new();
        private readonly System.Threading.CancellationTokenSource _cts = new();
        private int _cursor;
        private System.Threading.Tasks.Task<Vector3[]?>? _worker;
        private bool _canceled;

        public WireframeBuildJob(EditorController c, VmapDocument doc)
        {
            _doc = doc;
            Document = doc;
            GeometryVersion = c.GeometryVersion;
            IncludeTools = c.IncludeToolBrushes;
            VisVersion = c.Visibility.Version;
            _includeTools = c.IncludeToolBrushes;
            _hiddenSubmodels = c.PickIndex.HiddenSubmodels;
            _visibility = c.Visibility;
            _items = new List<BrushItem>(Math.Min(doc.Brushes.Count, 16384));
        }

        public VmapDocument Document { get; }
        public int GeometryVersion { get; }
        public bool IncludeTools { get; }
        public int VisVersion { get; }
        public bool IsWorkerStarted => _worker is not null;
        public bool IsWorkerCompleted => _worker is { IsCompleted: true };

        public void Cancel()
        {
            _canceled = true;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        /// <summary>Capture up to <paramref name="brushBudget"/> brushes within <paramref name="maxMillis"/> ms, then launch worker.</summary>
        public void StepCapture(int brushBudget = 4096, double maxMillis = 1.5)
        {
            if (_canceled || _worker is not null)
                return;

            long startTicks = maxMillis > 0.0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            long budgetTicks = maxMillis > 0.0
                ? (long)(maxMillis * System.Diagnostics.Stopwatch.Frequency / 1000.0)
                : long.MaxValue;
            List<VmapBrush> brushes = _doc.Brushes;
            int end = Math.Min(brushes.Count, _cursor + brushBudget);
            int processed = 0;
            int actualEnd = _cursor;
            for (int i = _cursor; i < end; i++)
            {
                if (processed > 0 && (processed & 255) == 0
                    && System.Diagnostics.Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;
                actualEnd = i + 1;
                processed++;
                VmapBrush b = brushes[i];
                if (b.IsToolBrush && !_includeTools)
                    continue;
                if (b.SubmodelIndex != 0 && _hiddenSubmodels.Contains(b.SubmodelIndex))
                    continue;
                if (_visibility is not null && !_visibility.IsBrushVisible(b))
                    continue;

                List<VmapFace> faces = b.Faces;
                int fc = faces.Count;
                ulong drawMask = 0;
                bool[]? drawOverflow = fc > 64 ? new bool[fc - 64] : null;
                bool anyDrawable = false;
                for (int fi = 0; fi < fc; fi++)
                {
                    VmapFace f = faces[fi];
                    bool drawable = (f.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0
                        && !VmapBrush.IsToolMaterial(f.Material);
                    if (!drawable)
                        continue;
                    anyDrawable = true;
                    if (fi < 64) drawMask |= 1UL << fi;
                    else drawOverflow![fi - 64] = true;
                }
                if (!anyDrawable)
                    continue;

                if (VmapWinding.TryGetCachedBrushWindings(b, out NVec3[][] cachedWindings))
                {
                    _items.Add(new BrushItem(cachedWindings, 0, 0, drawMask, drawOverflow));
                }
                else
                {
                    int pStart = _planes.Count;
                    for (int fi = 0; fi < fc; fi++)
                        _planes.Add(faces[fi].Plane);
                    _items.Add(new BrushItem(null, pStart, fc, drawMask, drawOverflow));
                }
            }
            _cursor = actualEnd;
            if (_cursor < brushes.Count)
                return;

            BrushItem[] itemsArr = _items.ToArray();
            VmapPlane[] planesArr = _planes.ToArray();
            _items.Clear();
            _planes.Clear();
            System.Threading.CancellationToken token = _cts.Token;
            _worker = System.Threading.Tasks.Task.Run<Vector3[]?>(() =>
            {
                try
                {
                    return BuildVerticesWorker(itemsArr, planesArr, token);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            });
        }

        public bool TryTakeVertices(out Vector3[]? verts)
        {
            verts = null;
            if (_canceled || _worker is not { IsCompleted: true })
                return false;
            try
            {
                verts = _worker.GetAwaiter().GetResult();
            }
            finally
            {
                _cts.Dispose();
            }
            return !_canceled;
        }

        private static bool FaceDraws(in BrushItem item, int fi)
            => fi < 64
                ? (item.DrawableMask & (1UL << fi)) != 0
                : (item.DrawableOverflow is not null && (uint)(fi - 64) < (uint)item.DrawableOverflow.Length && item.DrawableOverflow[fi - 64]);

        private static Vector3[] BuildVerticesWorker(BrushItem[] items, VmapPlane[] planes, System.Threading.CancellationToken token)
        {
            int n = items.Length;
            if (n == 0)
                return Array.Empty<Vector3>();

            var perBrushWindings = new NVec3[n][][];
            var edgeCounts = new int[n];
            var opts = new System.Threading.Tasks.ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount - 1, 4)),
            };
            System.Threading.Tasks.Parallel.For(0, n, opts, i =>
            {
                BrushItem item = items[i];
                NVec3[][] windings;
                if (item.CachedWindings is { } cw)
                {
                    windings = cw;
                }
                else
                {
                    windings = VmapWinding.BuildWindingsFromPlanes(planes.AsSpan(item.PlaneStart, item.PlaneCount));
                }
                perBrushWindings[i] = windings;
                int edges = 0;
                for (int fi = 0; fi < windings.Length; fi++)
                {
                    if (!FaceDraws(in item, fi))
                        continue;
                    int len = windings[fi].Length;
                    if (len >= 3)
                        edges += len;
                }
                edgeCounts[i] = edges;
            });

            token.ThrowIfCancellationRequested();
            var offsets = new int[n];
            int totalEdges = 0;
            for (int i = 0; i < n; i++)
            {
                offsets[i] = totalEdges * 2;
                totalEdges += edgeCounts[i];
            }
            if (totalEdges == 0)
                return Array.Empty<Vector3>();

            var verts = new Vector3[totalEdges * 2];
            System.Threading.Tasks.Parallel.For(0, n, opts, i =>
            {
                if (edgeCounts[i] == 0)
                    return;
                BrushItem item = items[i];
                NVec3[][] windings = perBrushWindings[i];
                int dst = offsets[i];
                for (int fi = 0; fi < windings.Length; fi++)
                {
                    if (!FaceDraws(in item, fi))
                        continue;
                    NVec3[] w = windings[fi];
                    int len = w.Length;
                    if (len < 3)
                        continue;
                    Vector3 prev = Coords.ToGodot(w[0]);
                    Vector3 first = prev;
                    for (int k = 1; k < len; k++)
                    {
                        Vector3 cur = Coords.ToGodot(w[k]);
                        verts[dst++] = prev;
                        verts[dst++] = cur;
                        prev = cur;
                    }
                    verts[dst++] = prev;
                    verts[dst++] = first;
                }
            });
            return verts;
        }
    }

    /// <summary>Show the full world wireframe (the orthographic view's geometry, and a 3D debug overlay).</summary>
    public bool ShowWorldWireframe
    {
        get => _wireframeVisible;
        set
        {
            _wireframeVisible = value;
            if (_wireframe is not null)
                _wireframe.Visible = value;
        }
    }

    public void Attach(EditorController controller) => _controller = controller;

    public override void _Ready()
    {
        Name = "EditorGizmos";

        _overlayMesh = new ArrayMesh();
        _overlay = new MeshInstance3D
        {
            Name = "Overlay",
            Mesh = _overlayMesh,
            MaterialOverride = LineMaterial(depthTest: false),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            // The overlay spans wherever the selection is; a generous AABB keeps it from being culled when the
            // camera looks away from the mesh's own origin.
            CustomAabb = new Aabb(new Vector3(-1e6f, -1e6f, -1e6f), new Vector3(2e6f, 2e6f, 2e6f)),
        };
        AddChild(_overlay);

        _wireframeMat = LineMaterial(depthTest: true);
        _wireframeMat.VertexColorUseAsAlbedo = false;
        _wireframeMat.AlbedoColor = WireColor;
        _wireframe = new MeshInstance3D
        {
            Name = "Wireframe",
            MaterialOverride = _wireframeMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            Visible = false,
            CustomAabb = new Aabb(new Vector3(-1e6f, -1e6f, -1e6f), new Vector3(2e6f, 2e6f, 2e6f)),
        };
        AddChild(_wireframe);
    }

    public override void _Process(double delta)
    {
        using var _scope = Client.FrameProfiler.Scope("editor.gizmos");

        if (_controller is null || !_controller.Active || _controller.Document is null)
        {
            if (_overlay.Visible) _overlay.Visible = false;
            if (_wireframe.Visible) _wireframe.Visible = false;
            CancelWireframeJob();
            return;
        }

        _overlay.Visible = true;
        float wireAlphaNow = _controller.Ortho?.WireAlpha ?? 1f;
        bool showWire = _wireframeVisible && wireAlphaNow > 0.001f;
        _wireframe.Visible = showWire;

        RebuildOverlay();

        if (showWire)
        {
            VmapDocument doc = _controller.Document;
            int geomVer = _controller.GeometryVersion;
            bool incTools = _controller.IncludeToolBrushes;
            int visVer = _controller.Visibility.Version;
            bool wireCurrent = ReferenceEquals(_builtWireDoc, doc)
                && _builtGeometryVersion == geomVer
                && _builtWireTools == incTools
                && _builtWireVisVersion == visVer;
            if (!wireCurrent)
            {
                if (doc.Brushes.Count < AsyncWireframeBrushThreshold)
                {
                    CancelWireframeJob();
                    RebuildWorldWireframe();
                    _builtWireDoc = doc;
                    _builtGeometryVersion = geomVer;
                    _builtWireTools = incTools;
                    _builtWireVisVersion = visVer;
                }
                else
                {
                    StepAsyncWorldWireframe(doc, geomVer, incTools, visVer);
                }
            }
            else
            {
                CancelWireframeJob();
            }
            if (MathF.Abs(_builtWireAlpha - wireAlphaNow) > 0.001f)
            {
                _builtWireAlpha = wireAlphaNow;
                _wireframeMat.AlbedoColor = new Color(WireColor.R, WireColor.G, WireColor.B, WireColor.A * wireAlphaNow);
            }
        }
        else
        {
            CancelWireframeJob();
        }
    }

    private void CancelWireframeJob()
    {
        if (_wireframeJob is not null)
        {
            _wireframeJob.Cancel();
            _wireframeJob = null;
        }
    }

    private void StepAsyncWorldWireframe(VmapDocument doc, int geomVer, bool incTools, int visVer)
    {
        if (_wireframeJob is not null
            && (!ReferenceEquals(_wireframeJob.Document, doc)
                || _wireframeJob.GeometryVersion != geomVer
                || _wireframeJob.IncludeTools != incTools
                || _wireframeJob.VisVersion != visVer))
        {
            CancelWireframeJob();
        }

        _wireframeJob ??= new WireframeBuildJob(_controller!, doc);
        if (!_wireframeJob.IsWorkerStarted)
        {
            _wireframeJob.StepCapture(4096);
            return;
        }
        if (!_wireframeJob.IsWorkerCompleted)
            return;

        WireframeBuildJob finished = _wireframeJob;
        _wireframeJob = null;
        if (!finished.TryTakeVertices(out Vector3[]? verts))
            return;

        if (verts is null || verts.Length == 0)
        {
            _wireframe.Mesh = null;
        }
        else
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            var mesh = new ArrayMesh();
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, arrays);
            _wireframe.Mesh = mesh;
        }

        _builtWireDoc = doc;
        _builtGeometryVersion = geomVer;
        _builtWireTools = incTools;
        _builtWireVisVersion = visVer;
    }

    // =============================================================================================
    //  Per-frame overlay
    // =============================================================================================

    private bool TryComputeStaticOverlaySig(EditorController c, VmapDocument doc, out ulong sig)
    {
        sig = 0;
        // Dynamic interactive modes and in-flight incremental jump-pad arc jobs always rebuild until ready.
        if (c.IsDragging || c.ShapeBuilder.IsActive
            || c.ShowPlayerGhost || c.ShowReachOverlay || c.ShowVertices || c.ShowCollision
            || c.Tool == EditorTool.Clip || c.Mode == ToolMode.Paste
            || (c.Tool == EditorTool.Patch && c.Mode == ToolMode.ControlPoints)
            || c.HandleList.Count > 0
            || (c.ShowJumpPadArcs && (!_cachedArcsBuilt || !ReferenceEquals(doc, _cachedLinksDoc)
                || c.GeometryVersion != _cachedLinksGeomVersion || doc.Blocks.BlockVersion != _cachedLinksBlockVersion)))
        {
            return false;
        }

        ulong h = 14695981039346656037UL;
        static ulong Mix(ulong acc, ulong v) => (acc ^ v) * 1099511628211UL;
        h = Mix(h, (ulong)(uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(doc));
        h = Mix(h, (ulong)(uint)c.GeometryVersion);
        h = Mix(h, (ulong)doc.Blocks.BlockVersion);
        h = Mix(h, (c.BlocksWorkspaceActive ? 1UL : 0UL) | (c.DecorateWorkspaceActive ? 2UL : 0UL));
        h = Mix(h, (c.ShowEntityLinks ? 1UL : 0UL) | (c.ShowJumpPadArcs ? 2UL : 0UL) | (c.IncludeToolBrushes ? 4UL : 0UL));

        if (c.ShowEntityLinks || c.ShowJumpPadArcs)
        {
            NVec3 eye = c.OverlayCenter;
            h = Mix(h, (ulong)(long)MathF.Floor(eye.X * 0.125f));
            h = Mix(h, (ulong)(long)MathF.Floor(eye.Y * 0.125f));
            h = Mix(h, (ulong)(long)MathF.Floor(eye.Z * 0.125f));
        }

        // Blocks workspace overlay depends only on BlocksAim + BlockBuildToolState + BlockSize (plus optional links/arcs).
        // Caching its signature avoids rebuilding & re-uploading the GPU ArrayMesh 150x/sec while idle/flying.
        if (c.BlocksWorkspaceActive)
        {
            BlockBuildToolState state = c.Blocks;
            if (state.PendingTwoClick is not null)
                return false;

            BlocksAimResult aim = c.BlocksAim;
            h = Mix(h, (ulong)(uint)doc.Blocks.BlockSize);
            h = Mix(h, (aim.HasHit ? 1UL : 0UL)
                | (aim.CanBreak ? 2UL : 0UL)
                | (aim.CanPlace ? 4UL : 0UL)
                | (aim.IsDragActive ? 8UL : 0UL)
                | ((ulong)(int)aim.HitKind << 4)
                | ((ulong)(int)aim.DragMode << 8));
            if (aim.HasHit)
            {
                h = Mix(h, (ulong)(uint)aim.HitCell.X);
                h = Mix(h, (ulong)(uint)aim.HitCell.Y);
                h = Mix(h, (ulong)(uint)aim.HitCell.Z);
                h = Mix(h, (ulong)(uint)aim.PlaceCell.X);
                h = Mix(h, (ulong)(uint)aim.PlaceCell.Y);
                h = Mix(h, (ulong)(uint)aim.PlaceCell.Z);
                if (aim.IsDragActive)
                {
                    h = Mix(h, (ulong)(uint)aim.BoxMin.X);
                    h = Mix(h, (ulong)(uint)aim.BoxMin.Y);
                    h = Mix(h, (ulong)(uint)aim.BoxMin.Z);
                    h = Mix(h, (ulong)(uint)aim.BoxMax.X);
                    h = Mix(h, (ulong)(uint)aim.BoxMax.Y);
                    h = Mix(h, (ulong)(uint)aim.BoxMax.Z);
                    h = Mix(h, (ulong)(int)state.ActiveFillMode);
                    if (state.FillStartCell is { } anchor)
                    {
                        h = Mix(h, 1UL);
                        h = Mix(h, (ulong)(uint)anchor.X);
                        h = Mix(h, (ulong)(uint)anchor.Y);
                        h = Mix(h, (ulong)(uint)anchor.Z);
                    }
                    else
                    {
                        h = Mix(h, 0UL);
                    }
                }
                else
                {
                    h = Mix(h, (ulong)(int)state.ActiveSlot.Kind);
                    h = Mix(h, (ulong)(uint)(state.ActiveSlot.ItemId?.GetHashCode(StringComparison.Ordinal) ?? 0));
                    h = Mix(h, (ulong)(int)state.ActiveShape);
                    h = Mix(h, (ulong)(uint)state.ActiveRotation);
                    h = Mix(h, (ulong)(uint)state.ActiveFlags);
                }
            }
            sig = h;
            return true;
        }

        h = Mix(h, (ulong)(int)c.Tool);
        h = Mix(h, (ulong)(int)c.Mode);
        h = Mix(h, c.ColorblindAxes ? 1UL : 0UL);

        if (c.Hover.Hit)
        {
            VmapSelection hs = c.Hover.Selection;
            h = Mix(h, 1UL);
            h = Mix(h, (ulong)(int)hs.Kind);
            h = Mix(h, (ulong)(uint)hs.BrushId);
            h = Mix(h, (ulong)(uint)hs.FaceIndex);
            h = Mix(h, (ulong)(uint)hs.PatchId);
            h = Mix(h, (ulong)(uint)hs.EntityId);
        }
        else
        {
            h = Mix(h, 0UL);
        }

        if (c.Session is { } session)
        {
            IReadOnlyList<VmapSelection> selList = session.Selection;
            h = Mix(h, (ulong)(uint)selList.Count);
            for (int i = 0; i < selList.Count; i++)
            {
                VmapSelection s = selList[i];
                h = Mix(h, (ulong)(int)s.Kind);
                h = Mix(h, (ulong)(uint)s.BrushId);
                h = Mix(h, (ulong)(uint)s.FaceIndex);
                h = Mix(h, (ulong)(uint)s.PatchId);
                h = Mix(h, (ulong)(uint)s.EntityId);
            }
        }

        sig = h;
        return true;
    }

    private void RebuildOverlay()
    {
        EditorController c = _controller!;
        VmapDocument doc = c.Document!;
        if (TryComputeStaticOverlaySig(c, doc, out ulong sig))
        {
            if (_hasOverlaySig && _lastOverlaySig == sig)
                return;
            _hasOverlaySig = true;
            _lastOverlaySig = sig;
        }
        else
        {
            _hasOverlaySig = false;
        }

        _segments.Clear();
        _fills.Clear();

        bool anything = false;

        // --- K4/K5/K6 Blocks workspace: amber ghost box, fill/break volume, stamp preview, and 2-click jump-pad arcs ---
        if (c.BlocksWorkspaceActive)
        {
            anything |= DrawBlocksWorkspaceGhost(c, doc);
            if (c.ShowEntityLinks || c.ShowJumpPadArcs)
                anything |= DrawEntityLinksAndJumpPads(c, doc);
            if (c.ShowPlayerGhost)
                anything |= DrawPlayerSizeGhost(c);
            EmitOverlaySurfaces();
            return;
        }

        if (c.DecorateWorkspaceActive)
        {
            EmitOverlaySurfaces();
            return;
        }

        // --- selection (or start-origin faint wireframe ghost while dragging, H9) ---
        if (c.Session is { } session)
        {
            Color selColor = c.IsDragging ? StartGhostColor : SelectionColor;
            float selFill = c.IsDragging ? 0f : 0.16f;
            foreach (VmapSelection sel in session.Selection)
                anything |= DrawSelection(doc, sel, selColor, NVec3.Zero, fillAlpha: selFill);
        }

        // --- hover (skipped mid-drag: the ghost already says what is moving) ---
        if (!c.IsDragging && c.Hover.Hit)
            anything |= DrawSelection(doc, c.Hover.Selection, HoverColor, NVec3.Zero, fillAlpha: 0.10f);

        // --- drag ghost + snap guide alignment line (H9) ---
        if (c.IsDragging)
        {
            if (c.DragDelta != NVec3.Zero)
            {
                if (c.DragSelection.Kind is VmapSelectionKind.Brush or VmapSelectionKind.Patch or VmapSelectionKind.Entity
                    && c.Session is { } dragSession && dragSession.Selection.Count > 1)
                {
                    foreach (VmapSelection sel in dragSession.Selection)
                        anything |= DrawSelection(doc, sel, GhostColor, c.DragDelta, fillAlpha: 0.22f);
                }
                else
                {
                    anything |= DrawSelection(doc, c.DragSelection, GhostColor, c.DragDelta, fillAlpha: 0.24f);
                }
            }

            // --- snap hint + dashed alignment guide line to DragSnap.Position ---
            VmapPicking.SnapResult snap = c.DragSnap;
            if (snap.Snapped)
            {
                if (snap.TargetPoints is { Count: >= 2 })
                    Line(snap.TargetPoints[0], snap.TargetPoints[1], SnapColor);

                NVec3 guideFrom = c.DragStartPoint + c.DragDelta;
                if ((snap.Position - guideFrom).LengthSquared() > 1f)
                    DrawDashedLine(guideFrom, snap.Position, SnapGuideColor, dashLength: 10f, gapLength: 7f);

                DrawCross(snap.Position, VertexMarker * 1.6f, SnapColor);
                anything = true;
            }
        }

        // --- point entities: EDIT-only boxes from their class descriptors (§11.9) ---
        //
        // Both entity-ish tools draw boxes; which entities they draw is the tool's partition (backlog T2).
        if (c.Tool is EditorTool.Entity or EditorTool.Light)
            anything |= DrawEntityBoxes(c);

        // --- lights: what they REACH, which is the thing a box cannot show (§11.9, backlog T2) ---
        if (c.Tool == EditorTool.Light)
            anything |= DrawLightGizmos(c);

        // --- §11.5 overlays: vertices, and the collision volumes that render nothing ---
        if (c.ShowVertices || c.ShowCollision)
            anything |= DrawOverlays(c, doc);

        // --- T15: entity target links and ballistic jump-pad trajectory arcs ---
        if (c.ShowEntityLinks || c.ShowJumpPadArcs)
            anything |= DrawEntityLinksAndJumpPads(c, doc);

        // --- H10 / §9 scale aids: player-size ghost & ledge reachability overlay ---
        if (c.ShowPlayerGhost)
            anything |= DrawPlayerSizeGhost(c);
        if (c.ShowReachOverlay)
            anything |= DrawReachOverlay(c, doc);

        // --- patch control lattice: the grab targets, drawn as the grid they form (§11.9) ---
        if (c.Tool == EditorTool.Patch && c.Mode == ToolMode.ControlPoints)
            anything |= DrawControlLattice(c);

        // --- clip preview: the clicked points and where the plane crosses the selection (§11.9) ---
        if (c.Tool == EditorTool.Clip)
            anything |= DrawClipPreview(c, doc);

        // --- paste ghost: the clipboard outlined where a click would put it (§11.9) ---
        if (c.Mode == ToolMode.Paste && !c.Clipboard.IsEmpty && c.TryGetPastePoint(out NVec3 pasteAt))
        {
            anything |= DrawClipboardGhost(c, pasteAt);
        }

        // --- T11/T12 Shape Builder live ghost wireframe + translucent wash ---
        if (c.ShapeBuilder.IsActive)
        {
            anything |= DrawShapeBuilderGhost(c);
        }

        // --- manipulator handles: drawn from the SAME list the ray test picks against, so the arrow you can
        //     see and the thing you can grab are one description rather than two that drift apart ---
        if (c.HandleList.Count > 0)
        {
            DrawHandles(c.HandleList, c.HoverHandle, c.ColorblindAxes);
            anything = true;
        }

        // Only open a surface when there is something to put in it: ImmediateMesh errors on SurfaceEnd with no
        // vertices, and an idle editor (nothing hovered, nothing selected) is the common case.
        _ = anything;
        EmitOverlaySurfaces();
    }

    private void EmitOverlaySurfaces()
    {
        _overlayMesh.ClearSurfaces();

        // Fills first, outlines second: batch into ArrayMesh vertex/color arrays (2 native calls total instead
        // of tens of thousands of per-vertex ImmediateMesh SurfaceAddVertex crossings).
        if (_fills.Count > 0)
        {
            int nVerts = _fills.Count * 3;
            var verts = new Vector3[nVerts];
            var colors = new Color[nVerts];
            for (int i = 0; i < _fills.Count; i++)
            {
                (Vector3 fa, Vector3 fb, Vector3 fc, Color color) = _fills[i];
                int o = i * 3;
                verts[o] = fa; verts[o + 1] = fb; verts[o + 2] = fc;
                colors[o] = color; colors[o + 1] = color; colors[o + 2] = color;
            }
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            _overlayMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        }

        if (_segments.Count == 0)
            return;

        {
            int nVerts = _segments.Count * 2;
            var verts = new Vector3[nVerts];
            var colors = new Color[nVerts];
            for (int i = 0; i < _segments.Count; i++)
            {
                (Vector3 a, Vector3 b, Color color) = _segments[i];
                int o = i * 2;
                verts[o] = a; verts[o + 1] = b;
                colors[o] = color; colors[o + 1] = color;
            }
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            _overlayMesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, arrays);
        }
    }

    // Axis colours follow the universal convention (X red, Y green, Z blue) so the handles are readable
    // without a legend.
    private static readonly Color AxisX = new(1f, 0.3f, 0.3f, 1f);
    private static readonly Color AxisY = new(0.4f, 1f, 0.4f, 1f);
    private static readonly Color AxisZ = new(0.45f, 0.6f, 1f, 1f);
    private static readonly Color AxisActive = new(1f, 0.95f, 0.4f, 1f);

    /// <summary>
    /// Draw the manipulator from the built handle list. The kinds are visually distinct at a glance — straight
    /// arrows translate, curved arcs rotate, boxed stubs scale — because the mode is otherwise invisible state
    /// and acting in the wrong one is an easy, annoying mistake.
    ///
    /// <paramref name="hovered"/> is highlighted, which is what tells the mapper the next click will grab THIS
    /// axis. Under the two-phase model (§11.9) that feedback is not decoration: a click that misses every
    /// handle re-selects instead of transforming, so knowing whether you are on one is the difference between
    /// the edit you meant and starting over.
    /// </summary>
    private void DrawHandles(IReadOnlyList<EditorHandle> handles, EditorHandle? hovered, bool colorblindAxes)
    {
        foreach (EditorHandle h in handles)
        {
            bool active = hovered is { } hv && Same(hv, h);
            Color color = active ? AxisActive : ColorFor(h.Axis, colorblindAxes);

            switch (h.Kind)
            {
                case HandleKind.MoveAxis:
                    DrawArrow(h.Origin, h.Axis, (h.Tip - h.Origin).Length(), color);
                    break;

                case HandleKind.MovePlane:
                    DrawPad(h.Origin, h.Axis, h.Axis2, h.Radius, active ? AxisActive : PadColor);
                    break;

                case HandleKind.RotateRing:
                    DrawRing(h.Origin, h.Axis, h.Radius, color);
                    break;

                case HandleKind.ScaleUniform:
                    DrawBox(h.Tip, h.Radius, active ? AxisActive : UniformColor);
                    break;

                default:
                    DrawScaleHandle(h.Origin, h.Axis * h.Sign, (h.Tip - h.Origin).Length(), color);
                    break;
            }
        }
    }

    /// <summary>Colour of the paste ghost — distinct from the drag ghost, because it is a different promise:
    /// a drag ghost previews a move, this previews something that does not exist yet.</summary>
    private static readonly Color PasteGhostColor = new(0.6f, 0.75f, 1f, 0.85f);

    /// <summary>
    /// Draw every point entity as its descriptor box, coloured the way the definition file says.
    ///
    /// EDIT ONLY, and only with the entity tool up. Two reasons, both from §11.9: PLAYTEST shows the SERVER's
    /// live entities, so drawing the document's would double every pickup; and a level is dense with entities,
    /// so boxing them while a mapper is pushing brushes around would wallpaper the view with volumes they are
    /// not working on.
    ///
    /// Boxes the controller's occlusion sweep says are behind geometry are skipped entirely (backlog T1). The
    /// test is on the CPU and hides the WHOLE box, because the overlay material has depth testing off for the
    /// selection's sake — letting the GPU clip these would leave half-boxes poking through floors, which reads
    /// as broken geometry rather than as hidden.
    /// </summary>
    private bool DrawEntityBoxes(EditorController c)
    {
        int selectedId = 0;
        bool drew = false;

        foreach (VmapPickIndex.EntityEntry ee in c.PickIndex.Entities)
        {
            EntityClassDef def = c.Defs?.GetOrPlaceholder(ee.Entity.ClassName)
                ?? new EntityClassDef { Name = ee.Entity.ClassName };

            bool isHover = c.Hover.Hit && c.Hover.Selection.Kind == VmapSelectionKind.Entity
                           && c.Hover.Selection.EntityId == ee.Entity.Id;
            bool isSelected = c.Session is { } s
                              && s.Selection.Exists(x => x.Kind == VmapSelectionKind.Entity
                                                         && x.EntityId == ee.Entity.Id);

            // Entities the current tool does not own (backlog T2: lights belong to the Light tool and nothing
            // else). A SELECTED one still draws — carrying a selection across a tool switch and watching it
            // vanish, handles and all, would read as the editor having lost it.
            if (!isSelected && !c.ShouldBoxEntity(ee.Entity))
                continue;

            // Hover and selection always draw. Hiding what is selected would leave the manipulator handles —
            // which are drawn depth-off — floating over nothing, and the mapper unable to see what they are
            // about to transform.
            if (!isHover && !isSelected && !c.IsEntityVisible(ee.Entity.Id))
                continue;

            // The class colour is the identity — it is how a mapper tells a spawn from a weapon at a glance —
            // so hover and selection BRIGHTEN it rather than replacing it.
            var color = new Color(def.Color.X, def.Color.Y, def.Color.Z, isSelected ? 1f : 0.72f);
            if (isSelected)
                color = SelectionColor;
            else if (isHover)
                color = HoverColor;

            DrawAabb(ee.Mins, ee.Maxs, color);
            if (isSelected)
                selectedId = ee.Entity.Id;
            drew = true;
        }

        // Draw the targetname->target link of whatever is selected, which is the relationship a mapper
        // otherwise has to reconstruct by reading keys (§11.8's entity inspector arrows, in their simplest form).
        if (selectedId != 0)
            drew |= DrawEntityLinks(c, selectedId);

        return drew;
    }

    private static readonly Color LightRangeColor = new(1f, 0.85f, 0.45f, 0.5f);
    private static readonly Color LightConeColor = new(1f, 0.7f, 0.25f, 0.85f);

    /// <summary>
    /// Draw what a light DOES rather than only where it sits: the sphere it reaches, and for an aimed light
    /// the cone it actually casts (backlog T2).
    ///
    /// The radius comes from <see cref="EditorLighting.RangeForIntensity"/>, the same expression the rig
    /// builds the omni with. A ring drawn from its own formula would be a picture of a light that is not in
    /// the level, and a mapper would tune reach against it and be wrong.
    ///
    /// Only for the SELECTED or HOVERED light. A ring is hundreds of units across and a map has a hundred
    /// lights; drawing them all would wallpaper the view exactly the way the entity-box comment above warns
    /// about, and none of them would be legible.
    /// </summary>
    private bool DrawLightGizmos(EditorController c)
    {
        if (c.Document is not { } doc)
            return false;

        bool drew = false;
        foreach (VmapPickIndex.EntityEntry ee in c.PickIndex.Entities)
        {
            VmapEntity e = ee.Entity;
            if (!c.ShouldBoxEntity(e))
                continue;

            bool isHover = c.Hover.Hit && c.Hover.Selection.Kind == VmapSelectionKind.Entity
                           && c.Hover.Selection.EntityId == e.Id;
            bool isSelected = c.Session is { } s
                              && s.Selection.Exists(x => x.Kind == VmapSelectionKind.Entity
                                                         && x.EntityId == e.Id);
            if (!isHover && !isSelected)
                continue;

            NVec3 at = e.Origin();
            float range = EditorLighting.RangeForIntensity(KeyFloat(e, "light", 300f), c.LightRangeScale);
            if (range > 1f)
            {
                DrawRing(at, new NVec3(1f, 0f, 0f), range, LightRangeColor);
                DrawRing(at, new NVec3(0f, 1f, 0f), range, LightRangeColor);
                DrawRing(at, new NVec3(0f, 0f, 1f), range, LightRangeColor);
                drew = true;
            }

            // An aimed light is a q3map2 spot, and its cone is the one thing about it that cannot be read off
            // the keys — it comes from the radius AND the distance to whatever it points at.
            if (!e.Fields.TryGetValue("target", out string? target) || string.IsNullOrWhiteSpace(target))
                continue;
            if (FindTargetOrigin(doc, target) is not { } aim || aim == at)
                continue;

            float radius = MathF.Max(1f, KeyFloat(e, "radius", EditorLighting.DefaultSpotRadius));
            NVec3 axis = NVec3.Normalize(aim - at);
            DrawRing(aim, axis, radius, LightConeColor);
            (NVec3 u, NVec3 v) = Perpendiculars(axis);
            Line(at, aim + u * radius, LightConeColor);
            Line(at, aim - u * radius, LightConeColor);
            Line(at, aim + v * radius, LightConeColor);
            Line(at, aim - v * radius, LightConeColor);
            drew = true;
        }

        return drew;
    }

    private static float KeyFloat(VmapEntity e, string key, float fallback)
        => e.Fields.TryGetValue(key, out string? text)
            && float.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float v)
            ? v
            : fallback;

    private static NVec3? FindTargetOrigin(VmapDocument doc, string target)
    {
        foreach (VmapEntity e in doc.Entities)
            if (e.Fields.TryGetValue("targetname", out string? name)
                && string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                return e.Origin();
        return null;
    }

    /// <summary>Arrows from the selected entity to everything it targets.</summary>
    private bool DrawEntityLinks(EditorController c, int fromId)
    {
        if (c.Document?.FindEntity(fromId) is not { } from)
            return false;
        if (!from.Fields.TryGetValue("target", out string? target) || target.Length == 0)
            return false;

        bool drew = false;
        foreach (VmapEntity to in c.Document.Entities)
        {
            if (!to.Fields.TryGetValue("targetname", out string? name) || name != target)
                continue;
            Line(from.Origin(), to.Origin(), LinkColor);
            DrawCross(to.Origin(), VertexMarker * 1.5f, LinkColor);
            drew = true;
        }
        return drew;
    }

    /// <summary>Wireframe box from world-space bounds.</summary>
    private void DrawAabb(NVec3 mins, NVec3 maxs, Color color)
    {
        Span<NVec3> corners = stackalloc NVec3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = new NVec3(
                (i & 1) == 0 ? mins.X : maxs.X,
                (i & 2) == 0 ? mins.Y : maxs.Y,
                (i & 4) == 0 ? mins.Z : maxs.Z);

        // 0-1,2-3,4-5,6-7 along X; 0-2,1-3,4-6,5-7 along Y; 0-4,1-5,2-6,3-7 along Z.
        for (int i = 0; i < 8; i++)
        {
            if ((i & 1) == 0) Line(corners[i], corners[i | 1], color);
            if ((i & 2) == 0) Line(corners[i], corners[i | 2], color);
            if ((i & 4) == 0) Line(corners[i], corners[i | 4], color);
        }
    }

    private static readonly Color LinkColor = new(1f, 0.55f, 0.9f, 0.9f);

    private static readonly Color VertexOverlayColor = new(1f, 0.95f, 0.5f, 0.85f);
    private static readonly Color CollisionOverlayColor = new(1f, 0.35f, 0.45f, 0.7f);

    /// <summary>
    /// The §11.5 overlays.
    ///
    /// VERTICES marks every brush corner, which is what turns "these two walls look joined" into a checkable
    /// claim. COLLISION draws the volumes that render NOTHING — playerclip, trigger bounds, the caulk shell —
    /// and that is the one that earns its place: divergence between what you can see and what you can walk
    /// into is invisible by definition until something draws it.
    ///
    /// Both are RANGE-LIMITED around the viewer. A real map is thousands of brushes and marking every corner
    /// of all of them is unreadable as well as expensive.
    /// </summary>
    private bool DrawOverlays(EditorController c, VmapDocument doc)
    {
        NVec3 centre = c.OverlayCenter;
        float range = c.OverlayRange;
        float rangeSq = range * range;
        bool drew = false;

        foreach (VmapBrush b in doc.Brushes)
        {
            if (!VmapWinding.TryGetBounds(b, out NVec3 mins, out NVec3 maxs))
                continue;

            // Cheap reject on the box centre before deriving any windings.
            NVec3 mid = (mins + maxs) * 0.5f;
            if ((mid - centre).LengthSquared() > rangeSq)
                continue;

            bool invisible = b.IsToolBrush;
            if (c.ShowCollision && invisible)
            {
                foreach (NVec3[] w in VmapWinding.BuildBrushWindings(b))
                {
                    if (w.Length < 3)
                        continue;
                    DrawLoop(ToGodot(w, NVec3.Zero), CollisionOverlayColor);
                    drew = true;
                }
            }

            if (c.ShowVertices && !invisible)
            {
                foreach (NVec3 v in VmapWinding.BrushPoints(b))
                {
                    DrawCross(v, VertexMarker, VertexOverlayColor);
                    drew = true;
                }
            }
        }

        return drew;
    }

    private static readonly Color LatticeColor = new(0.55f, 0.75f, 0.95f, 0.8f);
    private static readonly Color ControlColor = new(1f, 0.9f, 0.4f, 1f);

    /// <summary>
    /// Draw the control grid of the selected patches: the lattice lines plus a marker at each control point.
    ///
    /// The lattice matters as much as the points. A patch’s control points sit OFF the surface — that is what
    /// makes it curve — so a bare scatter of markers gives no clue which point bends which part of it. The grid
    /// lines are what turn them back into a shape you can reason about.
    /// </summary>
    private bool DrawControlLattice(EditorController c)
    {
        if (c.Document is not { } doc)
            return false;

        bool drew = false;
        foreach (int patchId in c.SelectedPatchIds())
        {
            if (doc.FindPatch(patchId) is not { } p || !p.IsValid)
                continue;

            for (int row = 0; row < p.Height; row++)
                for (int col = 0; col < p.Width; col++)
                {
                    int i = row * p.Width + col;
                    if (col + 1 < p.Width)
                        Line(p.Controls[i], p.Controls[i + 1], LatticeColor);
                    if (row + 1 < p.Height)
                        Line(p.Controls[i], p.Controls[i + p.Width], LatticeColor);
                }
            drew = true;
        }

        // The grab targets themselves, sized exactly as the ray test sees them.
        foreach (EditorHandle h in c.ControlHandles)
            DrawBox(h.Tip, h.Radius, ControlColor);

        return drew;
    }

    private static readonly Color ClipPointColor = new(1f, 0.45f, 0.35f, 1f);
    private static readonly Color ClipPlaneColor = new(1f, 0.6f, 0.25f, 0.95f);

    /// <summary>
    /// Draw the pending cut: the clicked points, and the polygon where the plane actually crosses each selected
    /// brush.
    ///
    /// Showing the real cross-section rather than an abstract plane is the point. A clip is committed blind
    /// otherwise — the mapper has no way to tell whether the plane grazes a corner or slices cleanly until
    /// after they have applied it and are looking at the result.
    /// </summary>
    private bool DrawClipPreview(EditorController c, VmapDocument doc)
    {
        bool drew = false;

        foreach (NVec3 p in c.ClipPoints)
        {
            DrawCross(p, VertexMarker * 2f, ClipPointColor);
            drew = true;
        }

        if (!c.TryGetClipPlane(out VmapPlane plane) || c.Session is not { } session)
            return drew;

        foreach (int id in session.SelectedBrushIds())
        {
            if (doc.FindBrush(id) is not { } brush)
                continue;

            // The cross-section is the brush's own winding for the cut plane: start from the plane's base
            // polygon and chop it against every face, which is exactly how a brush face is derived.
            List<NVec3>? section = VmapWinding.BaseWindingForPlane(plane);
            if (section is null)
                continue;

            foreach (VmapFace f in brush.Faces)
            {
                section = VmapWinding.ChopWinding(section, f.Plane);
                if (section is null || section.Count < 3)
                    break;
            }
            if (section is null || section.Count < 3)
                continue;

            for (int i = 0; i < section.Count; i++)
                Line(section[i], section[(i + 1) % section.Count], ClipPlaneColor);
            drew = true;
        }

        return drew;
    }

    /// <summary>
    /// Outline the clipboard where a click would place it. Drawn from the CLIPBOARD's own geometry, offset by
    /// the pivot, rather than from anything in the document — the source brushes may have been deleted, or the
    /// clipboard may have come from a different map entirely.
    /// </summary>
    private bool DrawClipboardGhost(EditorController c, NVec3 at)
    {
        NVec3 offset = at - c.Clipboard.Pivot;
        bool drew = false;

        foreach (VmapBrush b in c.Clipboard.Brushes)
        {
            foreach (NVec3[] winding in VmapWinding.BuildBrushWindings(b))
            {
                if (winding.Length < 3)
                    continue;
                DrawLoop(ToGodot(winding, offset), PasteGhostColor);
                drew = true;
            }
        }

        foreach (VmapPatch p in c.Clipboard.Patches)
        {
            // The control lattice rather than a tessellation: it is cheap, it reads clearly as "a curve goes
            // here", and it does not need the pick index (which only knows about the live document).
            for (int row = 0; row < p.Height; row++)
                for (int col = 0; col < p.Width; col++)
                {
                    int i = row * p.Width + col;
                    if (col + 1 < p.Width)
                        Line(p.Controls[i] + offset, p.Controls[i + 1] + offset, PasteGhostColor);
                    if (row + 1 < p.Height)
                        Line(p.Controls[i] + offset, p.Controls[i + p.Width] + offset, PasteGhostColor);
                    drew = true;
                }
        }

        // Point entities have no geometry, so mark them with a box at their pasted origin.
        foreach (VmapEntity e in c.Clipboard.Entities)
        {
            if (e.IsBrushEntity)
                continue;
            DrawBox(e.Origin() + offset, 8f, PasteGhostColor);
            drew = true;
        }

        // A cross at the landing point, so the exact placement is legible even when the ghost is large.
        DrawCross(at, VertexMarker * 2f, PasteGhostColor);
        return drew || true;
    }

    /// <summary>Identity for highlighting: same kind, same axis, same side.</summary>
    private static bool Same(EditorHandle a, EditorHandle b)
        => a.Kind == b.Kind && a.Axis == b.Axis && a.Axis2 == b.Axis2 && a.Sign == b.Sign;

    private static Color ColorFor(NVec3 axis, bool colorblindAxes)
    {
        (Color cx, Color cy, Color cz) = colorblindAxes
            ? EditorHudPalette.AxisColors(true)
            : (AxisX, AxisY, AxisZ);
        if (MathF.Abs(axis.X) > 0.5f && MathF.Abs(axis.Y) < 0.5f && MathF.Abs(axis.Z) < 0.5f) return cx;
        if (MathF.Abs(axis.Y) > 0.5f && MathF.Abs(axis.Z) < 0.5f) return cy;
        if (MathF.Abs(axis.Z) > 0.5f) return cz;
        return UniformColor;
    }

    private static readonly Color PadColor = new(0.9f, 0.85f, 0.4f, 0.75f);
    private static readonly Color UniformColor = new(0.9f, 0.9f, 0.95f, 1f);

    /// <summary>A small square in the plane of two axes — the two-axis move pad.</summary>
    private void DrawPad(NVec3 centre, NVec3 u, NVec3 v, float half, Color color)
    {
        NVec3 a = centre + (u + v) * half;
        NVec3 b = centre + (u - v) * half;
        NVec3 c = centre - (u + v) * half;
        NVec3 d = centre - (u - v) * half;
        Line(a, b, color);
        Line(b, c, color);
        Line(c, d, color);
        Line(d, a, color);
    }

    /// <summary>
    /// A FULL circle about the axis. Full rather than the quarter-arc the indicator used, because the ring is
    /// now a click target and a mapper cannot be expected to find the one quadrant that happens to be live.
    /// </summary>
    private void DrawRing(NVec3 origin, NVec3 axis, float radius, Color color)
    {
        (NVec3 u, NVec3 v) = Perpendiculars(axis);
        const int segments = 40;
        NVec3 prev = origin + u * radius;
        for (int i = 1; i <= segments; i++)
        {
            float t = i / (float)segments * MathF.Tau;
            NVec3 p = origin + (u * MathF.Cos(t) + v * MathF.Sin(t)) * radius;
            Line(prev, p, color);
            prev = p;
        }
    }

    /// <summary>A shaft with a four-line arrowhead — the translate handle.</summary>
    private void DrawArrow(NVec3 origin, NVec3 axis, float length, Color color)
    {
        NVec3 tip = origin + axis * length;
        Line(origin, tip, color);

        // Arrowhead: four barbs angled back from the tip, in the two axes perpendicular to the shaft.
        (NVec3 u, NVec3 v) = Perpendiculars(axis);
        float head = length * 0.22f;
        NVec3 baseP = tip - axis * head;
        Line(tip, baseP + u * (head * 0.5f), color);
        Line(tip, baseP - u * (head * 0.5f), color);
        Line(tip, baseP + v * (head * 0.5f), color);
        Line(tip, baseP - v * (head * 0.5f), color);
    }

    /// <summary>A stub ending in a small cube — the scale handle.</summary>
    private void DrawScaleHandle(NVec3 origin, NVec3 axis, float length, Color color)
    {
        NVec3 tip = origin + axis * length;
        Line(origin, tip, color);
        DrawBox(tip, length * 0.09f, color);
    }

    /// <summary>Wireframe cube centred on a point.</summary>
    private void DrawBox(NVec3 center, float half, Color color)
    {
        Vector3 c = Coords.ToGodot(center);
        for (int i = 0; i < 4; i++)
        {
            // Two opposite faces plus the four connecting edges.
            float sx = (i is 0 or 3) ? half : -half;
            float sy = (i is 0 or 1) ? half : -half;
            float nx = (i is 1 or 0) ? half : -half;
            float ny = (i is 2 or 1) ? half : -half;

            Line(c + new Vector3(sx, sy, half), c + new Vector3(nx, ny, half), color);
            Line(c + new Vector3(sx, sy, -half), c + new Vector3(nx, ny, -half), color);
            Line(c + new Vector3(sx, sy, half), c + new Vector3(sx, sy, -half), color);
        }
    }

    /// <summary>Two unit vectors perpendicular to <paramref name="axis"/> and to each other.</summary>
    private static (NVec3 U, NVec3 V) Perpendiculars(NVec3 axis)
    {
        NVec3 seed = MathF.Abs(axis.Z) < 0.9f ? new NVec3(0f, 0f, 1f) : new NVec3(1f, 0f, 0f);
        NVec3 u = NVec3.Normalize(NVec3.Cross(seed, axis));
        return (u, NVec3.Cross(axis, u));
    }

    /// <summary>Line segments accumulated this frame, emitted in one surface at the end of the rebuild.</summary>
    private readonly List<(Vector3 A, Vector3 B, Color Color)> _segments = new();

    /// <summary>Translucent fill triangles accumulated this frame.</summary>
    private readonly List<(Vector3 A, Vector3 B, Vector3 C, Color Color)> _fills = new();

    /// <summary>Fan-fill a convex polygon with a translucent wash.</summary>
    private void FillPolygon(Vector3[] points, Color color)
    {
        for (int i = 1; i + 1 < points.Length; i++)
            _fills.Add((points[0], points[i], points[i + 1], color));
    }

    /// <summary>Outline one selection, optionally displaced (for the drag ghost). Returns true if it drew.</summary>
    private bool DrawSelection(VmapDocument doc, VmapSelection sel, Color color, NVec3 offset, float fillAlpha = 0f)
    {
        EditorController c0 = _controller!;
        if (sel.IsEmpty)
            return false;

        if (sel.Kind == VmapSelectionKind.Entity)
        {
            foreach (VmapPickIndex.EntityEntry ee in c0.PickIndex.Entities)
            {
                if (ee.Entity.Id != sel.EntityId)
                    continue;
                DrawAabb(ee.Mins + offset, ee.Maxs + offset, color);
                return true;
            }
            return false;
        }

        VmapBrush? resolvedBrush = null;
        if (sel.Kind != VmapSelectionKind.Patch)
        {
            resolvedBrush = doc.FindBrush(sel.BrushId);
            if (resolvedBrush is null)
                return false;
        }

        switch (sel.Kind)
        {
            case VmapSelectionKind.Vertex:
                foreach (NVec3 v in sel.Vertices)
                    DrawCross(v + offset, VertexMarker, color);
                return sel.Vertices.Count > 0;

            case VmapSelectionKind.Edge:
                if (sel.Vertices.Count < 2)
                    return false;
                Line(sel.Vertices[0] + offset, sel.Vertices[1] + offset, color);
                DrawCross(sel.Vertices[0] + offset, VertexMarker, color);
                DrawCross(sel.Vertices[1] + offset, VertexMarker, color);
                return true;

            case VmapSelectionKind.Face:
            {
                VmapBrush brush = resolvedBrush!;
                if (sel.FaceIndex < 0 || sel.FaceIndex >= brush.Faces.Count)
                    return false;
                NVec3[][] cached = VmapWinding.GetOrBuildBrushWindings(brush, out _, out _, out _);
                NVec3[] rawWinding = sel.FaceIndex < cached.Length
                    ? cached[sel.FaceIndex]
                    : VmapWinding.BuildFaceWinding(brush, sel.FaceIndex);
                Vector3[] w = ToGodot(rawWinding, offset);
                DrawLoop(w, color);
                if (fillAlpha > 0f)
                    FillPolygon(w, new Color(color.R, color.G, color.B, fillAlpha));
                return w.Length >= 3;
            }

            case VmapSelectionKind.Patch:
            {
                // Outline the tessellation. A patch has no winding to trace, so the visible boundary IS its
                // triangles — drawn as a light mesh so a curved surface reads as selected without hiding it.
                foreach (VmapPickIndex.Entry _ in Array.Empty<VmapPickIndex.Entry>()) { }
                bool drewPatch = false;
                foreach (VmapPickIndex.PatchEntry pe in c0.PickIndex.Patches)
                {
                    if (pe.Patch.Id != sel.PatchId)
                        continue;
                    for (int i = 0; i + 2 < pe.Triangles.Length; i += 3)
                    {
                        Vector3 a0 = Coords.ToGodot(pe.Triangles[i] + offset);
                        Vector3 b0 = Coords.ToGodot(pe.Triangles[i + 1] + offset);
                        Vector3 c1 = Coords.ToGodot(pe.Triangles[i + 2] + offset);
                        Line(a0, b0, color);
                        Line(b0, c1, color);
                        Line(c1, a0, color);
                        if (fillAlpha > 0f)
                            _fills.Add((a0, b0, c1, new Color(color.R, color.G, color.B, fillAlpha * 0.5f)));
                    }
                    drewPatch = true;
                    break;
                }
                return drewPatch;
            }

            case VmapSelectionKind.Brush:
            {
                VmapBrush brush = resolvedBrush!;
                NVec3[][] windings = VmapWinding.GetOrBuildBrushWindings(brush, out _, out _, out _);
                bool drew = false;
                for (int i = 0; i < windings.Length; i++)
                {
                    Vector3[] w = ToGodot(windings[i], offset);
                    if (w.Length < 3)
                        continue;
                    DrawLoop(w, color);
                    if (fillAlpha > 0f)
                        FillPolygon(w, new Color(color.R, color.G, color.B, fillAlpha * 0.6f));
                    drew = true;
                }
                return drew;
            }

            default:
                return false;
        }
    }

    // =============================================================================================
    //  World wireframe (the ortho view's geometry)
    // =============================================================================================

    /// <summary>
    /// Build a line mesh of every brush's face windings. This is TRUTH geometry, not the render mesh, which is
    /// what makes the orthographic view's lines exact rather than an artifact of tessellation and merging.
    /// </summary>
    private void RebuildWorldWireframe()
    {
        // Reuse the picking cache's windings with the controller's active IncludeToolBrushes flag so we never
        // thrash PickIndex's cache between wireframe and hover picking.
        _controller!.PickIndex.EnsureBuilt(_controller.Document!, _controller.GeometryVersion, _controller.IncludeToolBrushes);

        var entries = _controller.PickIndex.Entries;
        int edgeCount = 0;
        for (int ei = 0; ei < entries.Count; ei++)
        {
            VmapPickIndex.Entry entry = entries[ei];
            var faces = entry.Brush.Faces;
            for (int fi = 0; fi < entry.Windings.Length; fi++)
            {
                if (fi < faces.Count
                    && ((faces[fi].SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0
                        || VmapBrush.IsToolMaterial(faces[fi].Material)))
                    continue;
                int len = entry.Windings[fi].Length;
                if (len >= 3)
                    edgeCount += len;
            }
        }

        if (edgeCount == 0)
        {
            _wireframe.Mesh = null;
            return;
        }

        // Exact pre-sized vertex array without a redundant uniform Color[] stream (WireColor + alpha live on _wireframeMat).
        var verts = new Vector3[edgeCount * 2];
        int dst = 0;
        for (int ei = 0; ei < entries.Count; ei++)
        {
            VmapPickIndex.Entry entry = entries[ei];
            var faces = entry.Brush.Faces;
            for (int fi = 0; fi < entry.Windings.Length; fi++)
            {
                // Only outline surfaces that actually render. A wireframe of every brush side — including the
                // caulk and noshader planes buried inside walls — is an unreadable thicket, and it is exactly
                // the geometry the mapper said gets in the way.
                if (fi < faces.Count
                    && ((faces[fi].SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0
                        || VmapBrush.IsToolMaterial(faces[fi].Material)))
                    continue;

                NVec3[] winding = entry.Windings[fi];
                int len = winding.Length;
                if (len < 3)
                    continue;
                Vector3 prev = Coords.ToGodot(winding[0]);
                Vector3 first = prev;
                for (int i = 1; i < len; i++)
                {
                    Vector3 cur = Coords.ToGodot(winding[i]);
                    verts[dst++] = prev;
                    verts[dst++] = cur;
                    prev = cur;
                }
                verts[dst++] = prev;
                verts[dst++] = first;
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Lines, arrays);
        _wireframe.Mesh = mesh;
    }

    // =============================================================================================
    //  Primitives
    // =============================================================================================

    /// <summary>
    /// Quake-space line. Buffers like its Godot-space twin — writing to the ImmediateMesh directly here is
    /// what produced thousands of "Not creating any surface" errors a frame once the manipulator handles
    /// started using this overload: the buffering rework converted only the other one.
    /// </summary>
    private void Line(NVec3 a, NVec3 b, Color color)
        => _segments.Add((Coords.ToGodot(a), Coords.ToGodot(b), color));

    private void Line(Vector3 a, Vector3 b, Color color) => _segments.Add((a, b, color));

    private void DrawLoop(Vector3[] points, Color color)
    {
        if (points.Length < 2)
            return;
        for (int i = 0; i < points.Length; i++)
            Line(points[i], points[(i + 1) % points.Length], color);
    }

    /// <summary>
    /// H10 / §9 player-size ghost: draws the exact Xonotic standing player bounding box
    /// (<c>32 × 32 × 69u</c>), an eye-level ring at <c>+59u</c>, and a subtle crouch-height ring at
    /// <c>+49u</c> so the mapper can judge doorway, hallway, and cover scale directly in-world.
    /// </summary>
    private bool DrawPlayerSizeGhost(EditorController c)
    {
        if (!c.TryGetPlayerGhostFloor(out NVec3 floor))
            return false;

        EditorScaleAidsModel.ComputePlayerHullAtFloor(floor, out NVec3 mins, out NVec3 maxs, out float eyeZ);
        DrawAabb(mins, maxs, PlayerGhostWireColor);

        // Translucent vertical side panels so the hull volume reads cleanly against complex brushwork.
        Color wash = new(PlayerGhostWireColor.R, PlayerGhostWireColor.G, PlayerGhostWireColor.B, 0.08f);
        Vector3[] front =
        {
            Coords.ToGodot(new NVec3(mins.X, mins.Y, mins.Z)),
            Coords.ToGodot(new NVec3(maxs.X, mins.Y, mins.Z)),
            Coords.ToGodot(new NVec3(maxs.X, mins.Y, maxs.Z)),
            Coords.ToGodot(new NVec3(mins.X, mins.Y, maxs.Z)),
        };
        Vector3[] back =
        {
            Coords.ToGodot(new NVec3(mins.X, maxs.Y, mins.Z)),
            Coords.ToGodot(new NVec3(maxs.X, maxs.Y, mins.Z)),
            Coords.ToGodot(new NVec3(maxs.X, maxs.Y, maxs.Z)),
            Coords.ToGodot(new NVec3(mins.X, maxs.Y, maxs.Z)),
        };
        FillPolygon(front, wash);
        FillPolygon(back, wash);

        // Eye-level ring (+59u above feet, matching StandViewOfs.Z = 35 from origin)
        NVec3 zAxis = new(0f, 0f, 1f);
        DrawRing(new NVec3(floor.X, floor.Y, eyeZ), zAxis, 15f, PlayerGhostEyeColor);

        // Crouch crown reference ring (+49u above feet)
        DrawRing(new NVec3(floor.X, floor.Y, floor.Z + EditorScaleAidsModel.CrouchHeight), zAxis, 14f, PlayerGhostCrouchColor);

        // Footprint cross on the floor
        DrawCross(floor, VertexMarker * 1.5f, PlayerGhostWireColor);
        return true;
    }

    /// <summary>
    /// H10 / §9 reachability overlay: tints horizontal ledge surfaces within overlay range by whether a
    /// player standing on the reference floor beneath the camera can step, jump, crouch-jump, or cannot
    /// reach them (<see cref="EditorScaleAidsModel.ClassifyHeightDelta"/>).
    /// </summary>
    private bool DrawReachOverlay(EditorController c, VmapDocument doc)
    {
        if (!c.TryGetReferenceFloorZ(out float refFloorZ))
            return false;

        c.PickIndex.EnsureBuilt(doc, c.GeometryVersion, c.IncludeToolBrushes);

        NVec3 centre = c.OverlayCenter;
        float range = c.OverlayRange;
        float rangeSq = range * range;
        bool drew = false;

        // Mark the reference floor directly under the camera so height colours have a clear datum.
        DrawRing(new NVec3(centre.X, centre.Y, refFloorZ + 0.5f), new NVec3(0f, 0f, 1f), 16f, ReachRefFloorColor);
        drew = true;

        var lift = new NVec3(0f, 0f, 0.6f);
        foreach (VmapPickIndex.Entry entry in c.PickIndex.Entries)
        {
            if (entry.Brush.IsToolBrush)
                continue;

            NVec3 mid = (entry.Mins + entry.Maxs) * 0.5f;
            if ((mid - centre).LengthSquared() > rangeSq)
                continue;

            int faceCount = Math.Min(entry.Windings.Length, entry.Brush.Faces.Count);
            for (int fi = 0; fi < faceCount; fi++)
            {
                VmapFace face = entry.Brush.Faces[fi];
                if (face.Plane.Normal.Z < 0.7f
                    || (face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) != 0
                    || VmapBrush.IsToolMaterial(face.Material))
                {
                    continue;
                }

                NVec3[] winding = entry.Windings[fi];
                if (winding.Length < 3)
                    continue;

                float sumZ = 0f;
                for (int k = 0; k < winding.Length; k++)
                    sumZ += winding[k].Z;
                float avgZ = sumZ / winding.Length;
                float dz = avgZ - refFloorZ;
                if (dz <= 0.5f || dz > 256f)
                    continue;

                ReachClass rc = EditorScaleAidsModel.ClassifyHeightDelta(dz);
                Color tint = EditorHudPalette.ForReachClass(rc);
                Vector3[] pts = ToGodot(winding, lift);
                DrawLoop(pts, tint);
                FillPolygon(pts, new Color(tint.R, tint.G, tint.B, 0.14f));
                drew = true;
            }
        }

        return drew;
    }

    private static readonly Color ShapeGhostAmberColor = new(1f, 0.68f, 0.20f, 0.92f);
    private static readonly Color ShapeGhostCyanColor = new(0.32f, 0.88f, 1f, 0.88f);
    private static readonly Color ShapeGhostBlockedColor = new(1f, 0.36f, 0.42f, 0.92f);
    private static readonly Color ShapeGhostCutoutColor = new(1f, 0.48f, 0.28f, 0.80f);

    /// <summary>
    /// Draw the live Shape Builder ghost preview (backlog T11 &amp; T12, mockup 3-D): translucent amber-cyan
    /// wireframe and face wash driven from <see cref="ShapeBuilderSession.PreviewWindings"/>.
    /// </summary>
    private bool DrawShapeBuilderGhost(EditorController c)
    {
        ShapeBuilderSession sb = c.ShapeBuilder;
        if (!sb.IsActive)
            return false;

        Color wireColor = sb.FitReport.Verdict switch
        {
            ShapeFitVerdict.Blocked => ShapeGhostBlockedColor,
            ShapeFitVerdict.Caution => ShapeGhostAmberColor,
            _ => sb.Spec.Kind == EditorShapeKind.CutOpening ? ShapeGhostCyanColor : ShapeGhostAmberColor,
        };
        Color fillColor = new(wireColor.R, wireColor.G, wireColor.B, 0.14f);
        bool drew = false;

        IReadOnlyList<NVec3[][]> brushWindings = sb.PreviewWindings;
        for (int b = 0; b < brushWindings.Count; b++)
        {
            NVec3[][] windings = brushWindings[b];
            for (int f = 0; f < windings.Length; f++)
            {
                NVec3[] w = windings[f];
                if (w.Length < 3)
                    continue;
                Vector3[] pts = ToGodot(w, NVec3.Zero);
                DrawLoop(pts, wireColor);
                FillPolygon(pts, fillColor);
                drew = true;
            }
        }

        // For CutOpening, also highlight the carved cutout volume distinctly from the frame brushes.
        if (sb.PreviewCutterWindings is { Length: > 0 } cutterWindings)
        {
            Color cutFill = new(ShapeGhostCutoutColor.R, ShapeGhostCutoutColor.G, ShapeGhostCutoutColor.B, 0.10f);
            for (int f = 0; f < cutterWindings.Length; f++)
            {
                NVec3[] w = cutterWindings[f];
                if (w.Length < 3)
                    continue;
                Vector3[] pts = ToGodot(w, NVec3.Zero);
                DrawLoop(pts, ShapeGhostCutoutColor);
                FillPolygon(pts, cutFill);
                drew = true;
            }
        }

        // Subtle cyan footprint accent + direction arrow for oriented shapes so facing reads immediately.
        NVec3 min = sb.Spec.NormalizedMin;
        NVec3 max = sb.Spec.NormalizedMax;
        if (sb.Spec.Kind is EditorShapeKind.Ramp or EditorShapeKind.StraightStairs
            or EditorShapeKind.Arch or EditorShapeKind.CutOpening)
        {
            NVec3 dirVec = sb.Spec.NormalizedDirection switch
            {
                0 => new NVec3(1f, 0f, 0f),
                1 => new NVec3(0f, 1f, 0f),
                2 => new NVec3(-1f, 0f, 0f),
                _ => new NVec3(0f, -1f, 0f),
            };
            NVec3 baseCenter = new((min.X + max.X) * 0.5f, (min.Y + max.Y) * 0.5f, min.Z + 1f);
            float arrowLen = Math.Clamp(MathF.Min(max.X - min.X, max.Y - min.Y) * 0.45f, 16f, 64f);
            DrawArrow(baseCenter, dirVec, arrowLen, ShapeGhostCyanColor);
            drew = true;
        }

        return drew;
    }

    private void DrawDashedLine(NVec3 a, NVec3 b, Color color, float dashLength = 10f, float gapLength = 6f)
    {
        NVec3 diff = b - a;
        float len = diff.Length();
        if (len < 0.01f)
            return;

        NVec3 dir = diff / len;
        float step = MathF.Max(1f, dashLength + gapLength);
        for (float d = 0f; d < len; d += step)
        {
            float end = MathF.Min(len, d + dashLength);
            Line(a + dir * d, a + dir * end, color);
        }
    }

    /// <summary>A three-axis cross marking a point — readable from any angle, unlike a flat square.</summary>
    private void DrawCross(NVec3 p, float size, Color color)
    {
        Vector3 g = Coords.ToGodot(p);
        Line(g - new Vector3(size, 0, 0), g + new Vector3(size, 0, 0), color);
        Line(g - new Vector3(0, size, 0), g + new Vector3(0, size, 0), color);
        Line(g - new Vector3(0, 0, size), g + new Vector3(0, 0, size), color);
    }

    private static Vector3[] ToGodot(NVec3[] winding, NVec3 offset)
    {
        var result = new Vector3[winding.Length];
        for (int i = 0; i < winding.Length; i++)
            result[i] = Coords.ToGodot(winding[i] + offset);
        return result;
    }

    /// <summary>
    /// Unshaded vertex-coloured line material. <paramref name="depthTest"/> off for the interaction overlay
    /// (so a selection reads through the geometry in front of it) and on for the world wireframe (where
    /// see-through lines would just be visual noise).
    /// </summary>
    internal static StandardMaterial3D LineMaterial(bool depthTest) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        VertexColorUseAsAlbedo = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        NoDepthTest = !depthTest,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        DisableFog = true,
    };
}
