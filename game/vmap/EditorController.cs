using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Drives in-game geometry editing (design doc Â§11.4): owns the <see cref="VmapEditSession"/>, turns the
/// camera into picks, and turns mouse drags into ops.
///
/// Interaction is CROSSHAIR-BASED in the 3D view rather than free-cursor. That is the right fit for a game
/// whose mouse is captured for looking: you aim at geometry the same way you aim at a player, click to grab,
/// and the grabbed feature follows your view at the distance you grabbed it. Freeing the cursor is reserved
/// for the orthographic view (Â§11.5), where pan/zoom/marquee genuinely need a pointer â€” and there the editor
/// takes cursor ownership the same way the maximized radar does.
///
/// A drag never touches the document until it is released. The preview is drawn as a ghost by
/// <see cref="EditorGizmos"/> and a single op is applied on release, so one drag is exactly one undo step and
/// the expensive plane refit runs once instead of per frame.
/// </summary>
public sealed partial class EditorController : Node3D
{
    /// <summary>Cvar: grab radius in world units for resolving a vertex/edge instead of the face.</summary>
    public const string CvarGrabRadius = "cl_editor_grab_radius";

    /// <summary>Cvar: draw directed target→targetname links between entities (backlog T15).</summary>
    public const string CvarEntityLinks = "cl_editor_entity_links";

    /// <summary>Cvar: draw exact ballistic jump-pad arcs and landing rings (backlog T15).</summary>
    public const string CvarJumpPadArcs = "cl_editor_jumppad_arcs";

    /// <summary>Cvar: draw a marker at every brush corner near the camera (Â§11.5 vertices overlay).</summary>
    public const string CvarShowVertices = "cl_editor_show_vertices";

    /// <summary>Cvar: draw the collision volumes that render nothing (Â§11.5 collision overlay).</summary>
    public const string CvarShowCollision = "cl_editor_show_collision";

    /// <summary>Cvar: how far the vertex/collision overlays reach, in world units.</summary>
    public const string CvarOverlayRange = "cl_editor_overlay_range";

    /// <summary>Cvar: geometry-snap radius in world units (0 disables geometry snapping).</summary>
    public const string CvarSnapRadius = "cl_editor_snap_radius";

    /// <summary>Cvar: whether geometry-to-geometry snapping is active.</summary>
    public const string CvarSnapEnabled = "cl_editor_snap";

    /// <summary>Cvar: show q3map2 TOOL brushes (hint/skip/clip/trigger/caulk) as editable geometry.</summary>
    public const string CvarShowToolBrushes = "cl_editor_show_tool_brushes";

    /// <summary>
    /// Drop face area buried inside other solids when building the editor world. On by default â€” without it
    /// the view shows the mapper's overlapping solids rather than the level's visible skin. Off is a debugging
    /// aid: it answers "is that hole real geometry, or did the culler eat it?" without a rebuild.
    /// </summary>
    public const string CvarCullOccluded = "cl_editor_cull_occluded";

    /// <summary>
    /// Texture lock (backlog F7): carry a face's texture with the geometry when a brush is moved, turned or
    /// scaled. Default ON, which is modern Radiant's default and the one that preserves alignment work — with
    /// it off every move slides the texture across the surface.
    /// </summary>
    public const string CvarTextureLock = "cl_editor_texture_lock";

    /// <summary>
    /// Hide entity boxes that solid geometry stands in front of (backlog T1). Default ON: the overlay draws
    /// with depth testing off, so without this a big map shows every one of its entities at once, through the
    /// walls, and the ones you are working on are lost among them.
    ///
    /// Worth turning OFF sometimes, which is why it is a cvar rather than a constant — seeing an item through
    /// a wall is exactly what you want when you are checking how far apart two pickups are.
    /// </summary>
    public const string CvarEntityOcclusion = "cl_editor_entity_occlusion";

    /// <summary>
    /// Texture browser shows a grid of thumbnails rather than a name list (backlog T6). Default ON; the list
    /// remains the fallback for reading whole paths, and for art that will not decode.
    /// </summary>
    public const string CvarThumbnails = "cl_editor_thumbnails";

    /// <summary>
    /// Clicking one member of a group selects the whole group (backlog F8). Default ON — that is what a group
    /// is for. Off is how you get at one brush of a fixture without ungrouping it first.
    /// </summary>
    public const string CvarGroupSelect = "cl_editor_group_select";

    /// <summary>
    /// Include selection changes in the integrated Ctrl+Z / Undo and Redo timeline (backlog T9).
    /// Default ON so an accidental mis-click never destroys a careful multi-selection.
    /// </summary>
    public const string CvarSelectionUndo = EditorCvarRegistry.CvarSelectionUndo;

    /// <summary>
    /// Blend-map resolution for newly painted faces, in world units per texel (backlog F2). Frozen into each
    /// map at creation, so changing it later affects the next face rather than rescaling the last one.
    /// </summary>
    public const string CvarBlendTexel = "cl_editor_blend_texel";

    /// <summary>Paint brush radius, as a fraction of the face — a face-relative brush stays usable at any scale.</summary>
    public const string CvarPaintRadius = "cl_editor_paint_radius";

    /// <summary>How hard one stroke pushes the weight, 0-1.</summary>
    public const string CvarPaintStrength = "cl_editor_paint_strength";

    /// <summary>Where the brush's plateau ends and its falloff begins, 0-1. 1 is a hard edge.</summary>
    public const string CvarPaintHardness = "cl_editor_paint_hardness";

    /// <summary>Which of the four weight channels a stroke paints, 0-3.</summary>
    public const string CvarPaintChannel = "cl_editor_paint_channel";

    /// <summary>
    /// Thumbnail SOURCE resolution in pixels. Draw size follows the viewport; this is what is decoded and
    /// held, so it is the memory knob — 96² RGBA8 is 36 KB apiece.
    /// </summary>
    public const string CvarThumbSize = "cl_editor_thumb_size";

    /// <summary>
    /// Resident thumbnails before the least recently drawn are freed. The cap is the whole point: the shader
    /// list is around two thousand entries and holding them all at full resolution is gigabytes.
    /// </summary>
    public const string CvarThumbCache = "cl_editor_thumb_cache";

    /// <summary>Maximum pick range in world units.</summary>
    private const float PickRange = 8192f;

    private Camera3D? _camera;
    private VmapEditSession? _session;
    private VmapDocument? _document;

    // ---- drag state ----
    private bool _dragging;
    private VmapSelection _dragSelection;
    private NVec3 _dragStartPoint;      // where on the surface the grab began
    private float _dragDistance;        // distance from camera at grab time; the drag rides this depth
    private NVec3 _dragDelta;           // current (snapped) offset, previewed but not yet applied
    private VmapPicking.SnapResult _dragSnap;

    /// <summary>The active 3D editor camera, or null until attached.</summary>
    public Camera3D? Camera => _camera;

    /// <summary>Mid-drag numeric entry buffer (backlog H9): type digits + Enter during a drag for exact values.</summary>
    public EditorTypedDragInput TypedDrag { get; } = new();

    /// <summary>Live parametric Shape Builder session (backlog T11 &amp; T12).</summary>
    public ShapeBuilderSession ShapeBuilder { get; } = new();

    /// <summary>World-space point where the active drag began (for snap-guide lines).</summary>
    public NVec3 DragStartPoint => _dragStartPoint;

    /// <summary>True when the H10 player-size scale ghost overlay is enabled (<c>cl_editor_player_ghost</c>).</summary>
    public bool ShowPlayerGhost => Cvar(Editor.Hud.EditorHudShell.CvarPlayerGhost, 0f) != 0f;

    /// <summary>True when the H10 ledge reachability overlay is enabled (<c>cl_editor_reach_overlay</c>).</summary>
    public bool ShowReachOverlay => Cvar(Editor.Hud.EditorHudShell.CvarReachOverlay, 0f) != 0f;

    /// <summary>True when the colour-blind axis palette is enabled (<c>cl_editor_colorblind_axes</c>).</summary>
    public bool ColorblindAxes => Cvar(Editor.Hud.EditorHudShell.CvarColorblindAxes, 0f) != 0f;

    /// <summary>Floor point where a dropped player-size ghost is pinned, or null to track the live crosshair floor.</summary>
    public NVec3? PinnedPlayerGhostFloor { get; private set; }

    /// <summary>Compute the axis-aligned bounds enclosing the current selection (brushes, patches, and entities).</summary>
    public bool TryGetSelectionBounds(out NVec3 mins, out NVec3 maxs)
    {
        mins = NVec3.Zero;
        maxs = NVec3.Zero;
        if (_document is null || _session is null || _session.Selection.Count == 0)
            return false;

        return VmapEdit.TryGetSelectionBounds(
            _document, _session.SelectedBrushIds(), SelectedPatchIds(), SelectedEntityIds(), Defs,
            out mins, out maxs);
    }

    /// <summary>The live edit session, or null until a map has been opened for editing.</summary>
    public VmapEditSession? Session => _session;

    /// <summary>
    /// Where an op goes when this editor is a GUEST in a session someone else owns (design doc Â§11.7, E6).
    ///
    /// Null on a host and in a solo session: the op is applied to the local document, which IS the map. Set on
    /// a client connected to someone else's editing server, where the op is instead SUBMITTED and the geometry
    /// changes when the server's echo comes back. A guest deliberately does not apply optimistically â€” an
    /// op it applied and the server then refused would leave it editing a map nobody else can see, and the
    /// round trip is imperceptible next to a gesture that only fires on mouse release.
    /// </summary>
    public Func<IVmapOp, bool>? OpSubmit { get; set; }

    /// <summary>
    /// Where Undo goes when this editor is a GUEST in a co-editing session. Null on the host and in solo mode
    /// (local <see cref="VmapEditSession.Undo"/> runs directly). On a guest, submits <c>editor_undo</c> to the
    /// server so only this guest's own edits are undone without diverging from the host.
    /// </summary>
    public Func<bool>? UndoSubmit { get; set; }

    /// <summary>Guest counterpart of <see cref="UndoSubmit"/> for Redo (<c>editor_redo</c>).</summary>
    public Func<bool>? RedoSubmit { get; set; }

    private bool _remoteCanUndo;
    private bool _remoteCanRedo;
    private string? _remoteUndoLabel;
    private string? _remoteRedoLabel;

    /// <summary>Update the guest's HUD undo/redo availability from the server's authoritative per-client stack.</summary>
    public void SetRemoteUndoState(bool canUndo, bool canRedo, string? undoLabel, string? redoLabel)
    {
        _remoteCanUndo = canUndo;
        _remoteCanRedo = canRedo;
        _remoteUndoLabel = undoLabel;
        _remoteRedoLabel = redoLabel;
    }

    /// <summary>Whether an edit undo step is currently available (authoritative remote stack on guests, local journal on host).</summary>
    public bool CanUndo => UndoSubmit is not null ? _remoteCanUndo : (_session?.CanUndo ?? false);

    /// <summary>Whether an edit redo step is currently available (authoritative remote stack on guests, local journal on host).</summary>
    public bool CanRedo => RedoSubmit is not null ? _remoteCanRedo : (_session?.CanRedo ?? false);

    /// <summary>Description of the next edit that Undo will revert, if any.</summary>
    public string? UndoLabel => UndoSubmit is not null ? _remoteUndoLabel : _session?.UndoLabel;

    /// <summary>Description of the next edit that Redo will re-apply, if any.</summary>
    public string? RedoLabel => RedoSubmit is not null ? _remoteRedoLabel : _session?.RedoLabel;

    /// <summary>
    /// True when the last <see cref="Commit"/> was submitted rather than applied. Callers that read what an
    /// op CREATED check this: nothing exists yet on a guest, so selecting the result would select id 0.
    /// </summary>
    public bool LastOpDeferred { get; private set; }

    /// <summary>
    /// The single point every tool's edit passes through. Having one means a guest session, replication and
    /// undo are decided in one place rather than at each of the twenty gestures that can change geometry.
    /// </summary>
    private bool Commit(IVmapOp op)
    {
        if (OpSubmit is null)
        {
            LastOpDeferred = false;
            return _session is not null && _session.Apply(op);
        }

        LastOpDeferred = true;
        return OpSubmit(op);
    }

    /// <summary>
    /// The same choke point, for callers OUTSIDE the controller — the editor's console commands.
    ///
    /// They used to reach past it to <c>Session.Apply</c> directly, which on a guest applies locally instead of
    /// submitting, i.e. exactly the optimistic apply <see cref="OpSubmit"/> exists to prevent. Replication
    /// still fired (it hangs off <c>VmapEditSession.Applied</c>), so the divergence was silent: the guest's
    /// document moved, the server refused or reordered, and nothing said so.
    /// </summary>
    public bool CommitOp(IVmapOp op) => Commit(op);

    /// <summary>The document being edited, or null when no session is open.</summary>
    public VmapDocument? Document => _document;

    /// <summary>
    /// Active sub-object tool. Starts at <see cref="EditorTool.None"/>: a session opens by LOOKING at the
    /// map, and a hover outline drawn over whatever you aim at is in the way of judging it.
    /// </summary>
    public EditorTool Tool { get; private set; } = EditorTool.None;

    /// <summary>
    /// What a handle drag does with the current tool. Always a mode the tool actually offers â€” every path that
    /// writes it goes through <see cref="EditorTools.Supports"/> or <see cref="EditorTools.CarryMode"/>, so the
    /// pair can never drift into a combination the menu would not show.
    /// </summary>
    public ToolMode Mode { get; private set; } = ToolMode.None;

    /// <summary>Which manipulator handles the current mode draws. Derived, never stored.</summary>
    public HandleSet Handles => EditorTools.HandlesFor(Mode);

    /// <summary>The HUD action line: <c>Tool &gt; Mode: subject</c> (design doc Â§11.9).</summary>
    public string ActionLine => EditorTools.ActionLine(Tool, Mode, ActionSubject());

    /// <summary>
    /// What the current tool+mode is about to act ON, in the mapper's words. Paste names the clipboard because
    /// that is the thing about to land in the world; everything else names the selection, falling back to what
    /// the crosshair is over so the line is never blank while you are aiming at something.
    /// </summary>
    private string ActionSubject()
    {
        if (Mode == ToolMode.Paste)
            return Clipboard.IsEmpty ? "(clipboard empty)" : Clipboard.Describe();

        if (_session is { } s && s.Selection.Count > 0)
            return s.Selection.Count == 1 && s.Selection[0].Kind == VmapSelectionKind.Entity
                ? DescribeEntity(s.Selection[0].EntityId)
                : DescribeSelection(s.Selection);

        if (Hover.Hit && !Hover.Selection.IsEmpty)
            return Hover.Selection.Kind == VmapSelectionKind.Entity
                ? DescribeEntity(Hover.Selection.EntityId)
                : DescribeOne(Hover.Selection);

        return "";
    }

    /// <summary>Name a selection the way the HUD should read it: one item spelled out, many summarised.</summary>
    private static string DescribeSelection(IReadOnlyList<VmapSelection> sel)
    {
        if (sel.Count == 1)
            return DescribeOne(sel[0]);

        // Mixed selections are possible (shift-click a brush then a patch), so only claim a kind when they agree.
        VmapSelectionKind kind = sel[0].Kind;
        for (int i = 1; i < sel.Count; i++)
            if (sel[i].Kind != kind)
                return $"{sel.Count} items";
        return $"{sel.Count} {kind.ToString().ToLowerInvariant()}s";
    }

    private static string DescribeOne(VmapSelection s) => s.Kind switch
    {
        VmapSelectionKind.Brush => $"Brush #{s.BrushId}",
        VmapSelectionKind.Face => $"Face {s.FaceIndex} of brush #{s.BrushId}",
        VmapSelectionKind.Edge => $"Edge of brush #{s.BrushId}",
        VmapSelectionKind.Vertex => $"Vertex of brush #{s.BrushId}",
        VmapSelectionKind.Patch => $"Patch #{s.PatchId}",
        VmapSelectionKind.Entity => $"entity #{s.EntityId}",
        _ => "",
    };

    /// <summary>
    /// Name an entity the way a mapper recognises it: by classname, with its targetname when it has one, since
    /// a map with nine info_player_deathmatch entities needs something to tell them apart.
    /// </summary>
    private string DescribeEntity(int id)
    {
        if (_document?.FindEntity(id) is not { } e)
            return $"entity #{id}";
        string name = e.Fields.TryGetValue("targetname", out string? t) && t.Length > 0 ? $" \"{t}\"" : "";
        return string.IsNullOrEmpty(e.ClassName) ? $"entity #{id}{name}" : $"{e.ClassName}{name}";
    }

    /// <summary>
    /// The editor clipboard. Lives on the controller rather than the session because it deliberately SURVIVES
    /// closing a map: copying a light rig out of one level and pasting it into another is a thing mappers do,
    /// and there is no reason the document boundary should eat it.
    /// </summary>
    public VmapClipboard Clipboard { get; } = new();

    /// <summary>
    /// Cycle the mode within the current tool. The menu is the discoverable path; this is the keyboard one, and
    /// it wraps within the tool so it can never land on a mode the tool does not offer.
    /// </summary>
    public void CycleMode()
    {
        IReadOnlyList<ToolMode> modes = EditorTools.ModesFor(Tool);
        if (modes.Count == 0)
            return;

        int at = 0;
        for (int i = 0; i < modes.Count; i++)
            if (modes[i] == Mode)
            {
                at = i;
                break;
            }
        SetMode(modes[(at + 1) % modes.Count]);
    }

    /// <summary>Set the mode directly. Refused (and logged) when the current tool does not offer it.</summary>
    public bool SetMode(ToolMode mode)
    {
        if (mode != ToolMode.None && !EditorTools.Supports(Tool, mode))
        {
            Log.Warn($"editor: {EditorTools.Label(Tool)} has no {EditorTools.Label(mode)} mode");
            return false;
        }
        Mode = mode;
        CancelDrag();
        Log.Info($"editor mode: {EditorTools.ActionLine(Tool, Mode)}");
        return true;
    }

    /// <summary>
    /// World position the manipulator handles sit at: the centre of the current SELECTION.
    ///
    /// Deliberately no hover fallback. Under the two-phase model (Â§11.9) handles are click targets, and
    /// handles that follow whatever you happen to be aiming at would put a grabbable arrow in front of every
    /// surface in the level â€” you could never click the geometry to select it in the first place.
    /// </summary>
    public bool TryGetManipulatorOrigin(out NVec3 origin)
    {
        origin = NVec3.Zero;
        if (_session is null || _document is null || _session.Selection.Count == 0)
            return false;

        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count > 0 && VmapEdit.TryGetSelectionCenter(_document, ids, out origin))
            return true;

        // A patch- or entity-only selection has no brush ids; fall back to their own centres.
        return TryGetPatchSelectionCenter(out origin) || TryGetEntitySelectionCenter(out origin);
    }

    private bool TryGetEntitySelectionCenter(out NVec3 origin)
    {
        origin = NVec3.Zero;
        if (_document is null)
            return false;

        NVec3 sum = NVec3.Zero;
        int n = 0;
        foreach (int id in SelectedEntityIds())
        {
            if (_document.FindEntity(id) is not { } e)
                continue;
            sum += e.Origin();
            n++;
        }
        if (n == 0)
            return false;
        origin = sum / n;
        return true;
    }

    private bool TryGetPatchSelectionCenter(out NVec3 origin)
    {
        origin = NVec3.Zero;
        if (_session is null || _document is null)
            return false;

        NVec3 sum = NVec3.Zero;
        int n = 0;
        foreach (VmapSelection s in _session.Selection)
        {
            if (s.Kind != VmapSelectionKind.Patch || _document.FindPatch(s.PatchId) is not { } p)
                continue;
            foreach (NVec3 c in p.Controls)
            {
                sum += c;
                n++;
            }
        }
        if (n == 0)
            return false;
        origin = sum / n;
        return true;
    }

    // =============================================================================================
    //  Manipulator handles (Â§11.9) â€” the click targets that make a transform pick ONE axis
    // =============================================================================================

    private readonly List<EditorHandle> _handles = new();
    private EditorHandle? _hoverHandle;
    private EditorHandle? _grabbedHandle;

    /// <summary>The live handle set, for the gizmo to draw. Empty when nothing is selected.</summary>
    public IReadOnlyList<EditorHandle> HandleList => _handles;

    /// <summary>The handle the crosshair is over, for highlighting. Null when aiming elsewhere.</summary>
    public EditorHandle? HoverHandle => _hoverHandle;

    /// <summary>The handle a live drag is riding, or null when idle.</summary>
    public EditorHandle? GrabbedHandle => _grabbedHandle;

    /// <summary>
    /// Rebuild the handle set. Sized so it stays a constant fraction of the viewport regardless of how far
    /// away the selection is: a fixed world size is a thumbnail across a hall and fills the screen up close,
    /// and either way it stops being clickable.
    /// </summary>
    private void UpdateHandles()
    {
        HandleSet set = Handles;
        if (set == HandleSet.None || _camera is null || !TryGetManipulatorOrigin(out NVec3 centre))
        {
            _handles.Clear();
            _hoverHandle = null;
            return;
        }

        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        float distance = (centre - eye).Length();
        float tanHalfFov = MathF.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f);
        VmapHandles.Build(_handles, set, centre, VmapHandles.ScreenScale(distance, tanHalfFov));

        // A live drag keeps its highlight on the handle it grabbed; re-picking would let it flicker onto a
        // neighbour as the geometry moves under the crosshair.
        if (_dragging)
        {
            _hoverHandle = _grabbedHandle;
            return;
        }

        (NVec3 rayOrigin, NVec3 rayDir) = CameraRay();
        _hoverHandle = VmapHandles.TryPick(_handles, rayOrigin, rayDir, out EditorHandle hit, out _)
            ? hit
            : null;
    }

    // =============================================================================================
    //  Ortho input (Â§11.5) â€” the same tools and the same ops, driven by a pointer instead of a crosshair
    // =============================================================================================

    /// <summary>
    /// True while the orthographic view owns interaction. When it does, picking and dragging run along the
    /// ORTHO ray rather than the camera crosshair, which is what makes an in-view edit exactly planar: the
    /// projection axis is fixed, so a drag cannot drift in depth however the mouse moves.
    /// </summary>
    public bool OrthoActive { get; set; }

    /// <summary>Ray origin under the pointer, in world space. Fed by the host from the ortho projection.</summary>
    public NVec3 OrthoRayOrigin { get; set; }

    /// <summary>The ortho view axis â€” the direction the ray travels, and the axis a drag must NOT move along.</summary>
    public NVec3 OrthoForward { get; set; } = new(0f, 0f, -1f);

    /// <summary>Screen-right in world space for the current ortho axis.</summary>
    public NVec3 OrthoRight { get; set; } = new(1f, 0f, 0f);

    /// <summary>Screen-up in world space for the current ortho axis.</summary>
    public NVec3 OrthoUp { get; set; } = new(0f, 1f, 0f);

    /// <summary>World units per screen pixel at the current zoom â€” what makes a drag track the pointer 1:1.</summary>
    public float OrthoUnitsPerPixel { get; set; } = 1f;

    /// <summary>The ray a pick should run along: the pointer in ortho, the crosshair otherwise.</summary>
    internal (NVec3 Origin, NVec3 Direction) ActiveRay()
        => OrthoActive ? (OrthoRayOrigin, OrthoForward) : CameraRay();

    /// <summary>What the crosshair is currently over (drives the hover highlight).</summary>
    public VmapPickResult Hover { get; private set; } = VmapPickResult.Miss;

    /// <summary>True while a grab is in progress.</summary>
    public bool IsDragging => _dragging;

    /// <summary>The pending, un-applied drag offset â€” what the ghost preview is drawn at.</summary>
    public NVec3 DragDelta => _dragDelta;

    /// <summary>The selection being dragged (empty when idle).</summary>
    public VmapSelection DragSelection => _dragSelection;

    /// <summary>The snap currently resolved for the drag, for drawing the snap hint.</summary>
    public VmapPicking.SnapResult DragSnap => _dragSnap;

    /// <summary>Bumped whenever geometry changes, so cached wireframe/render meshes know to rebuild.</summary>
    public int GeometryVersion { get; private set; }

    /// <summary>
    /// Current version of the document's chunked block layer (backlog K1/K2). Separate from
    /// <see cref="GeometryVersion"/> so placing or breaking blocks re-meshes ONLY dirty block chunks.
    /// </summary>
    public uint BlockVersion => _document?.Blocks.BlockVersion ?? 0;

    /// <summary>
    /// Apply a block-layer op (e.g. <see cref="SetBlockOp"/>, <see cref="FillBlocksOp"/>,
    /// <see cref="ReplaceBlocksOp"/>, <see cref="SetBlockSizeOp"/>, or <see cref="ConvertBlocksToBrushesOp"/>).
    /// Bumps <see cref="GeometryVersion"/> ONLY when brush geometry was also modified (such as
    /// <see cref="ConvertBlocksToBrushesOp"/>), never for pure block edits.
    /// </summary>
    public bool ApplyBlockOp(IVmapOp op)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (!Commit(op))
            return false;
        if (!LastOpDeferred && _session is { LastTransitionTouchedBrushes: true })
            GeometryVersion++;
        return true;
    }

    /// <summary>
    /// Advance <see cref="GeometryVersion"/> after a mutation that already applied through <see cref="Session"/>
    /// (such as replicated or drained ops), preserving <see cref="PickIndex"/>'s O(1) incremental delta fast path.
    /// </summary>
    public void BumpSessionGeometryVersion()
    {
        GeometryVersion++;
    }

    /// <summary>
    /// Mark derived geometry dirty from outside the controller — the console entity commands apply their own
    /// ops and still need the pick index and the world rebuild to follow.
    /// </summary>
    public void BumpGeometryVersion()
    {
        PickIndex.NotifyExternalMutation();
        GeometryVersion++;
    }

    /// <summary>
    /// The shared broadphase cache backing picking, snapping and the ortho wireframe. Rebuilt only when
    /// <see cref="GeometryVersion"/> moves, which is what makes a per-frame crosshair query affordable on a
    /// real map instead of re-deriving every brush's geometry each frame.
    /// </summary>
    public VmapPickIndex PickIndex { get; } = new();

    /// <summary>
    /// What this mapper is currently SHOWING (backlog F8, F9): the gametype filter, per-group visibility, the
    /// ad-hoc hide set and the region box, in one object the renderer and the picker both read.
    ///
    /// VIEW state, not document state — it is not saved, not replicated and not undoable. A co-editing peer's
    /// region has nothing to do with yours, and narrowing your own view is not an edit to the map.
    /// </summary>
    public VmapVisibility Visibility { get; } = new();

    /// <summary>True when this client is in the editor gametype and free-flying (set by the host each frame).</summary>
    public bool Active { get; set; }

    /// <summary>The orthographic view, when one is open.</summary>
    public EditorOrthoView? Ortho { get; set; }

    /// <summary>Register the interaction cvars. All are client-side tool preferences, so all are saved.</summary>
    public static void RegisterDefaults(CvarService c)
    {
        ArgumentNullException.ThrowIfNull(c);
        c.Register(CvarGrabRadius, "12", CvarFlags.Save);
        c.Register(CvarSnapRadius, "16", CvarFlags.Save);
        c.Register(CvarSnapEnabled, "1", CvarFlags.Save);
        c.Register(CvarShowToolBrushes, "0", CvarFlags.Save);
        c.Register(CvarCullOccluded, "1", CvarFlags.Save);
        c.Register(CvarTextureLock, "1", CvarFlags.Save);
        c.Register(CvarEntityOcclusion, "1", CvarFlags.Save);
        c.Register(CvarThumbnails, "1", CvarFlags.Save);
        c.Register(CvarGroupSelect, "1", CvarFlags.Save);
        c.Register(CvarSelectionUndo, "1", CvarFlags.Save);
        c.Register(CvarBlendTexel, "4", CvarFlags.Save);
        c.Register(CvarPaintRadius, "0.15", CvarFlags.Save);
        c.Register(CvarPaintStrength, "0.6", CvarFlags.Save);
        c.Register(CvarPaintHardness, "0.35", CvarFlags.Save);
        c.Register(CvarPaintChannel, "0", CvarFlags.Save);
        c.Register(CvarThumbSize, "96", CvarFlags.Save);
        c.Register(CvarThumbCache, "512", CvarFlags.Save);
        c.Register(CvarShowVertices, "0", CvarFlags.Save);
        c.Register(CvarShowCollision, "0", CvarFlags.Save);
        c.Register(CvarOverlayRange, "1024", CvarFlags.Save);
        c.Register(CvarEntityLinks, "1", CvarFlags.Save);
        c.Register(CvarJumpPadArcs, "1", CvarFlags.Save);
        c.Register("cl_editor_autosave", "300", CvarFlags.Save);
        c.Register(EditorLighting.CvarEnabled, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarShadowBudget, "6", CvarFlags.Save);
        c.Register(EditorLighting.CvarBrightness, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarAmbient, "0.004", CvarFlags.Save);
        c.Register(EditorLighting.CvarGlobalIllumination, "0", CvarFlags.Save);
        c.Register(EditorLighting.CvarGiCellSize, "8", CvarFlags.Save);
        c.Register(EditorLighting.CvarGiCascades, "4", CvarFlags.Save);
        c.Register(EditorLighting.CvarGiEnergy, "4", CvarFlags.Save);
        c.Register(EditorLighting.CvarLightBakeMode, "2", CvarFlags.Save);
        c.Register(EditorLighting.CvarSsao, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarSsaoIntensity, "4", CvarFlags.Save);
        c.Register(EditorLighting.CvarSsaoRadius, "48", CvarFlags.Save);
        c.Register(EditorLighting.CvarFalloff, "2", CvarFlags.Save);
        c.Register(EditorLighting.CvarSkyLight, "0", CvarFlags.Save);
        c.Register(EditorLighting.CvarSunShadowDistance, "6000", CvarFlags.Save);
        c.Register(EditorLighting.CvarSunScale, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarRangeScale, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarSurfaceLights, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeLights, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeScale, "0.0043", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeShadows, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeBounce, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeBounces, "8", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakeGamma, "1.05", CvarFlags.Save);
        c.Register(EditorLighting.CvarDeluxe, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarShowBsp, "0", CvarFlags.None);
        c.Register(EditorLighting.CvarBakeCpu, "0.75", CvarFlags.Save);
        c.Register(EditorLighting.CvarPatchSubdiv, "8", CvarFlags.Save);
        c.Register(EditorLighting.CvarPatchShadows, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarBakePhong, "1", CvarFlags.Save);
        c.Register(EditorLighting.CvarPatchThickness, "0.1", CvarFlags.Save);
        c.Register(EditorLighting.CvarSampleOffset, "1.0", CvarFlags.Save);
        c.Register(EditorLighting.CvarGlow, "0", CvarFlags.Save);
        c.Register(EditorLighting.CvarLuxel, "24", CvarFlags.Save);
        c.Register(EditorLighting.CvarDirt, "0.8", CvarFlags.Save);
        c.Register(EditorLighting.CvarLightmapAtlas, "0", CvarFlags.Save);
        c.Register(EditorLighting.CvarLightmapLuxel, "16", CvarFlags.Save);
    }

    /// <summary>
    /// The gametype whose geometry is currently shown ("" = show everything). Xonotic maps carry
    /// gametype-conditional brush entities â€” a CTF-only wall, a Race-only barrier â€” and the compiled map
    /// contains all of them at once. NetRadiant has no notion of this: it edits the .map source, where those
    /// are ordinary entities with filter keys, and it hides categories through its View > Filter toggles
    /// rather than by gametype. Since we edit the COMPILED result, we can do better and show exactly the map a
    /// given mode would produce â€” while never discarding the rest.
    /// </summary>
    public string GametypeFilter { get; private set; } = "";

    /// <summary>Human-readable filter state for the HUD.</summary>
    public string GametypeFilterLabel => string.IsNullOrEmpty(GametypeFilter) ? "all" : GametypeFilter;

    /// <summary>
    /// Show only geometry present in <paramref name="gametype"/>, or everything when it is empty/"all".
    /// <paramref name="hiddenSubmodels"/> is the inline-model set that gametype filters out, resolved by the
    /// host (which owns the BSP and the entity-filter rules).
    /// </summary>
    public void SetGametypeFilter(string gametype, IReadOnlySet<int>? hiddenSubmodels)
    {
        GametypeFilter = string.Equals(gametype, "all", StringComparison.OrdinalIgnoreCase) ? "" : gametype ?? "";

        PickIndex.HiddenSubmodels.Clear();
        Visibility.HiddenSubmodels.Clear();
        if (hiddenSubmodels is not null)
            foreach (int i in hiddenSubmodels)
            {
                PickIndex.HiddenSubmodels.Add(i);
                Visibility.HiddenSubmodels.Add(i);
            }
        Visibility.Bump();
        PickIndex.Invalidate();

        // The wireframe and any cached derived geometry must rebuild against the new visible set.
        GeometryVersion++;
        Log.Info($"editor: showing geometry for '{GametypeFilterLabel}' ({PickIndex.HiddenSubmodels.Count} models hidden)");
    }

    /// <summary>Point the controller at the scene camera it should pick along.</summary>
    public void Attach(Camera3D camera)
    {
        _camera = camera;
        PickIndex.Visibility = Visibility;
    }

    /// <summary>
    /// Begin editing a document. Called by the host when an editor session opens a map.
    /// </summary>
    public void OpenSession(VmapDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _document = document;
        _session = new VmapEditSession(document);
        PickIndex.BindSession(_session);
        Visibility.SyncDocumentKinds(document);
        CancelDrag();
        GeometryVersion++;
    }

    /// <summary>Close the session (leaving the editor gametype), discarding selection and any in-flight drag.</summary>
    public void CloseSession()
    {
        CancelDrag();
        PickIndex.BindSession(null);
        _session = null;
        _document = null;
        Hover = VmapPickResult.Miss;
    }

    public override void _Process(double delta)
    {
        using var _scope = Client.FrameProfiler.Scope("editor.ctrl");

        if (!Active || _session is null || _document is null || _camera is null)
        {
            Hover = VmapPickResult.Miss;
            return;
        }

        if (_blocksWorkspaceActive)
        {
            Hover = VmapPickResult.Miss;
            UpdateBlocksAim();
            return;
        }

        if (DecorateWorkspaceActive)
        {
            Hover = VmapPickResult.Miss;
            return;
        }

        // The hover is frozen mid-drag: the crosshair is parked on the grabbed feature, and re-picking would
        // let the highlight wander onto whatever the ghost happens to overlap.
        // Before the hover: the pick honours the visibility map, so solving it against this frame's answers
        // rather than last frame's is what stops a box that just went behind a wall staying grabbable.
        UpdateEntityVisibility();

        if (!_dragging)
        {
            UpdateCrosshairHover();
            if (Tool == EditorTool.None && _document.Brushes.Count >= 4096)
                PickIndex.StepIncrementalWarmup(_document, GeometryVersion, IncludeToolBrushes);
        }

        UpdateHandles();
        UpdateControlHandles();
        UpdateJumpPadTargetHandle();

        // A live stroke follows the crosshair, so its samples are gathered per frame and committed on release.
        if (_strokeMapId != 0)
            AddPaintSample();
    }

    // =============================================================================================
    //  Entity box occlusion (backlog T1)
    // =============================================================================================

    /// <summary>Per-entity answer to "is anything in front of it". Absent means "not tested yet" — see below.</summary>
    private readonly Dictionary<int, bool> _entityVisible = new();

    private readonly HashSet<int> _visLive = new();
    private readonly List<int> _visDead = new();

    /// <summary>The eye the current sweep is answering FOR, so every box in it agrees on one viewpoint.</summary>
    private NVec3 _visEye;

    private int _visVersion = -1;
    private int _visCursor;
    private bool _visOn = true;

    /// <summary>Bumped whenever an answer flips, so the hover re-solves while a sweep is still filling in.</summary>
    private int _visStamp;

    /// <summary>
    /// Entity boxes re-tested per frame. The sweep is deliberately budgeted rather than exhaustive: a level
    /// holds hundreds of entities, and one occlusion ray each is a per-frame cost the editor has no reason to
    /// pay when the answer changes only as fast as a mapper can fly.
    /// </summary>
    private const int EntityVisibilityBudget = 24;

    /// <summary>How far the eye may travel before the sweep restarts from the top, squared.</summary>
    private const float EntityVisibilityMoveSq = 32f * 32f;

    /// <summary>
    /// Whether an entity's box should be drawn and picked (backlog T1).
    ///
    /// Fails OPEN in every uncertain case — occlusion switched off, an id the sweep has not reached yet, an
    /// entity created this frame. A box drawn when it could have been hidden is a moment of clutter; a box
    /// hidden when it should have been drawn is an entity the mapper cannot find, and they have no way to tell
    /// it is being hidden rather than missing.
    /// </summary>
    public bool IsEntityVisible(int entityId)
        => !_visOn || !_entityVisible.TryGetValue(entityId, out bool visible) || visible;

    /// <summary>
    /// Re-test a slice of the entity boxes against the geometry between them and the eye.
    ///
    /// Runs only with an entity-ish tool up, because that is the only time the boxes are drawn, and inside the
    /// existing <c>editor.ctrl</c> profiler scope rather than adding a top-level one — it is a slice of the
    /// controller's frame, not a system of its own.
    /// </summary>
    private void UpdateEntityVisibility()
    {
        _visOn = EntityOcclusion;
        if (!_visOn || Tool is not (EditorTool.Entity or EditorTool.Light))
        {
            // Drop the answers rather than keeping them: they were solved for a viewpoint the mapper has since
            // left, and a stale "hidden" is the one failure mode this feature must not have.
            if (_entityVisible.Count > 0)
            {
                _entityVisible.Clear();
                _visStamp++;
                _visVersion = -1;
            }
            return;
        }

        PickIndex.EnsureBuilt(_document!, GeometryVersion, IncludeToolBrushes);
        IReadOnlyList<VmapPickIndex.EntityEntry> boxes = PickIndex.Entities;
        if (boxes.Count == 0)
            return;

        NVec3 eye = OverlayCenter;
        if (_visVersion != GeometryVersion)
        {
            // Ids are stable across rebuilds, so a deleted entity would otherwise leave its answer behind for
            // the rest of the session — and a recycled id would inherit it.
            _visVersion = GeometryVersion;
            _visEye = eye;
            _visCursor = 0;
            PruneVisibility(boxes);
        }
        else if ((eye - _visEye).LengthSquared() > EntityVisibilityMoveSq)
        {
            _visEye = eye;
            _visCursor = 0;
        }

        int budget = Math.Min(EntityVisibilityBudget, boxes.Count);
        for (int n = 0; n < budget; n++)
        {
            if (_visCursor >= boxes.Count)
                _visCursor = 0;
            VmapPickIndex.EntityEntry ee = boxes[_visCursor++];

            NVec3 centre = (ee.Mins + ee.Maxs) * 0.5f;
            float half = (ee.Maxs - ee.Mins).Length() * 0.5f;

            // Standing inside the box is visible by definition: the pick skips back faces, so an eye inside a
            // solid sees nothing blocking, and an entity you are stood in would otherwise flicker.
            bool visible = (centre - _visEye).LengthSquared() <= half * half
                           || !VmapPicking.IsOccluded(PickIndex, _visEye, centre);

            if (!_entityVisible.TryGetValue(ee.Entity.Id, out bool was) || was != visible)
                _visStamp++;
            _entityVisible[ee.Entity.Id] = visible;
        }
    }

    private void PruneVisibility(IReadOnlyList<VmapPickIndex.EntityEntry> boxes)
    {
        if (_entityVisible.Count == 0)
            return;

        _visLive.Clear();
        foreach (VmapPickIndex.EntityEntry ee in boxes)
            _visLive.Add(ee.Entity.Id);

        _visDead.Clear();
        foreach (int id in _entityVisible.Keys)
            if (!_visLive.Contains(id))
                _visDead.Add(id);

        foreach (int id in _visDead)
            _entityVisible.Remove(id);
        if (_visDead.Count > 0)
            _visStamp++;
    }

    /// <summary>
    /// Which entities a pick may return. Allocated once and reused: it is handed to the pick every frame, and
    /// a fresh closure per frame is garbage the editor does not need to make.
    /// </summary>
    private Func<VmapEntity, bool>? _entityPickFilter;

    private Func<VmapEntity, bool> EntityPickFilter
        => _entityPickFilter ??= e => ShouldBoxEntity(e) && IsEntityVisible(e.Id);

    /// <summary>
    /// Whether the current tool owns this entity (backlog T2): the Light tool takes lights, everything else
    /// takes everything that is not one.
    ///
    /// A PARTITION, not a preference — with both tools showing lights, splitting them would have bought
    /// nothing, since the reason to split is that a hundred light boxes bury the twenty pickups among them.
    /// The classification is <see cref="EntityDefs.CategoryFor"/>, the same rule the create palette groups by,
    /// rather than a second classname test that could disagree with it.
    /// </summary>
    public bool ShouldBoxEntity(VmapEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        bool isLight = EntityDefs.CategoryFor(entity.ClassName) == "light";
        return Tool == EditorTool.Light ? isLight : !isLight;
    }

    // =============================================================================================
    //  Picking + hover
    // =============================================================================================

    // Last ray the hover was solved for, so a still camera does not re-pick.
    private NVec3 _lastPickOrigin;
    private NVec3 _lastPickDir;
    private int _lastPickVersion = -1;
    private int _lastPickVisStamp = -1;
    private EditorTool _lastPickTool = (EditorTool)(-1);

    /// <summary>
    /// Re-solve the crosshair hover, but only when the answer can have changed.
    ///
    /// A pick evaluates brush windings across the whole document, and a real map is thousands of brushes â€” on
    /// stormkeep (5400) doing that every frame cost tens of milliseconds and showed up as a CPU-LOGIC hitch.
    /// The hover can only change when the view moves, the geometry changes, or the tool changes, so gate on
    /// exactly those. Standing still is the common case while a mapper reads the HUD or lines up a shot.
    /// </summary>
    private void UpdateCrosshairHover()
    {
        (NVec3 origin, NVec3 dir) = ActiveRay();

        // ~0.02 units of movement and ~0.1 degrees of rotation are well below what could select a different
        // feature, so treating them as "unchanged" costs nothing visible.
        bool sameRay = (origin - _lastPickOrigin).LengthSquared() < 4e-4f
                       && NVec3.Dot(dir, _lastPickDir) > 0.9999985f;

        // ...and when the entity-visibility sweep has changed its mind: an entity that just went behind a wall
        // must stop being grabbable even though nothing about the ray moved.
        if (sameRay && _lastPickVersion == GeometryVersion && _lastPickTool == Tool
            && _lastPickVisStamp == _visStamp)
            return;

        _lastPickOrigin = origin;
        _lastPickDir = dir;
        _lastPickVersion = GeometryVersion;
        _lastPickVisStamp = _visStamp;
        _lastPickTool = Tool;

        if (Tool == EditorTool.None)
        {
            Hover = default;   // nothing picked, nothing outlined, and no pick cost either
            return;
        }

        PickIndex.EnsureBuilt(_document!, GeometryVersion, IncludeToolBrushes);
        Hover = ResolveBrushEntity(
            VmapPicking.Pick(PickIndex, origin, dir, PickMode(), GrabRadius, PickRange, EntityPickFilter));
    }

    /// <summary>
    /// With an entity tool up, a hit on geometry OWNED by a brush entity selects that entity (backlog F4).
    ///
    /// A brush entity has no origin, so the pick index deliberately gives it no box — clicking a door returns
    /// one of the door's brushes. Every entity-driven path then silently missed it: the key inspector had
    /// nothing to inspect, delete removed the geometry without the entity, and dissolve had no way in. Which
    /// meant that before this, a mapper could create a <c>func_door</c> and then never configure it.
    ///
    /// Only under the entity tools. With the brush tool up, clicking a door has to keep giving you the brush —
    /// that is how you edit the door's shape.
    /// </summary>
    private VmapPickResult ResolveBrushEntity(VmapPickResult hit)
    {
        if (_document is null || !hit.Hit || Tool is not (EditorTool.Entity or EditorTool.Light))
            return hit;

        VmapEntity? owner = hit.Selection.Kind switch
        {
            VmapSelectionKind.Brush or VmapSelectionKind.Face or VmapSelectionKind.Edge
                or VmapSelectionKind.Vertex => _document.OwnerOfBrush(hit.Selection.BrushId),
            VmapSelectionKind.Patch => _document.OwnerOfPatch(hit.Selection.PatchId),
            _ => null,
        };
        if (owner is null)
            return hit;

        return hit with { Selection = VmapSelection.OfEntity(owner.Id) };
    }

    /// <summary>The camera ray in Quake space â€” the crosshair is the view centre, so this is simply forward.</summary>
    private (NVec3 Origin, NVec3 Direction) CameraRay()
    {
        Transform3D t = _camera!.GlobalTransform;
        NVec3 origin = Coords.ToQuake(t.Origin);
        NVec3 dir = Coords.ToQuake(-t.Basis.Z);   // Godot cameras look down -Z
        return (origin, dir);
    }

    private VmapSelectionKind PickMode()
    {
        // Select resolves at object granularity by default, but its Face mode is exactly "pick the face
        // instead" â€” the one place the tool alone does not determine the pick kind.
        if (Tool == EditorTool.Select && Mode == ToolMode.Face)
            return VmapSelectionKind.Face;
        return EditorTools.PickKind(Tool);
    }

    // =============================================================================================
    //  Drag lifecycle
    // =============================================================================================

    /// <summary>
    /// A left-click in the 3D view. TWO-PHASE (Â§11.9): if the crosshair is on a manipulator handle this starts
    /// a transform on that handle's axis; otherwise it only SELECTS.
    ///
    /// Dragging the object body no longer transforms anything, and that is the point. The old behaviour moved
    /// the selection along both screen axes at once with no way to say "only Z", which is fine for shoving a
    /// prop roughly into place and useless for the alignment work an editor exists to do. Making the axis
    /// something you aim at turns it into a choice instead of an inference.
    ///
    /// Returns true when a drag actually began.
    /// </summary>
    public bool BeginDrag(bool addToSelection)
    {
        if (_session is null || _dragging)
            return false;

        // Paste mode owns the click outright: the ghost is under the crosshair and clicking puts it down.
        // Handled before the handle test because a fresh paste has no selection yet, so there are no handles
        // to compete with â€” and after a paste there ARE, which is exactly when you want them.
        if (Mode == ToolMode.Paste)
        {
            PasteAtCrosshair();
            return false;
        }

        // The Clip tool's click places a plane point, except with nothing selected yet â€” you have to be able
        // to pick the brushes to cut before you can aim a cut at them.
        if (Tool == EditorTool.Clip && _session.Selection.Count > 0)
        {
            AddClipPoint();
            return false;
        }

        // Measure never selects: every click is a point of the measurement.
        if (Tool == EditorTool.Measure)
        {
            AddMeasurePoint();
            return false;
        }

        // Paint owns the click outright, like Paste does: the gesture IS the drag, and there is no handle to
        // compete with.
        if (Tool == EditorTool.Paint && Mode != ToolMode.Browse)
            return BeginPaintStroke();

        // Control points are their own grab targets and there is no manipulator in that mode, so they get
        // the click before the handle test rather than competing with it.
        if (Tool == EditorTool.Patch && Mode == ToolMode.ControlPoints && TryGrabControlPoint())
            return true;

        // Jump-pad landing ring drag (backlog T15): grab the selected pad's landing ring to re-aim its arc.
        if (TryGrabJumpPadTargetHandle())
            return true;

        // --- phase two: a handle is under the crosshair, so transform along it ---
        if (_hoverHandle is { } handle && _session.Selection.Count > 0)
        {
            _grabbedHandle = handle;
            _dragSelection = _session.Selection[0];
            _dragStartPoint = handle.Tip;
            _dragDistance = HandleDistance(handle);
            _dragDelta = NVec3.Zero;
            _dragRaw = NVec3.Zero;
            _dragAngle = 0f;
            _dragScale = NVec3.One;
            _dragAxis = handle.Kind == HandleKind.ScaleUniform ? NVec3.Zero : handle.Axis;
            _dragSnap = default;
            TypedDrag.Clear();
            _dragging = true;
            return true;
        }

        // --- phase one: nothing grabbed, so this is a selection click ---
        if (!Hover.Hit)
        {
            // Clicking empty space clears the selection, which is also how you put the handles away.
            if (!addToSelection)
                _session.ClearSelection("Clear selection");
            return false;
        }

        SelectWithGroup(Hover.Selection, addToSelection);

        // Rebuild immediately rather than waiting for the next frame, so the handles are already grabbable by
        // the time the mapper's second click lands. At speed those two clicks are ~80ms apart.
        UpdateHandles();
        return false;
    }

    /// <summary>Distance from the eye to a handle, for the units-per-pixel conversion during its drag.</summary>
    private float HandleDistance(EditorHandle handle)
    {
        if (_camera is null)
            return 256f;
        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        return MathF.Max(1f, (handle.Tip - eye).Length());
    }

    /// <summary>
    /// Feed a mouse motion into the active drag. The CAMERA IS FROZEN while dragging (the host stops feeding
    /// mouse-look), so the pointer moves the geometry instead of the view.
    ///
    /// Dragging by turning your head was the first design and it felt awkward for exactly the reason you would
    /// expect: the thing being placed and the frame you judge it against move together. Fixing the view and
    /// moving the object against it is how editors do this, and it is what makes fine adjustment possible.
    /// </summary>
    public void ApplyDragMouse(Godot.Vector2 mouseDelta)
    {
        if (!_dragging || _camera is null)
            return;

        // World units per pixel at the grab depth, so the drag tracks the pointer 1:1 on screen. In ortho the
        // scale comes from the zoom instead, and the screen axes are the viewâ€™s own â€” which is what makes the
        // drag exactly planar: the projection axis is simply not among the directions it can move.
        float viewportH = MathF.Max(1f, _camera.GetViewport().GetVisibleRect().Size.Y);
        float unitsPerPixel;
        NVec3 screenRight, screenUp;

        if (OrthoActive)
        {
            unitsPerPixel = OrthoUnitsPerPixel;
            screenRight = OrthoRight;
            screenUp = OrthoUp;
        }
        else
        {
            unitsPerPixel = _camera.Projection == Camera3D.ProjectionType.Orthogonal
                ? _camera.Size / viewportH
                : 2f * MathF.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f) * MathF.Max(1f, _dragDistance) / viewportH;

            Transform3D t = _camera.GlobalTransform;
            screenRight = Coords.ToQuake(t.Basis.X);
            screenUp = Coords.ToQuake(t.Basis.Y);
        }

        // Screen Y grows downward, so an upward drag is -Y.
        // In ROTATE mode the pointer drives an ANGLE, not a displacement: horizontal travel turns the
        // selection about the grabbed ring's axis. Degrees-per-pixel is fixed rather than depth-scaled,
        // because a rotation has no depth for the drag to track against.
        if (Mode == ToolMode.Rotate)
        {
            _dragAngle += mouseDelta.X * 0.5f;
            return;
        }

        _dragRaw += screenRight * (mouseDelta.X * unitsPerPixel) - screenUp * (mouseDelta.Y * unitsPerPixel);

        if (Mode == ToolMode.Scale)
        {
            UpdateScaleFromRaw();
            return;
        }

        UpdateDragFromRaw();
    }

    /// <summary>
    /// Turn the accumulated pointer travel into per-axis scale factors. The reach (pivot to handle) is the
    /// denominator, so dragging a handle to twice its distance from the pivot doubles the selection â€” which is
    /// what makes the gesture feel proportional on a small brush and a large one alike.
    /// </summary>
    private void UpdateScaleFromRaw()
    {
        if (_grabbedHandle is not { } handle || !TryGetManipulatorOrigin(out NVec3 pivot))
        {
            _dragScale = NVec3.One;
            return;
        }

        float along;
        float reach;

        if (handle.Kind == HandleKind.ScaleUniform)
        {
            // The centre handle sits ON the pivot, so it has no axis of its own to project onto. Drag right to
            // grow: a horizontal gesture is the one that reads as "bigger" without an axis to follow.
            NVec3 right = Coords.ToQuake(_camera!.GlobalTransform.Basis.X);
            along = NVec3.Dot(_dragRaw, right);

            // Scale against the selection's own size, so the same pointer travel is proportionally the same
            // change on a 16-unit crate and a 1024-unit hall.
            reach = SelectionReach();
        }
        else
        {
            along = NVec3.Dot(_dragRaw, handle.Axis * handle.Sign);
            reach = MathF.Max(1f, (handle.Tip - pivot).Length());
        }

        _dragScale = VmapHandles.ScaleFactors(handle, along, reach, ScaleSelectionOp.MinFactor);
    }

    /// <summary>
    /// Half the diagonal of everything selected, floored so a degenerate selection cannot divide by zero.
    ///
    /// It is the denominator of the uniform-scale drag, so it has to be the distance from the pivot to the
    /// farthest thing the drag will move — otherwise the same pointer travel means wildly different amounts of
    /// scaling depending on what is selected. Reading only the BRUSHES was fine while brushes were the only
    /// thing that could be scaled; since entity scaling landed, an entity-only selection fell through to the
    /// 16-unit floor and its centre handle was four to forty times too sensitive.
    ///
    /// One union rather than the largest individual extent, because a pair of objects a thousand units apart
    /// is a thousand-unit selection however small each of them is. For the single-brush case the two are the
    /// same number, which is the case the old form was written against.
    /// </summary>
    private float SelectionReach()
    {
        if (_document is null || _session is null)
            return 64f;

        return VmapEdit.TryGetSelectionBounds(
                _document, _session.SelectedBrushIds(), SelectedPatchIds(), SelectedEntityIds(), Defs,
                out NVec3 lo, out NVec3 hi)
            ? MathF.Max(16f, (hi - lo).Length() * 0.5f)
            : 16f;
    }

    /// <summary>Accumulated, unsnapped drag offset in world space.</summary>
    private NVec3 _dragRaw;

    /// <summary>Per-axis scale factors the current drag would apply (one outside a scale drag).</summary>
    private NVec3 _dragScale = NVec3.One;

    /// <summary>The pending scale, for the ghost preview and the HUD readout.</summary>
    public NVec3 DragScale => _dragging && Mode == ToolMode.Scale ? _dragScale : NVec3.One;

    /// <summary>Accumulated rotation in degrees while dragging in <see cref="ToolMode.Rotate"/>.</summary>
    private float _dragAngle;

    /// <summary>Snapped rotation the current drag would apply, in degrees (0 outside a rotate drag).</summary>
    public float DragAngle => Mode == ToolMode.Rotate && _dragging
        ? VmapEdit.SnapToGrid(_dragAngle, AngleSnapDegrees)
        : 0f;

    /// <summary>Rotation snap step. 15 degrees matches Radiant's default and keeps geometry on nice angles.</summary>
    public const float AngleSnapDegrees = 15f;

    /// <summary>The axis a face push is constrained to (its normal); zero for a free 3D drag.</summary>
    private NVec3 _dragAxis;

    /// <summary>The constrained drag axis, for the HUD/gizmo axis readout. Zero when the drag is free.</summary>
    public NVec3 DragAxis => _dragAxis;

    /// <summary>
    /// The axis a rotate drag turns about: the ring the mapper actually grabbed. Falls back to the world axis
    /// the camera is most nearly looking along (so the ring you can see face-on is the one that turns) only
    /// when a rotation is driven from a key rather than a handle.
    /// </summary>
    private NVec3 RotationAxis()
    {
        if (_grabbedHandle is { Kind: HandleKind.RotateRing } ring)
            return ring.Axis;

        // In an elevation view there is only one axis a rotation can be about and still be visible: the one
        // you are looking down. Radiant behaves the same way, and it is why 2D views are where angles get set.
        if (OrthoActive)
            return OrthoForward;

        if (_camera is null)
            return new NVec3(0f, 0f, 1f);

        NVec3 fwd = Coords.ToQuake(-_camera.GlobalTransform.Basis.Z);
        float ax = MathF.Abs(fwd.X), ay = MathF.Abs(fwd.Y), az = MathF.Abs(fwd.Z);
        if (az >= ax && az >= ay) return new NVec3(0f, 0f, 1f);
        return ax >= ay ? new NVec3(1f, 0f, 0f) : new NVec3(0f, 1f, 0f);
    }

    /// <summary>
    /// Resolve the raw drag into the committed delta: constrain to what the grabbed handle permits, then snap.
    ///
    /// The handle is the authority now. A face push is still one-dimensional along its own normal, but for
    /// everything else the axis comes from the arrow or pad the mapper aimed at rather than being inferred
    /// from the direction the mouse happened to travel.
    /// </summary>
    private void UpdateDragFromRaw()
    {
        NVec3 raw = _dragRaw;

        // Constrain FIRST, so snapping quantizes the motion that will actually be applied rather than a
        // free 3D position that then gets projected (which lands off-grid).
        if (_grabbedHandle is { } handle)
            raw = VmapHandles.ConstrainDrag(handle, raw);

        // A face push is one-dimensional: only motion along the face normal means anything, and allowing the
        // other two axes would let a careless drag shear the wall sideways.
        if (_dragSelection.Kind == VmapSelectionKind.Face && _dragAxis != NVec3.Zero)
        {
            float along = SnapDistance(NVec3.Dot(raw, _dragAxis));
            _dragDelta = _dragAxis * along;
            _dragSnap = default;
            return;
        }

        // An axis-constrained drag snaps per-component and never pulls off-axis; on a single-axis MoveAxis
        // drag with geometry snapping active, also check 1D alignment along that axis against nearby brushes
        // so the H9 snap guide ("Lines up with Brush #N face") engages cleanly with zero off-axis drift.
        if (_grabbedHandle is { Kind: HandleKind.MoveAxis } axisHandle)
        {
            if (SnapEnabled && !SnapInverted && TrySnapAlongAxis(axisHandle.Axis, raw, out NVec3 snappedDelta, out VmapPicking.SnapResult axisSnap))
            {
                _dragDelta = snappedDelta;
                _dragSnap = axisSnap;
                return;
            }

            _dragDelta = new NVec3(SnapDistance(raw.X), SnapDistance(raw.Y), SnapDistance(raw.Z));
            _dragSnap = default;
            return;
        }

        if (_grabbedHandle is { Kind: HandleKind.MovePlane })
        {
            _dragDelta = new NVec3(SnapDistance(raw.X), SnapDistance(raw.Y), SnapDistance(raw.Z));
            _dragSnap = default;
            return;
        }

        PickIndex.EnsureBuilt(_document!, GeometryVersion, IncludeToolBrushes);
        NVec3 resolved = VmapPicking.ResolveDragPosition(
            PickIndex, _dragStartPoint + raw, GridSnapSize, SnapRadius,
            _session!.SelectedBrushIds(), out _dragSnap);
        _dragDelta = resolved - _dragStartPoint;
    }

    /// <summary>
    /// Quantize a distance to the grid, honouring the held-Ctrl inversion (Â§11.9): Ctrl flips whichever way
    /// the grid toggle is currently set, so you can drop off-grid for one drag without changing the setting,
    /// and equally snap for one drag while working freehand.
    /// </summary>
    private float SnapDistance(float value) => VmapEdit.SnapToGrid(value, EffectiveGridSnap);

    /// <summary>
    /// The grid step a drag actually quantizes to: the grid size when the grid is on, zero (no snapping) when
    /// it is off, and inverted while Ctrl is held.
    ///
    /// Tying this to the grid TOGGLE rather than snapping unconditionally is a correctness fix as much as a
    /// feature: the HUD has always been able to say "Grid: OFF" while every drag still quantized to 64 units,
    /// which is a readout that contradicts what the editor does.
    /// </summary>
    public float EffectiveGridSnap
    {
        get
        {
            // Gated on the SNAP toggle, not the draw toggle: whether the grid is visible and whether edits
            // align to it are now separate questions, and a mapper who hides the lines to see the room has not
            // asked for their next drag to stop aligning.
            bool on = Cvar(EditorGrid.CvarSnapEnabled, 1f) != 0f;
            if (SnapInverted)
                on = !on;
            return on ? GridSnapSize : 0f;
        }
    }

    /// <summary>
    /// True while the grid snap is being temporarily inverted. Set by the host from the Ctrl key; read here so
    /// the drag maths and the HUD tip agree on one piece of state.
    /// </summary>
    public bool SnapInverted { get; set; }

    /// <summary>Commit the drag as a single op. Returns true when geometry actually changed.</summary>
    public bool EndDrag()
    {
        if (!_dragging || _session is null)
            return false;

        return CommitActiveDrag(_dragDelta, DragAngle, _dragScale);
    }

    /// <summary>
    /// Commit an exact user-typed mid-drag value (backlog H9) along the active drag axis, rotation ring,
    /// or scale handle without grid or angle re-quantization. Returns true when geometry changed.
    /// </summary>
    public bool ApplyTypedDragValue(float value)
    {
        if (!_dragging || _session is null || !float.IsFinite(value))
            return false;

        if (Mode == ToolMode.Rotate)
            return CommitActiveDrag(NVec3.Zero, value, NVec3.One);

        if (Mode == ToolMode.Scale)
        {
            if (value < ScaleSelectionOp.MinFactor)
            {
                Log.Info("editor: typed scale must be positive");
                CancelDrag();
                return false;
            }

            NVec3 scale = new(value, value, value);
            if (_grabbedHandle is { Kind: HandleKind.ScaleAxis } sh)
            {
                scale = new NVec3(
                    MathF.Abs(sh.Axis.X) > 0.5f ? value : 1f,
                    MathF.Abs(sh.Axis.Y) > 0.5f ? value : 1f,
                    MathF.Abs(sh.Axis.Z) > 0.5f ? value : 1f);
            }
            return CommitActiveDrag(NVec3.Zero, 0f, scale);
        }

        // Linear move / face push / control-point displacement along the active drag axis.
        NVec3 dir;
        if (_dragSelection.Kind == VmapSelectionKind.Face && _dragAxis.LengthSquared() > 1e-4f)
            dir = NVec3.Normalize(_dragAxis);
        else if (_grabbedHandle is { Kind: HandleKind.MoveAxis } mh && mh.Axis.LengthSquared() > 1e-4f)
            dir = NVec3.Normalize(mh.Axis);
        else if (_grabbedHandle is { Kind: HandleKind.MovePlane } mp)
            dir = _dragDelta.LengthSquared() > 1e-4f ? NVec3.Normalize(_dragDelta) : NVec3.Normalize(mp.Axis);
        else if (_dragAxis.LengthSquared() > 1e-4f)
            dir = NVec3.Normalize(_dragAxis);
        else if (_dragDelta.LengthSquared() > 1e-4f)
            dir = NVec3.Normalize(_dragDelta);
        else
            dir = new NVec3(1f, 0f, 0f);

        return CommitActiveDrag(dir * value, 0f, NVec3.One);
    }

    private bool CommitActiveDrag(NVec3 delta, float angle, NVec3 scale)
    {
        if (!_dragging || _session is null)
            return false;

        VmapSelection sel = _dragSelection;
        ToolMode mode = Mode;

        if (_strokeMapId != 0)
        {
            bool painted = EndPaintStroke();
            CancelDrag();
            return painted;
        }

        // Resolve everything that depends on the grabbed handle BEFORE clearing it: RotationAxis() reads the
        // grabbed ring, and the manipulator origin is the scale pivot.
        NVec3 rotAxis = RotationAxis();
        bool havePivot = TryGetManipulatorOrigin(out NVec3 pivot);
        int grabbedControl = _grabbedControl;
        int grabbedJumpPadId = _draggingJumpPadId;
        CancelDrag();

        if (grabbedControl >= 0)
        {
            _grabbedControl = grabbedControl;
            bool ok = EndControlPointDrag(delta);
            _grabbedControl = -1;
            return ok;
        }

        if (grabbedJumpPadId != 0)
            return EndJumpPadTargetDrag(grabbedJumpPadId, delta);

        if (mode == ToolMode.Rotate)
        {
            // Rotate the whole selection about its own centre, on the axis of the ring that was grabbed.
            List<int> rotIds = _session.SelectedBrushIds();
            List<int> rotPatches = SelectedPatchIds();
            List<int> rotEntities = SelectedEntityIds();
            if (angle == 0f || !havePivot || (rotIds.Count == 0 && rotPatches.Count == 0 && rotEntities.Count == 0))
                return false;

            // Entities turn about the vertical axis with their facing keys, which is a different op from the
            // geometry rotate â€” a spawn's direction lives in a key, not in its shape.
            if (rotEntities.Count > 0)
            {
                bool turned = CommitOp(new RotateEntitiesOp(rotEntities, pivot, angle));
                if (rotIds.Count == 0 && rotPatches.Count == 0)
                {
                    if (turned)
                        GeometryVersion++;
                    return turned;
                }
            }

            // ONE op for the whole selection: a mixed brush+patch rotate about a shared pivot has to be a
            // single undo step, because a single drag produced it.
            if (!CommitOp(new RotateSelectionOp(rotIds, rotPatches, pivot, rotAxis, angle, TextureLock)))
            {
                Log.Info("editor: rotation refused â€” that would break the brush");
                return false;
            }

            GeometryVersion++;
            return true;
        }

        if (mode == ToolMode.Scale)
        {
            if (scale == NVec3.One || !havePivot)
                return false;

            List<int> scaleBrushes = _session.SelectedBrushIds();
            List<int> scalePatches = SelectedPatchIds();
            List<int> scaleEntities = SelectedEntityIds();
            if (scaleBrushes.Count == 0 && scalePatches.Count == 0 && scaleEntities.Count == 0)
                return false;

            if (!CommitOp(new ScaleSelectionOp(
                    scaleBrushes, scalePatches, pivot, scale, TextureLock, scaleEntities, _document)))
            {
                // Only a BRUSH can refuse a scale (a degenerate solid); patches and point entities cannot.
                // Saying "brush" when none was selected is what made this read as a different bug than it was.
                Log.Info(scaleBrushes.Count > 0
                    ? "editor: scale refused - that would break the brush"
                    : "editor: nothing in the selection can be scaled");
                return false;
            }
            GeometryVersion++;
            return true;
        }

        if (delta == NVec3.Zero)
            return false;   // a click, not a drag

        // An entity-only selection moves through the entity op: a point entity has no geometry to translate,
        // and a brush entity's move has to travel to the brushes it owns.
        List<int> moveEntities = SelectedEntityIds();
        if (moveEntities.Count > 0 && _session.SelectedBrushIds().Count == 0 && SelectedPatchIds().Count == 0)
        {
            if (!CommitOp(new MoveEntitiesOp(moveEntities, delta, _document, TextureLock)))
                return false;
            GeometryVersion++;
            return true;
        }

        IVmapOp? op = sel.Kind switch
        {
            // A patch moves as a whole object â€” it has no plane set to push or corner to refit.
            VmapSelectionKind.Patch => new TranslatePatchesOp(SelectedPatchIds(), delta),
            VmapSelectionKind.Face => BuildFaceOp(sel, delta),
            VmapSelectionKind.Vertex or VmapSelectionKind.Edge => new MoveVerticesOp(sel.BrushId, sel.Vertices, delta),
            VmapSelectionKind.Brush => new TranslateBrushesOp(_session.SelectedBrushIds(), delta, TextureLock),
            _ => null,
        };
        if (op is null)
            return false;

        if (!CommitOp(op))
        {
            // Refused: the drag would have produced invalid geometry (Â§11.4). Say so rather than leaving the
            // mapper wondering why the wall snapped back.
            Log.Info("editor: edit refused â€” that would break the brush");
            return false;
        }

        GeometryVersion++;
        return true;
    }

    /// <summary>
    /// Check 1D alignment along a single cardinal drag axis against nearby non-selected brush faces without
    /// introducing any off-axis drift.
    /// </summary>
    private bool TrySnapAlongAxis(NVec3 axis, NVec3 rawDelta, out NVec3 snappedDelta, out VmapPicking.SnapResult snap)
    {
        snappedDelta = NVec3.Zero;
        snap = default;
        if (_document is null || _session is null || !TryGetSelectionBounds(out NVec3 selLo, out NVec3 selHi))
            return false;

        int comp = MathF.Abs(axis.X) > 0.5f ? 0 : MathF.Abs(axis.Y) > 0.5f ? 1 : MathF.Abs(axis.Z) > 0.5f ? 2 : -1;
        if (comp < 0)
            return false;

        float radius = SnapRadius;
        if (radius <= 0f)
            return false;

        static float Comp(NVec3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;

        NVec3 movedLo = selLo + rawDelta;
        NVec3 movedHi = selHi + rawDelta;
        NVec3 movedMid = (movedLo + movedHi) * 0.5f;
        float curLo = Comp(movedLo, comp);
        float curHi = Comp(movedHi, comp);

        var excluded = new HashSet<int>(_session.SelectedBrushIds());
        PickIndex.EnsureBuilt(_document, GeometryVersion, IncludeToolBrushes);

        float bestDist = radius + 0.001f;
        float bestShift = 0f;
        int bestBrushId = 0;
        NVec3 bestPoint = NVec3.Zero;
        const float LateralReach = 512f;

        foreach (VmapPickIndex.Entry entry in PickIndex.Entries)
        {
            if (excluded.Contains(entry.Brush.Id))
                continue;

            // Skip brushes far away laterally so unrelated rooms never pull an alignment guide.
            bool nearLateral = true;
            for (int c = 0; c < 3; c++)
            {
                if (c == comp) continue;
                float bLo = Comp(entry.Mins, c);
                float bHi = Comp(entry.Maxs, c);
                float sLo = Comp(movedLo, c);
                float sHi = Comp(movedHi, c);
                if (bHi + LateralReach < sLo || bLo - LateralReach > sHi)
                {
                    nearLateral = false;
                    break;
                }
            }
            if (!nearLateral)
                continue;

            float tLo = Comp(entry.Mins, comp);
            float tHi = Comp(entry.Maxs, comp);

            // Check the four face-alignment pairings (min/max against target min/max).
            void Consider(float targetVal, float shift)
            {
                float d = MathF.Abs(shift);
                if (d >= bestDist)
                    return;

                bestDist = d;
                bestShift = shift;
                bestBrushId = entry.Brush.Id;
                bestPoint = comp switch
                {
                    0 => new NVec3(targetVal, Math.Clamp(movedMid.Y, entry.Mins.Y, entry.Maxs.Y), Math.Clamp(movedMid.Z, entry.Mins.Z, entry.Maxs.Z)),
                    1 => new NVec3(Math.Clamp(movedMid.X, entry.Mins.X, entry.Maxs.X), targetVal, Math.Clamp(movedMid.Z, entry.Mins.Z, entry.Maxs.Z)),
                    _ => new NVec3(Math.Clamp(movedMid.X, entry.Mins.X, entry.Maxs.X), Math.Clamp(movedMid.Y, entry.Mins.Y, entry.Maxs.Y), targetVal),
                };
            }

            Consider(tLo, tLo - curLo);
            Consider(tHi, tHi - curLo);
            Consider(tLo, tLo - curHi);
            Consider(tHi, tHi - curHi);
        }

        if (bestBrushId == 0)
            return false;

        snappedDelta = comp switch
        {
            0 => new NVec3(rawDelta.X + bestShift, 0f, 0f),
            1 => new NVec3(0f, rawDelta.Y + bestShift, 0f),
            _ => new NVec3(0f, 0f, rawDelta.Z + bestShift),
        };
        snap = new VmapPicking.SnapResult
        {
            Snapped = true,
            Position = bestPoint,
            TargetKind = VmapSelectionKind.Face,
            TargetBrushId = bestBrushId,
            TargetPoints = new[] { bestPoint },
        };
        return true;
    }

    // =============================================================================================
    //  Scale aids (backlog H10, overhaul plan §9) — player-size ghost & reachability floor reference
    // =============================================================================================

    /// <summary>
    /// Resolve the floor point under the crosshair for dropping or previewing the H10 player-size ghost.
    /// Hits a floor directly when aiming at one; when aiming at a wall, steps off the wall by 18u and drops
    /// straight down onto the floor beneath so the 32u player hull stands cleanly beside the wall.
    /// </summary>
    public bool TryGetCrosshairFloorPoint(out NVec3 floorPoint)
    {
        floorPoint = NVec3.Zero;
        if (_camera is null)
            return false;

        (NVec3 origin, NVec3 dir) = ActiveRay();
        if (_document is not null)
        {
            PickIndex.EnsureBuilt(_document, GeometryVersion, IncludeToolBrushes);
            VmapPickResult hit = VmapPicking.Pick(
                PickIndex, origin, dir, VmapSelectionKind.Brush, GrabRadius, PickRange);
            if (hit.Hit)
            {
                if (hit.Normal.Z >= 0.5f)
                {
                    floorPoint = hit.Point;
                    return true;
                }

                // Aimed at a wall/ceiling: step off the surface and drop onto the floor beneath.
                NVec3 probeStart = hit.Point + hit.Normal * 18f;
                VmapPickResult down = VmapPicking.Pick(
                    PickIndex, probeStart, new NVec3(0f, 0f, -1f), VmapSelectionKind.Brush, GrabRadius, 1024f);
                floorPoint = down.Hit ? down.Point : hit.Point;
                return true;
            }
        }

        if (TryGetPastePoint(out NVec3 fallback))
        {
            if (_document is not null)
            {
                VmapPickResult down = VmapPicking.Pick(
                    PickIndex, fallback + new NVec3(0f, 0f, 32f), new NVec3(0f, 0f, -1f), VmapSelectionKind.Brush, GrabRadius, 1024f);
                floorPoint = down.Hit ? down.Point : fallback;
            }
            else
            {
                floorPoint = fallback;
            }
            return true;
        }

        return false;
    }

    /// <summary>Pin the H10 player-size ghost at the current crosshair floor hit.</summary>
    public bool DropPlayerGhostAtCrosshair()
    {
        if (!TryGetCrosshairFloorPoint(out NVec3 floor))
            return false;

        PinnedPlayerGhostFloor = floor;
        return true;
    }

    /// <summary>Unpin any dropped player-size ghost so <c>cl_editor_player_ghost 1</c> tracks the crosshair live.</summary>
    public void ClearPinnedPlayerGhost() => PinnedPlayerGhostFloor = null;

    /// <summary>Return the floor anchor for drawing the player-size ghost when <see cref="ShowPlayerGhost"/> is on.</summary>
    public bool TryGetPlayerGhostFloor(out NVec3 floorPoint)
    {
        floorPoint = NVec3.Zero;
        if (!ShowPlayerGhost)
            return false;

        if (PinnedPlayerGhostFloor is { } pinned)
        {
            floorPoint = pinned;
            return true;
        }

        return TryGetCrosshairFloorPoint(out floorPoint);
    }

    /// <summary>
    /// Resolve the reference standing floor height directly beneath the editor camera for the H10
    /// reachability overlay (<see cref="ShowReachOverlay"/>).
    /// </summary>
    public bool TryGetReferenceFloorZ(out float floorZ)
    {
        floorZ = 0f;
        if (_camera is null)
            return false;

        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        if (_document is not null)
        {
            PickIndex.EnsureBuilt(_document, GeometryVersion, IncludeToolBrushes);
            VmapPickResult down = VmapPicking.Pick(
                PickIndex, eye, new NVec3(0f, 0f, -1f), VmapSelectionKind.Brush, GrabRadius, 2048f);
            if (down.Hit)
            {
                floorZ = down.Point.Z;
                return true;
            }
        }

        floorZ = eye.Z - EditorScaleAidsModel.EyeHeightFromFeet;
        return true;
    }

    // =============================================================================================
    //  Measure tool (Â§11.8, Â§11.9) â€” distance, angle, and the reachability a desktop editor cannot answer
    // =============================================================================================

    private readonly List<NVec3> _measurePoints = new();

    /// <summary>Points clicked for the current measurement, for the gizmo to draw.</summary>
    public IReadOnlyList<NVec3> MeasurePoints => _measurePoints;

    /// <summary>How many points the current measure mode wants.</summary>
    public int MeasurePointsNeeded => Mode == ToolMode.Angle ? 3 : 2;

    /// <summary>Add a measure point at the crosshair, starting over once the previous measurement is complete.</summary>
    public bool AddMeasurePoint()
    {
        if (Tool != EditorTool.Measure || !TryGetPastePoint(out NVec3 p))
            return false;

        if (_measurePoints.Count >= MeasurePointsNeeded)
            _measurePoints.Clear();
        _measurePoints.Add(p);
        return true;
    }

    /// <summary>Drop the current measurement.</summary>
    public void ClearMeasurePoints() => _measurePoints.Clear();

    /// <summary>
    /// The measurement as a line of text, or empty when not enough points are down.
    ///
    /// Reachability is the mode worth having: it answers "can a player cross this" out of the same
    /// <c>sv_jumpvelocity</c> and <c>sv_gravity</c> the movement code runs on, which is the one question a
    /// desktop editor structurally cannot answer.
    /// </summary>
    public string MeasureReadout()
    {
        if (_measurePoints.Count < 2)
            return _measurePoints.Count == 1
                ? "click a second point"
                : "click two points";

        if (Mode == ToolMode.Angle)
        {
            if (_measurePoints.Count < 3)
                return "click a third point";
            float deg = VmapMeasure.Angle(_measurePoints[0], _measurePoints[1], _measurePoints[2]);
            return $"{deg:0.##}Â° at the first point";
        }

        if (Mode == ToolMode.Reachability)
            return VmapMeasure.Describe(_measurePoints[0], _measurePoints[1], ReachParams.Default);

        NVec3 a = _measurePoints[0], b = _measurePoints[1];
        return $"{VmapMeasure.Distance(a, b):0.#}u   "
            + $"run {VmapMeasure.HorizontalDistance(a, b):0.#}   "
            + $"rise {VmapMeasure.Rise(a, b):+0.#;-0.#;0}";
    }

    /// <summary>
    /// Extrude the hovered or selected face into a new brush. Distance defaults to the grid step, so the
    /// result lands aligned with whatever the mapper is already building against.
    /// </summary>
    public bool ExtrudeFace(float distance)
    {
        if (_session is null)
            return false;

        VmapSelection sel = _session.Selection.Count > 0 ? _session.Selection[0] : Hover.Selection;
        if (sel.Kind != VmapSelectionKind.Face || sel.FaceIndex < 0)
        {
            Log.Info("editor: aim at or select a face to extrude");
            return false;
        }

        var op = new ExtrudeFaceOp(sel.BrushId, sel.FaceIndex, distance);
        if (!Commit(op))
        {
            Log.Info("editor: extrude refused â€” that would not make a valid solid");
            return false;
        }

        // Select what was made, so it can be nudged or textured straight away. Skipped on a guest: the brush
        // does not exist until the server's echo lands, and there is no id yet to select.
        if (!LastOpDeferred)
        {
            _session.SetSelection(new[] { VmapSelection.OfBrush(op.CreatedBrushId) }, "Select extruded brush");
        }
        GeometryVersion++;
        return true;
    }

    /// <summary>Chamfer the hovered or selected edge.</summary>
    public bool BevelEdge(float size)
    {
        if (_session is null)
            return false;

        VmapSelection sel = _session.Selection.Count > 0 ? _session.Selection[0] : Hover.Selection;
        if (sel.Kind != VmapSelectionKind.Edge || sel.Vertices.Count < 2)
        {
            Log.Info("editor: aim at or select an edge to bevel");
            return false;
        }

        if (!Commit(new BevelEdgeOp(sel.BrushId, sel.Vertices[0], sel.Vertices[1], size)))
        {
            Log.Info("editor: bevel refused â€” that would not make a valid solid");
            return false;
        }
        GeometryVersion++;
        return true;
    }

    // =============================================================================================
    //  Paint (backlog F3) — strokes into a face's blend map
    // =============================================================================================

    /// <summary>Samples accumulated during the live stroke, in the target map's own UV space.</summary>
    private readonly List<System.Numerics.Vector2> _strokeSamples = new();

    private int _strokeMapId;

    /// <summary>True while a paint stroke is being dragged.</summary>
    public bool IsPainting => _strokeMapId != 0;

    /// <summary>The map being painted, for the host to know which atlas page to re-upload.</summary>
    public int PaintingMapId => _strokeMapId;

    /// <summary>
    /// Begin a stroke on the aimed face, creating its blend map if it has none.
    ///
    /// The blend map is created as its own op, so it is its own undo step: a mapper who paints a face and
    /// undoes twice gets the unpainted face back and then the un-mapped one, rather than a single step that
    /// does both.
    /// </summary>
    public bool BeginPaintStroke()
    {
        if (_session is null || _document is null || Tool != EditorTool.Paint)
            return false;

        if (Hover.Hit && Hover.Selection.Kind == VmapSelectionKind.Patch)
        {
            Log.Info("editor: patches have one material and no layers — there is nothing to paint on one");
            return false;
        }
        if (HoveredFace() is not { } hit)
        {
            Log.Info("editor: aim at a face to paint");
            return false;
        }

        VmapFace face = hit.Brush.Faces[hit.FaceIndex];
        if (face.BlendMapId == 0 || _document.FindBlendMap(face.BlendMapId) is null)
        {
            var make = new CreateBlendMapOp(hit.Brush.Id, hit.FaceIndex, BlendTexelSize);
            if (!Commit(make))
            {
                Log.Info("editor: could not make a blend map for that face");
                return false;
            }
            if (LastOpDeferred)
            {
                // On a guest the map does not exist until the server's echo lands, so there is nothing to
                // paint into yet. Say so rather than silently swallowing the drag.
                Log.Info("editor: blend map submitted — paint again once it lands");
                return false;
            }
            GeometryVersion++;      // a NEW map changes the atlas, so the world does have to rebuild
            face = hit.Brush.Faces[hit.FaceIndex];
        }

        _strokeMapId = face.BlendMapId;
        _strokeSamples.Clear();
        AddPaintSample();
        return true;
    }

    /// <summary>
    /// Add the crosshair's current position to the live stroke.
    ///
    /// Called per frame while the button is held. Nothing is committed here: one drag is one op, exactly as
    /// every other gesture in the editor works, and a per-frame op would be a per-frame undo step.
    /// </summary>
    public bool AddPaintSample()
    {
        if (_strokeMapId == 0 || _document is null)
            return false;
        if (_document.FindBlendMap(_strokeMapId) is not { } map)
            return false;
        if (!Hover.Hit)
            return false;

        System.Numerics.Vector2 uv = map.Projection.Evaluate(Hover.Point);
        if (uv.X is < -0.5f or > 1.5f || uv.Y is < -0.5f or > 1.5f)
            return false;    // the crosshair wandered off this face

        // Skip a sample that lands on top of the last one: a held brush would otherwise stack dozens of
        // identical stamps and drive the weight to full in a frame.
        if (_strokeSamples.Count > 0
            && (uv - _strokeSamples[^1]).LengthSquared() < 1e-6f)
            return false;

        _strokeSamples.Add(uv);
        return true;
    }

    /// <summary>Commit the stroke as one op. Returns true when anything was painted.</summary>
    public bool EndPaintStroke()
    {
        int mapId = _strokeMapId;
        _strokeMapId = 0;
        if (mapId == 0 || _session is null || _document is null || _strokeSamples.Count == 0)
            return false;

        VmapPaintMode mode = Mode switch
        {
            ToolMode.EraseWeight => VmapPaintMode.Subtract,
            ToolMode.SmoothWeight => VmapPaintMode.Smooth,
            _ => VmapPaintMode.Add,
        };

        var op = new PaintBlendOp(
            mapId, PaintChannel, mode, _strokeSamples, PaintRadius, PaintStrength, PaintHardness, _document);
        _strokeSamples.Clear();

        if (!Commit(op))
            return false;

        // Deliberately NOT a GeometryVersion bump: a stroke changes texels and nothing else, and the world
        // rebuild it would trigger costs the better part of a second. What changed is the atlas image, which
        // the host re-uploads in place.
        BlendVersion++;
        return true;
    }

    /// <summary>
    /// Bumped whenever painted texels change, so the host knows to re-upload the atlas — WITHOUT the world
    /// rebuild a geometry-version bump would force.
    /// </summary>
    public int BlendVersion { get; private set; }

    /// <summary>Called by the replication path when a peer's paint lands.</summary>
    public void BumpBlendVersion() => BlendVersion++;

    // =============================================================================================
    //  CSG (backlog F5, F6) — one-shot verbs on the selection
    // =============================================================================================

    /// <summary>
    /// Carve the selected brush out of everything it overlaps (backlog F5) — Radiant's subtract, and the
    /// doorway workflow the editor had no substitute for.
    ///
    /// The cutter is the FIRST selected brush and it survives, so the same block cuts the next doorway. The
    /// target set is resolved here and travels on the op explicitly, because Apply has to be deterministic
    /// from the wire line alone: a peer replaying it must carve the same brushes, not re-derive them from a
    /// document that may already have moved on.
    /// </summary>
    public bool SubtractSelection()
    {
        if (_session is null || _document is null)
            return false;

        List<int> selected = _session.SelectedBrushIds();
        if (selected.Count == 0)
        {
            Log.Info("editor: select the brush to cut OUT — everything it overlaps gets carved");
            return false;
        }

        int cutter = selected[0];
        List<int> targets = SubtractBrushesOp.ResolveTargets(_document, cutter, IncludeToolBrushes);
        if (targets.Count == 0)
        {
            Log.Info("editor: that brush overlaps nothing to carve");
            return false;
        }

        var op = new SubtractBrushesOp(cutter, targets);
        if (!Commit(op))
        {
            Log.Info("editor: subtract refused — too many pieces, or the cut would not make valid solids");
            return false;
        }

        if (!LastOpDeferred)
            foreach (int id in op.CreatedBrushIds)
                _session.Selection.Add(VmapSelection.OfBrush(id));

        GeometryVersion++;
        Log.Info($"editor: carved {targets.Count} brush(es) into {op.CreatedBrushIds.Count + targets.Count}"
                 + " — the cutter is still there, delete it when you are done with it");
        return true;
    }

    /// <summary>
    /// Turn the selected brushes into shells (backlog F6). <paramref name="outward"/> false hollows them —
    /// the walls come out of the brush; true makes a ROOM, where the void is exactly the volume you drew and
    /// the walls grow outside it.
    /// </summary>
    public bool HollowSelection(float thickness, bool outward)
    {
        if (_session is null)
            return false;

        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count == 0)
        {
            Log.Info("editor: select the brushes to hollow");
            return false;
        }

        var op = new HollowBrushesOp(ids, thickness, outward);
        if (!Commit(op))
        {
            Log.Info($"editor: {(outward ? "room" : "hollow")} refused — "
                     + $"{thickness:0.##}u leaves no space inside at least one of them");
            return false;
        }

        if (!LastOpDeferred)
            foreach (int id in op.CreatedBrushIds)
                _session.Selection.Add(VmapSelection.OfBrush(id));

        GeometryVersion++;
        Log.Info($"editor: {(outward ? "room" : "hollow")} at {thickness:0.##}u — "
                 + $"{ids.Count} brush(es) became {ids.Count + op.CreatedBrushIds.Count} walls");
        return true;
    }

    /// <summary>Fuse the selected brushes into one, when their union is genuinely convex (backlog F6).</summary>
    public bool MergeSelection()
    {
        if (_session is null)
            return false;

        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count < 2)
        {
            Log.Info("editor: select at least two brushes to merge");
            return false;
        }

        if (!Commit(new MergeBrushesOp(ids)))
        {
            Log.Info("editor: merge refused — that union is not a convex solid, "
                     + "or the brushes differ in detail/content/owner");
            return false;
        }

        // The survivor keeps the first id, so re-selecting it is the whole cleanup.
        _session.SetSelection(new[] { VmapSelection.OfBrush(ids[0]) }, "Select merged brush");
        GeometryVersion++;
        Log.Info($"editor: merged {ids.Count} brushes into #{ids[0]}");
        return true;
    }

    /// <summary>Snap the selected brushes' corners onto the grid.</summary>
    public bool SnapSelectionToGrid()
    {
        if (_session is null)
            return false;

        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count == 0)
        {
            Log.Info("editor: select something to snap");
            return false;
        }

        float grid = EffectiveGridSnap;
        if (grid <= 0f)
        {
            Log.Info("editor: the grid is off â€” nothing to snap to");
            return false;
        }

        if (!Commit(new SnapBrushToGridOp(ids, grid)))
        {
            Log.Info("editor: nothing moved (already aligned, or the snap would collapse a brush)");
            return false;
        }
        GeometryVersion++;
        return true;
    }

    /// <summary>
    /// Create a box brush at the crosshair, in the same box a patch would be built in â€” the selection's bounds
    /// when there is one, else a grid-sized cube. Radiant drags a footprint out in an ortho view; that gesture
    /// belongs to the ortho editing work, and this is the one that makes sense from a first-person crosshair.
    /// </summary>
    public bool CreateBrushAtCrosshair()
    {
        if (_session is null || !TryGetPatchBox(out NVec3 mins, out NVec3 maxs))
            return false;

        string material = PickedMaterial.Length > 0 ? PickedMaterial : "textures/exx/base_wall01";
        var op = new CreateBoxBrushOp(mins, maxs, material);
        if (!Commit(op))
        {
            Log.Info("editor: could not create a brush there");
            return false;
        }

        if (!LastOpDeferred)
        {
            _session.SetSelection(new[] { VmapSelection.OfBrush(op.CreatedBrushId) }, "Select created brush");
        }
        GeometryVersion++;
        return true;
    }

    /// <summary>
    /// Open (or switch) the T11/T12 interactive Shape Builder anchored at the crosshair — or centered on the
    /// selected wall bounds when opening <see cref="EditorShapeKind.CutOpening"/> with brushes selected.
    /// </summary>
    public bool OpenShapeBuilder(EditorShapeKind kind)
    {
        if (_document is null)
            return false;

        string material = PickedMaterial.Length > 0 ? PickedMaterial : ShapeBuilderSpec.DefaultMaterial;

        if (kind == EditorShapeKind.CutOpening
            && _session is not null
            && _session.SelectedBrushIds().Count > 0
            && TryGetSelectionBounds(out NVec3 selMin, out NVec3 selMax))
        {
            NVec3 selSize = selMax - selMin;
            int dir = selSize.X >= selSize.Y ? 0 : 1;
            var anchor = new NVec3((selMin.X + selMax.X) * 0.5f, (selMin.Y + selMax.Y) * 0.5f, selMin.Z);
            ShapeBuilderSpec spec = VmapShapeBuilders.DefaultSpecFor(kind, anchor, material, EffectiveGridSnap);
            float through = MathF.Max(32f, (dir == 0 ? selSize.Y : selSize.X) + 16f);
            float span = dir == 0 ? spec.Size.X : spec.Size.Y;
            float w = dir == 0 ? span : through;
            float d = dir == 0 ? through : span;
            float h = spec.Size.Z;
            spec = spec with
            {
                Direction = dir,
                Min = new NVec3(anchor.X - w * 0.5f, anchor.Y - d * 0.5f, anchor.Z),
                Max = new NVec3(anchor.X + w * 0.5f, anchor.Y + d * 0.5f, anchor.Z + h),
            };
            ShapeBuilder.Open(spec);
            Log.Info($"editor: shape builder opened ({VmapShapeBuilders.DisplayName(kind)})");
            return true;
        }

        NVec3 at = TryGetPastePoint(out NVec3 p) ? p : OverlayCenter;
        ShapeBuilder.Open(kind, at, material, EffectiveGridSnap);
        Log.Info($"editor: shape builder opened ({VmapShapeBuilders.DisplayName(kind)})");
        return true;
    }

    /// <summary>
    /// Commit the active T11/T12 Shape Builder preview into the document as one atomic undoable op.
    /// </summary>
    public bool CommitShapeBuilder()
    {
        if (_document is null || _session is null || !ShapeBuilder.IsActive)
            return false;

        List<int>? targets = ShapeBuilder.Spec.Kind == EditorShapeKind.CutOpening
            ? _session.SelectedBrushIds()
            : null;
        if (targets is { Count: 0 })
            targets = null;

        IVmapOp? op = ShapeBuilder.BuildCommitOp(_document, targets);
        if (op is null || !Commit(op))
        {
            Log.Info(ShapeBuilder.Spec.Kind == EditorShapeKind.CutOpening
                ? "editor: cut opening missed every target brush or produced invalid geometry"
                : "editor: shape builder refused invalid geometry");
            return false;
        }

        if (!LastOpDeferred)
        {
            _session.Selection.Clear();
            if (op is AddObjectsOp addOp)
            {
                foreach (int id in addOp.CreatedBrushIds)
                    _session.Selection.Add(VmapSelection.OfBrush(id));
            }
            else if (op is SetObjectsOp setOp)
            {
                foreach (VmapBrush b in setOp.Brushes)
                    _session.Selection.Add(VmapSelection.OfBrush(b.Id));
            }
        }

        string label = VmapShapeBuilders.DisplayName(ShapeBuilder.Spec.Kind);
        ShapeBuilder.Cancel();
        GeometryVersion++;
        Log.Info($"editor: placed {label}");
        return true;
    }

    /// <summary>Dismiss the active T11/T12 Shape Builder preview without modifying the document.</summary>
    public bool CancelShapeBuilder()
    {
        if (!ShapeBuilder.IsActive)
            return false;
        ShapeBuilder.Cancel();
        return true;
    }

    /// <summary>
    /// Invert the selection within whatever the current tool picks: every brush NOT selected becomes selected.
    /// The fast way to isolate one thing and act on everything else.
    /// </summary>
    public bool InvertSelection()
    {
        if (_session is null || _document is null)
            return false;

        var selected = new HashSet<int>(_session.SelectedBrushIds());
        _session.Selection.Clear();
        foreach (VmapBrush b in _document.Brushes)
        {
            if (selected.Contains(b.Id))
                continue;
            if (b.IsToolBrush && !IncludeToolBrushes)
                continue;   // invisible scaffolding the mapper cannot see is not something to select
            _session.Selection.Add(VmapSelection.OfBrush(b.Id));
        }
        _session.RecordSelectionSnapshot("Invert selection");
        UpdateHandles();
        Log.Info($"editor: {_session.Selection.Count} selected");
        return true;
    }

    /// <summary>
    /// Select every FACE using the same shader as the aimed or selected one â€” the retexturing gesture: point
    /// at one wall, take all of them, apply once.
    /// </summary>
    public bool SelectAllOfShader()
    {
        if (_session is null || _document is null)
            return false;

        string want = "";
        if (HoveredFace() is { } hit)
            want = hit.Brush.Faces[hit.FaceIndex].Material;
        else if (_session.Selection.Count > 0 && _session.Selection[0].Kind == VmapSelectionKind.Face
                 && _document.FindBrush(_session.Selection[0].BrushId) is { } b
                 && _session.Selection[0].FaceIndex < b.Faces.Count)
            want = b.Faces[_session.Selection[0].FaceIndex].Material;

        if (want.Length == 0)
        {
            Log.Info("editor: aim at a face first");
            return false;
        }

        _session.Selection.Clear();
        foreach (VmapBrush brush in _document.Brushes)
        {
            if (brush.IsToolBrush && !IncludeToolBrushes)
                continue;
            for (int f = 0; f < brush.Faces.Count; f++)
                if (string.Equals(brush.Faces[f].Material, want, StringComparison.OrdinalIgnoreCase))
                    _session.Selection.Add(VmapSelection.OfFace(brush.Id, f));
        }

        _session.RecordSelectionSnapshot($"Select faces using {EditorStatusFormatter.FormatShortMaterial(want)}");
        UpdateHandles();
        Log.Info($"editor: {_session.Selection.Count} faces using {want}");
        return true;
    }

    // =============================================================================================
    //  Patch control points (Â§11.9) â€” the mode patches exist for
    // =============================================================================================

    private readonly List<EditorHandle> _controlHandles = new();
    private int _grabbedControl = -1;
    private int _grabbedControlPatch;

    /// <summary>The control-point grab targets, for the gizmo to draw and the pick to test.</summary>
    public IReadOnlyList<EditorHandle> ControlHandles => _controlHandles;

    /// <summary>Index of the control point being dragged, or -1.</summary>
    public int GrabbedControl => _grabbedControl;

    /// <summary>
    /// Rebuild the grab target for every control point of the selected patches.
    ///
    /// Screen-scaled like the manipulator handles and for the same reason: a control point is a position with
    /// no size, so a fixed world radius is unclickable across a hall and swallows the patch up close.
    /// </summary>
    private void UpdateControlHandles()
    {
        _controlHandles.Clear();
        if (Tool != EditorTool.Patch || Mode != ToolMode.ControlPoints
            || _document is null || _camera is null || _session is null)
            return;

        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        float tanHalfFov = MathF.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f);

        foreach (int patchId in SelectedPatchIds())
        {
            if (_document.FindPatch(patchId) is not { } patch)
                continue;

            for (int i = 0; i < patch.Controls.Count; i++)
            {
                NVec3 p = patch.Controls[i];
                float size = VmapHandles.ScreenScale((p - eye).Length(), tanHalfFov, viewportFraction: 0.012f);
                _controlHandles.Add(new EditorHandle(
                    HandleKind.ScaleUniform, NVec3.One, p, p, MathF.Max(2f, size))
                { Sign = 1f });
            }
        }
    }

    /// <summary>Begin dragging the control point under the crosshair. Returns false when none is.</summary>
    private bool TryGrabControlPoint()
    {
        if (_controlHandles.Count == 0 || _camera is null)
            return false;

        (NVec3 origin, NVec3 dir) = CameraRay();
        if (!VmapHandles.TryPick(_controlHandles, origin, dir, out EditorHandle hit, out float distance))
            return false;

        // The handle list is built patch-by-patch in control order, so its index maps straight back.
        int flat = _controlHandles.FindIndex(h => h.Tip == hit.Tip);
        if (flat < 0)
            return false;

        int running = flat;
        foreach (int patchId in SelectedPatchIds())
        {
            if (_document?.FindPatch(patchId) is not { } patch)
                continue;
            if (running < patch.Controls.Count)
            {
                _grabbedControlPatch = patchId;
                _grabbedControl = running;
                break;
            }
            running -= patch.Controls.Count;
        }
        if (_grabbedControl < 0)
            return false;

        _dragSelection = VmapSelection.OfPatch(_grabbedControlPatch);
        _dragStartPoint = hit.Tip;
        _dragDistance = MathF.Max(1f, distance);
        _dragDelta = NVec3.Zero;
        _dragRaw = NVec3.Zero;
        _dragAngle = 0f;
        _dragScale = NVec3.One;
        _dragAxis = NVec3.Zero;      // free 3D: a control point has no axis of its own
        _dragSnap = default;
        _dragging = true;
        return true;
    }

    /// <summary>Commit a control-point drag.</summary>
    private bool EndControlPointDrag(NVec3 delta)
    {
        int patchId = _grabbedControlPatch;
        int index = _grabbedControl;
        _grabbedControl = -1;

        if (_session is null || index < 0 || delta == NVec3.Zero)
            return false;

        if (!Commit(new MovePatchControlOp(patchId, index, delta)))
            return false;

        GeometryVersion++;
        return true;
    }

    // =============================================================================================
    //  Shader tool (Â§11.9) â€” the Surface Inspector
    // =============================================================================================

    /// <summary>
    /// The shader clipboard: the material and alignment lifted by the eyedropper. Separate from the geometry
    /// clipboard because they are used together â€” copy a wall's shader, then paste geometry somewhere else and
    /// apply the shader to it, without either operation clobbering the other.
    /// </summary>
    public string PickedMaterial { get; private set; } = "";

    /// <summary>Alignment captured alongside <see cref="PickedMaterial"/>.</summary>
    public VmapTexProjection PickedProjection { get; private set; }

    /// <summary>Surface/content flags captured alongside the material.</summary>
    public int PickedSurfaceFlags { get; private set; }

    public int PickedContentFlags { get; private set; }

    /// <summary>True once something has been picked up.</summary>
    public bool HasPickedShader => PickedMaterial.Length > 0;

    /// <summary>The face the crosshair is over, resolved for shader work. Null when aiming at nothing.</summary>
    public (VmapBrush Brush, int FaceIndex)? HoveredFace()
    {
        if (_document is null || !Hover.Hit)
            return null;
        VmapSelection sel = Hover.Selection;
        if (sel.Kind != VmapSelectionKind.Face || sel.FaceIndex < 0)
            return null;
        if (_document.FindBrush(sel.BrushId) is not { } brush || sel.FaceIndex >= brush.Faces.Count)
            return null;
        return (brush, sel.FaceIndex);
    }

    /// <summary>Eyedropper: lift the hovered face's material, alignment and flags.</summary>
    public bool PickShaderAtCrosshair()
    {
        if (HoveredFace() is not { } hit)
            return false;

        VmapFace f = hit.Brush.Faces[hit.FaceIndex];
        PickedMaterial = f.Material;
        PickedProjection = f.Projection;
        PickedSurfaceFlags = f.SurfaceFlags;
        PickedContentFlags = f.ContentFlags;
        Log.Info($"editor: picked {PickedMaterial}");
        return true;
    }

    /// <summary>
    /// The faces a surface edit applies to: the selection when there is one, else whatever the crosshair is
    /// over. Aiming is the fast path for retexturing a wall at a time; selecting is how you do twenty at once.
    /// </summary>
    public List<(int BrushId, int FaceIndex)> ShaderTargets()
    {
        var targets = new List<(int, int)>();
        if (_session is not null)
            foreach (VmapSelection sel in _session.Selection)
                if (sel.Kind == VmapSelectionKind.Face && sel.FaceIndex >= 0)
                    targets.Add((sel.BrushId, sel.FaceIndex));

        if (targets.Count == 0 && HoveredFace() is { } hit)
            targets.Add((hit.Brush.Id, hit.FaceIndex));
        return targets;
    }

    /// <summary>Apply the picked material (and its flags) to the target faces.</summary>
    public bool ApplyShader()
    {
        if (_session is null || !HasPickedShader)
        {
            Log.Info("editor: nothing picked â€” aim at a face and pick first");
            return false;
        }

        int changed = 0;
        foreach ((int brushId, int faceIndex) in ShaderTargets())
        {
            if (Commit(new SetFaceMaterialOp(brushId, faceIndex, PickedMaterial)))
                changed++;
            Commit(new SetFaceFlagsOp(brushId, faceIndex, PickedSurfaceFlags, PickedContentFlags));
        }

        if (changed == 0)
            return false;
        GeometryVersion++;
        Log.Info($"editor: applied {PickedMaterial} to {changed} face(s)");
        return true;
    }

    /// <summary>
    /// Run one alignment operation over the target faces. Returns how many faces changed.
    ///
    /// Each face is transformed against its OWN winding and normal rather than against a shared frame: fitting
    /// a texture means fitting it to that face, and two faces of different sizes must end up with different
    /// projections even though the mapper asked once.
    /// </summary>
    public int AlignShader(Func<VmapTexProjection, VmapFace, IReadOnlyList<NVec3>, VmapTexProjection> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        if (_session is null || _document is null)
            return 0;

        int changed = 0;
        foreach ((int brushId, int faceIndex) in ShaderTargets())
        {
            if (_document.FindBrush(brushId) is not { } brush || faceIndex >= brush.Faces.Count)
                continue;

            VmapFace face = brush.Faces[faceIndex];
            NVec3[] winding = VmapWinding.BuildFaceWinding(brush, faceIndex);
            VmapTexProjection next = transform(face.Projection, face, winding);
            if (Commit(new SetFaceProjectionOp(brushId, faceIndex, next)))
                changed++;
        }

        if (changed > 0)
            GeometryVersion++;
        return changed;
    }

    /// <summary>
    /// Toggle one surface or content bit across the target faces. Returns how many changed.
    ///
    /// The FIRST target decides the new state and the rest follow it, rather than each face flipping its own
    /// bit. Flipping individually on a mixed selection scatters it further â€” half on, half off, and the
    /// mapper has to click again hoping to land somewhere consistent.
    /// </summary>
    public int ToggleFaceFlag(int bit, bool contentFlag)
    {
        if (_session is null || _document is null || bit == 0)
            return 0;

        List<(int BrushId, int FaceIndex)> targets = ShaderTargets();
        if (targets.Count == 0)
            return 0;

        if (_document.FindBrush(targets[0].BrushId) is not { } first
            || targets[0].FaceIndex >= first.Faces.Count)
            return 0;

        VmapFace lead = first.Faces[targets[0].FaceIndex];
        bool turnOn = ((contentFlag ? lead.ContentFlags : lead.SurfaceFlags) & bit) == 0;

        int changed = 0;
        foreach ((int brushId, int faceIndex) in targets)
        {
            if (_document.FindBrush(brushId) is not { } b || faceIndex >= b.Faces.Count)
                continue;

            VmapFace f = b.Faces[faceIndex];
            int surf = f.SurfaceFlags;
            int cont = f.ContentFlags;
            if (contentFlag)
                cont = turnOn ? cont | bit : cont & ~bit;
            else
                surf = turnOn ? surf | bit : surf & ~bit;

            if (Commit(new SetFaceFlagsOp(brushId, faceIndex, surf, cont)))
                changed++;
        }

        if (changed > 0)
            GeometryVersion++;
        return changed;
    }

    /// <summary>Centre of a face's winding â€” the anchor a scale or rotate turns about.</summary>
    public static NVec3 FaceCenter(IReadOnlyList<NVec3> winding)
    {
        if (winding is null || winding.Count == 0)
            return NVec3.Zero;
        NVec3 sum = NVec3.Zero;
        foreach (NVec3 v in winding)
            sum += v;
        return sum / winding.Count;
    }

    // =============================================================================================
    //  Clip tool (Â§11.9) â€” click points to place a cutting plane, Enter to cut
    // =============================================================================================

    private readonly List<NVec3> _clipPoints = new();

    /// <summary>Points clicked so far for the pending cut, for the gizmo to draw.</summary>
    public IReadOnlyList<NVec3> ClipPoints => _clipPoints;

    /// <summary>Which half a clip keeps. Cycled from the menu; Back is Radiant's default sense.</summary>
    public ClipKeep ClipKeep { get; private set; } = ClipKeep.Back;

    /// <summary>Cycle keep-back â†’ keep-front â†’ keep-both.</summary>
    public void CycleClipKeep()
    {
        ClipKeep = ClipKeep switch
        {
            ClipKeep.Back => ClipKeep.Front,
            ClipKeep.Front => ClipKeep.Both,
            _ => ClipKeep.Back,
        };
        Log.Info($"editor: clip keeps {ClipKeep}");
    }

    /// <summary>How many points the current clip mode needs before it defines a plane.</summary>
    public int ClipPointsNeeded => Mode switch
    {
        ToolMode.ThreePoint => 3,
        ToolMode.TwoPoint => 2,
        _ => 0,                     // ViewPlane needs none â€” the camera IS the plane
    };

    /// <summary>Add a clip point at the crosshair. Returns true when the point was taken.</summary>
    public bool AddClipPoint()
    {
        if (Tool != EditorTool.Clip || !TryGetPastePoint(out NVec3 p))
            return false;

        // Starting a new cut after one completed clears the old points rather than accumulating: the previous
        // plane is already applied or abandoned, and leaving its points around would silently change what the
        // next click means.
        if (_clipPoints.Count >= ClipPointsNeeded && ClipPointsNeeded > 0)
            _clipPoints.Clear();

        _clipPoints.Add(p);
        return true;
    }

    /// <summary>Discard the pending cut.</summary>
    public void ClearClipPoints() => _clipPoints.Clear();

    /// <summary>
    /// The cutting plane the current mode and points define.
    ///
    /// Two-point is the interesting one: two clicked points fix a LINE, not a plane, so the third constraint
    /// has to come from somewhere. It comes from the view direction â€” the cut runs along the line you drew and
    /// extends away from you, which is the gesture a mapper means by "slice it here" in a first-person view.
    /// </summary>
    public bool TryGetClipPlane(out VmapPlane plane)
    {
        plane = default;
        if (_camera is null)
            return false;

        NVec3 forward = Coords.ToQuake(-_camera.GlobalTransform.Basis.Z);

        switch (Mode)
        {
            case ToolMode.ViewPlane:
            {
                if (!TryGetPastePoint(out NVec3 at))
                    return false;
                plane = new VmapPlane(NVec3.Normalize(forward), NVec3.Dot(at, forward));
                return true;
            }

            case ToolMode.TwoPoint:
            {
                if (_clipPoints.Count < 2)
                    return false;
                NVec3 along = _clipPoints[1] - _clipPoints[0];
                if (along.LengthSquared() < 1e-6f)
                    return false;
                NVec3 n = NVec3.Cross(along, forward);
                if (n.LengthSquared() < 1e-6f)
                    return false;       // looking straight down the line: no plane is determined
                n = NVec3.Normalize(n);
                plane = new VmapPlane(n, NVec3.Dot(_clipPoints[0], n));
                return true;
            }

            case ToolMode.ThreePoint:
            {
                if (_clipPoints.Count < 3)
                    return false;
                if (!VmapPlane.TryFromPoints(_clipPoints[0], _clipPoints[1], _clipPoints[2], out plane))
                    return false;
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Apply the pending cut to the selection. Returns true when at least one brush was actually crossed.
    /// </summary>
    public bool ApplyClip()
    {
        if (_session is null || !TryGetClipPlane(out VmapPlane plane))
            return false;

        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count == 0)
        {
            Log.Info("editor: clip needs a selection â€” click the brushes to cut first");
            return false;
        }

        var op = new ClipSelectionOp(ids, plane, ClipKeep);
        if (!Commit(op))
        {
            Log.Info("editor: the cutting plane missed every selected brush");
            return false;
        }

        // The off-cuts join the selection when both halves are kept, so a split can be immediately dragged
        // apart without re-picking the piece that did not exist a moment ago.
        if (!LastOpDeferred)
            foreach (int id in op.CreatedBrushIds)
                _session.Selection.Add(VmapSelection.OfBrush(id));

        _clipPoints.Clear();
        GeometryVersion++;
        Log.Info($"editor: {op.Describe()}");
        return true;
    }

    // =============================================================================================
    //  Paste placement (Â§11.9) â€” the ghost follows the crosshair, a click puts it down
    // =============================================================================================

    /// <summary>
    /// Where the clipboard would land right now: the crosshair's surface hit, snapped to the grid, or a point
    /// out in front of the camera when the crosshair is aimed at nothing.
    ///
    /// Aiming at a surface rather than free-floating is what makes paste useful for the common case â€” dropping
    /// a copied light fixture onto a wall lands it ON the wall instead of somewhere near it.
    /// </summary>
    public bool TryGetPastePoint(out NVec3 point)
    {
        point = NVec3.Zero;
        if (_camera is null)
            return false;

        (NVec3 origin, NVec3 dir) = ActiveRay();

        if (_document is not null)
        {
            PickIndex.EnsureBuilt(_document, GeometryVersion, IncludeToolBrushes);
            VmapPickResult hit = VmapPicking.Pick(
                PickIndex, origin, dir, VmapSelectionKind.Brush, GrabRadius, PickRange);
            if (hit.Hit)
            {
                point = SnapPoint(hit.Point);
                return true;
            }
        }

        // Nothing under the crosshair: park it a fixed distance out so the ghost is still visible and placeable
        // in open space rather than vanishing.
        point = SnapPoint(origin + dir * PasteFallbackDistance);
        return true;
    }

    /// <summary>How far in front of the camera a paste lands when the crosshair is aimed at open space.</summary>
    private const float PasteFallbackDistance = 256f;

    private NVec3 SnapPoint(NVec3 p)
    {
        float g = EffectiveGridSnap;
        return g <= 0f ? p : VmapEdit.SnapToGrid(p, g);
    }

    /// <summary>
    /// Put the clipboard down at the crosshair. Returns true when something was placed.
    ///
    /// The paste becomes the new SELECTION, which is what lets you immediately grab a handle and nudge it â€”
    /// the alternative leaves you having to find and click the thing you just created.
    /// </summary>
    public bool PasteAtCrosshair()
    {
        if (_session is null || Clipboard.IsEmpty || !TryGetPastePoint(out NVec3 at))
            return false;

        var op = new PasteOp(Clipboard, at);
        if (!Commit(op))
        {
            Log.Info("editor: paste refused â€” the pasted geometry would be invalid here");
            return false;
        }

        GeometryVersion++;
        if (LastOpDeferred)
        {
            Log.Info($"editor: paste submitted ({Clipboard.Count} objects)");
            return true;
        }

        _session.Selection.Clear();
        foreach (int id in op.CreatedBrushIds)
            _session.Selection.Add(VmapSelection.OfBrush(id));
        foreach (int id in op.CreatedPatchIds)
            _session.Selection.Add(VmapSelection.OfPatch(id));
        _session.RecordSelectionSnapshot("Select pasted objects");

        Log.Info($"editor: pasted {op.CreatedBrushIds.Count} brushes, {op.CreatedPatchIds.Count} patches");
        return true;
    }

    /// <summary>
    /// Entity class descriptors, loaded from the game's own scripts/entities.ent. Fed by the host, because
    /// reading it needs the VFS. Null until then, and everything degrades to plain boxes rather than failing.
    /// </summary>
    public EntityDefs? Defs
    {
        get => PickIndex.Defs;
        set
        {
            PickIndex.Defs = value;
            PickIndex.Invalidate();
        }
    }

    /// <summary>Entity ids in the current selection, deduplicated.</summary>
    public List<int> SelectedEntityIds()
    {
        var ids = new List<int>();
        if (_session is null)
            return ids;
        int n = _session.Selection.Count;
        if (n <= 8)
        {
            for (int i = 0; i < n; i++)
            {
                VmapSelection s = _session.Selection[i];
                if (s.Kind == VmapSelectionKind.Entity && !ids.Contains(s.EntityId))
                    ids.Add(s.EntityId);
            }
            return ids;
        }
        var seen = new HashSet<int>(n);
        for (int i = 0; i < n; i++)
        {
            VmapSelection s = _session.Selection[i];
            if (s.Kind == VmapSelectionKind.Entity && seen.Add(s.EntityId))
                ids.Add(s.EntityId);
        }
        return ids;
    }

    /// <summary>
    /// The box a new patch is built inside: the SELECTED BRUSH's bounds when there is one, else a grid-sized
    /// box at the crosshair.
    ///
    /// Building from the selection is Radiant's own gesture and the reason it feels right â€” you rough a shape
    /// in with a brush, then replace it with a cylinder that occupies exactly the same space, so the curve
    /// meets the geometry around it without any measuring.
    /// </summary>
    public bool TryGetPatchBox(out NVec3 mins, out NVec3 maxs)
    {
        mins = NVec3.Zero;
        maxs = NVec3.Zero;
        if (_document is null)
            return false;

        List<int> ids = _session?.SelectedBrushIds() ?? new List<int>();
        bool any = false;
        foreach (int id in ids)
        {
            if (_document.FindBrush(id) is not { } b || !VmapWinding.TryGetBounds(b, out NVec3 lo, out NVec3 hi))
                continue;
            mins = any ? NVec3.Min(mins, lo) : lo;
            maxs = any ? NVec3.Max(maxs, hi) : hi;
            any = true;
        }
        if (any)
            return true;

        if (!TryGetPastePoint(out NVec3 at))
            return false;

        float half = MathF.Max(16f, GridSnapSize) * 0.5f;
        mins = at - new NVec3(half, half, half);
        maxs = at + new NVec3(half, half, half);
        return true;
    }

    /// <summary>Patch ids in the current selection, deduplicated â€” the patch counterpart of SelectedBrushIds.</summary>
    public List<int> SelectedPatchIds()
    {
        var ids = new List<int>();
        if (_session is null)
            return ids;
        int n = _session.Selection.Count;
        if (n <= 8)
        {
            for (int i = 0; i < n; i++)
            {
                VmapSelection s = _session.Selection[i];
                if (s.Kind == VmapSelectionKind.Patch && !ids.Contains(s.PatchId))
                    ids.Add(s.PatchId);
            }
            return ids;
        }
        var seen = new HashSet<int>(n);
        for (int i = 0; i < n; i++)
        {
            VmapSelection s = _session.Selection[i];
            if (s.Kind == VmapSelectionKind.Patch && seen.Add(s.PatchId))
                ids.Add(s.PatchId);
        }
        return ids;
    }

    /// <summary>Abandon an in-flight drag without applying anything.</summary>
    public void CancelDrag()
    {
        _strokeMapId = 0;
        _strokeSamples.Clear();
        _dragging = false;
        _grabbedHandle = null;
        _grabbedControl = -1;
        _draggingJumpPadId = 0;
        _dragScale = NVec3.One;
        _dragSelection = VmapSelection.None;
        _dragDelta = NVec3.Zero;
        _dragRaw = NVec3.Zero;
        _dragAngle = 0f;
        _dragAxis = NVec3.Zero;
        _dragSnap = default;
        TypedDrag.Clear();
    }

    private IVmapOp? BuildFaceOp(VmapSelection sel, NVec3 delta)
    {
        NVec3 normal = FaceNormal(sel);
        if (normal == NVec3.Zero)
            return null;
        return new MoveFaceOp(sel.BrushId, sel.FaceIndex, NVec3.Dot(delta, normal));
    }

    private NVec3 FaceNormal(VmapSelection sel)
    {
        if (_document?.FindBrush(sel.BrushId) is not { } brush)
            return NVec3.Zero;
        if (sel.FaceIndex < 0 || sel.FaceIndex >= brush.Faces.Count)
            return NVec3.Zero;
        return brush.Faces[sel.FaceIndex].Plane.Normal;
    }

    // =============================================================================================
    //  Commands issued by binds
    // =============================================================================================

    /// <summary>
    /// Cycle to the next tool. Skips tools that are not implemented yet: the context menu shows them (so the
    /// roster reads as a plan) but a keyboard cycle that can strand you in a tool which does nothing is a
    /// different thing entirely, and there would be no feedback saying why the editor stopped responding.
    /// </summary>
    public void CycleTool()
    {
        IReadOnlyList<EditorTool> all = EditorTools.All;
        int at = 0;
        for (int i = 0; i < all.Count; i++)
            if (all[i] == Tool)
            {
                at = i;
                break;
            }

        for (int step = 1; step <= all.Count; step++)
        {
            EditorTool next = all[(at + step) % all.Count];
            if (!EditorTools.IsImplemented(next))
                continue;
            SetTool(next);
            return;
        }
    }

    /// <summary>
    /// Set the tool directly, carrying the current mode across when the new tool also offers it (Brushâ†’Patch
    /// while rotating stays in Rotate) and falling back to the new tool's default when it does not.
    /// </summary>
    public void SetTool(EditorTool tool)
    {
        Tool = tool;
        Mode = EditorTools.CarryMode(tool, Mode);
        CancelDrag();
        Log.Info($"editor tool: {EditorTools.ActionLine(Tool, Mode)}");
    }

    /// <summary>Replace the active selection and record a selection undo snapshot (backlog T8/T9/T10).</summary>
    public bool SetSelection(IEnumerable<VmapSelection> items, string? label = null)
    {
        if (_session is null)
            return false;
        bool recorded = _session.SetSelection(items, label);
        UpdateHandles();
        return recorded || _session.Selection.Count > 0;
    }

    /// <summary>Clear the active selection and record a selection undo snapshot (backlog T9).</summary>
    public bool ClearSelection(string? label = null)
    {
        if (_session is null)
            return false;
        bool cleared = _session.ClearSelection(label);
        UpdateHandles();
        return cleared;
    }

    /// <summary>Refresh 3D manipulator handles after an external workspace (such as Radiant 2D views) mutates the selection.</summary>
    public void NotifySelectionChangedExternal() => UpdateHandles();

    /// <summary>Undo one selection change without modifying geometry (backlog T9, <c>editor_undo_sel</c>).</summary>
    public bool UndoSelection()
    {
        if (_session is null || !_session.UndoSelection())
            return false;
        UpdateHandles();
        Log.Info($"undo selection: {_session.SelectionRedoLabel ?? "selection"}");
        return true;
    }

    /// <summary>Redo one selection change without modifying geometry (backlog T9, <c>editor_redo_sel</c>).</summary>
    public bool RedoSelection()
    {
        if (_session is null || !_session.RedoSelection())
            return false;
        UpdateHandles();
        Log.Info($"redo selection: {_session.SelectionUndoLabel ?? "selection"}");
        return true;
    }

    /// <summary>Undo one step (integrating selection history when <see cref="SelectionUndoEnabled"/> is on).</summary>
    public bool Undo() => Undo(out _);

    /// <summary>Undo one step and report whether it reverted a document edit or a selection change.</summary>
    public bool Undo(out VmapUndoStepKind kind)
    {
        kind = VmapUndoStepKind.None;
        if (_session is null)
            return false;

        if (UndoSubmit is { } submitUndo)
        {
            if (SelectionUndoEnabled && _session.CanUndoSelection)
            {
                if (_session.UndoSelection())
                {
                    kind = VmapUndoStepKind.Selection;
                    UpdateHandles();
                    Log.Info($"undo selection: {_session.SelectionRedoLabel ?? "selection"}");
                    return true;
                }
            }
            if (!submitUndo())
                return false;
            kind = VmapUndoStepKind.Edit;
            return true;
        }

        if (SelectionUndoEnabled)
        {
            if (!_session.UndoWithSelection(out kind))
                return false;
            if (kind == VmapUndoStepKind.Edit)
            {
                if (_session.LastTransitionTouchedBrushes)
                    GeometryVersion++;
                Log.Info($"undo: {_session.RedoLabel ?? "step"}");
            }
            else
            {
                UpdateHandles();
                Log.Info($"undo selection: {_session.SelectionRedoLabel ?? "selection"}");
            }
            return true;
        }

        if (!_session.Undo())
            return false;
        kind = VmapUndoStepKind.Edit;
        if (_session.LastTransitionTouchedBrushes)
            GeometryVersion++;
        Log.Info($"undo: {_session.RedoLabel ?? "step"}");
        return true;
    }

    /// <summary>Redo one step (integrating selection history when <see cref="SelectionUndoEnabled"/> is on).</summary>
    public bool Redo() => Redo(out _);

    /// <summary>Redo one step and report whether it re-applied a document edit or a selection change.</summary>
    public bool Redo(out VmapUndoStepKind kind)
    {
        kind = VmapUndoStepKind.None;
        if (_session is null)
            return false;

        if (RedoSubmit is { } submitRedo)
        {
            if (SelectionUndoEnabled && _session.CanRedoSelection)
            {
                if (_session.RedoSelection())
                {
                    kind = VmapUndoStepKind.Selection;
                    UpdateHandles();
                    Log.Info($"redo selection: {_session.SelectionUndoLabel ?? "selection"}");
                    return true;
                }
            }
            if (!submitRedo())
                return false;
            kind = VmapUndoStepKind.Edit;
            return true;
        }

        if (SelectionUndoEnabled)
        {
            if (!_session.RedoWithSelection(out kind))
                return false;
            if (kind == VmapUndoStepKind.Edit)
            {
                if (_session.LastTransitionTouchedBrushes)
                    GeometryVersion++;
                Log.Info($"redo: {_session.UndoLabel ?? "step"}");
            }
            else
            {
                UpdateHandles();
                Log.Info($"redo selection: {_session.SelectionUndoLabel ?? "selection"}");
            }
            return true;
        }

        if (!_session.Redo())
            return false;
        kind = VmapUndoStepKind.Edit;
        if (_session.LastTransitionTouchedBrushes)
            GeometryVersion++;
        Log.Info($"redo: {_session.UndoLabel ?? "step"}");
        return true;
    }

    /// <summary>Delete the selected brushes.</summary>
    public bool DeleteSelection()
    {
        if (_session is null)
            return false;

        List<int> entityIds = SelectedEntityIds();
        List<int> ids = _session.SelectedBrushIds();
        List<int> patchIds = SelectedPatchIds();
        if (ids.Count == 0 && entityIds.Count == 0 && patchIds.Count == 0)
            return false;

        bool any = false;

        // Entities first. Deleting a brush entity takes its geometry with it, so doing brushes first would
        // leave the entity op with nothing to find and the ownership links already half-unhooked.
        if (entityIds.Count > 0 && Commit(new DeleteEntitiesOp(entityIds, _document)))
            any = true;

        // Re-read: an entity delete may have removed brushes that were also selected directly.
        List<int> remaining = ids.FindAll(id => _document?.FindBrush(id) is not null);
        if (remaining.Count > 0 && Commit(new DeleteBrushesOp(remaining)))
            any = true;

        // Patches are a separate id space and a separate list, so neither op above can reach them.
        List<int> remainingPatches = patchIds.FindAll(id => _document?.FindPatch(id) is not null);
        if (remainingPatches.Count > 0 && Commit(new DeletePatchesOp(remainingPatches)))
            any = true;

        if (!any)
            return false;

        _session.ClearSelection("Clear deleted selection");
        GeometryVersion++;
        return true;
    }

    // =============================================================================================
    //  Hide / isolate / region (backlog F9) — narrowing what you are working on
    // =============================================================================================

    /// <summary>Hide everything selected. The selection is cleared: you cannot act on what you cannot see.</summary>
    public bool HideSelection()
    {
        if (_session is null)
            return false;

        List<int> brushes = _session.SelectedBrushIds();
        List<int> patches = SelectedPatchIds();
        List<int> entities = SelectedEntityIds();
        if (brushes.Count == 0 && patches.Count == 0 && entities.Count == 0)
        {
            Log.Info("editor: select something to hide");
            return false;
        }

        foreach (int id in brushes)
            Visibility.HiddenBrushIds.Add(id);
        foreach (int id in patches)
            Visibility.HiddenPatchIds.Add(id);
        foreach (int id in entities)
            Visibility.HiddenEntityIds.Add(id);

        _session.ClearSelection("Clear hidden selection");
        RefreshVisibility();
        Log.Info($"editor: {Visibility.ExplicitHiddenCount} object(s) hidden (editor_hide show brings them back)");
        return true;
    }

    /// <summary>
    /// Hide everything NOT selected — the isolate gesture, and the one that pays on a 2666-brush map: it is
    /// how you work on one room without the rest of the level in the way.
    /// </summary>
    public bool IsolateSelection()
    {
        if (_session is null || _document is null)
            return false;

        var keepBrushes = new HashSet<int>(_session.SelectedBrushIds());
        var keepPatches = new HashSet<int>(SelectedPatchIds());
        var keepEntities = new HashSet<int>(SelectedEntityIds());

        // A selected brush entity keeps the geometry it owns, or isolating a door would hide the door.
        foreach (int id in SelectedEntityIds())
        {
            if (_document.FindEntity(id) is not { } e)
                continue;
            foreach (int b in e.BrushIds)
                keepBrushes.Add(b);
            foreach (int pid in e.PatchIds)
                keepPatches.Add(pid);
        }

        if (keepBrushes.Count == 0 && keepPatches.Count == 0 && keepEntities.Count == 0)
        {
            Log.Info("editor: select what to isolate");
            return false;
        }

        foreach (VmapBrush b in _document.Brushes)
            if (!keepBrushes.Contains(b.Id))
                Visibility.HiddenBrushIds.Add(b.Id);
        foreach (VmapPatch p in _document.Patches)
            if (!keepPatches.Contains(p.Id))
                Visibility.HiddenPatchIds.Add(p.Id);
        foreach (VmapEntity e in _document.Entities)
            if (!e.IsBrushEntity && !keepEntities.Contains(e.Id))
                Visibility.HiddenEntityIds.Add(e.Id);

        RefreshVisibility();
        Log.Info($"editor: isolated — {Visibility.ExplicitHiddenCount} object(s) hidden");
        return true;
    }

    /// <summary>Show everything hidden one at a time. Groups and the gametype filter are left alone.</summary>
    public bool ShowAllHidden()
    {
        if (Visibility.ExplicitHiddenCount == 0)
        {
            Log.Info("editor: nothing is hidden");
            return false;
        }

        int was = Visibility.ExplicitHiddenCount;
        Visibility.ShowAllHidden();
        RefreshVisibility();
        Log.Info($"editor: {was} object(s) shown");
        return true;
    }

    /// <summary>
    /// Narrow the view to the selection's bounds (backlog F9). Anything TOUCHING the box stays visible, which
    /// is Radiant's rule and the one that keeps the walls of the room you regioned.
    /// </summary>
    public bool SetRegionToSelection()
    {
        if (_session is null || _document is null)
            return false;

        if (!VmapEdit.TryGetSelectionBounds(
                _document, _session.SelectedBrushIds(), SelectedPatchIds(), SelectedEntityIds(), Defs,
                out NVec3 mins, out NVec3 maxs))
        {
            Log.Info("editor: select the area to region");
            return false;
        }

        // A little slack, so the brushes that define the region are themselves inside it.
        var pad = new NVec3(1f, 1f, 1f);
        Visibility.SetRegion(mins - pad, maxs + pad);
        RefreshVisibility();
        Log.Info($"editor: region ON ({maxs.X - mins.X:0}x{maxs.Y - mins.Y:0}x{maxs.Z - mins.Z:0}u)"
                 + " — editor_region off shows the whole map again");
        return true;
    }

    /// <summary>Drop the region and show the whole map again.</summary>
    public bool ClearRegion()
    {
        if (!Visibility.HasRegion)
        {
            Log.Info("editor: no region is set");
            return false;
        }
        Visibility.ClearRegion();
        RefreshVisibility();
        Log.Info("editor: region off");
        return true;
    }

    /// <summary>
    /// Everything a visibility change has to do: invalidate the pick cache and make the world rebuild.
    ///
    /// Not a GeometryVersion bump — the geometry did not change, and pretending it did would re-run the
    /// lighting bake every time a mapper hid a brush. The world rebuild keys on the visibility version
    /// separately for exactly that reason.
    /// </summary>
    private void RefreshVisibility()
    {
        Visibility.Bump();
        PickIndex.Invalidate();
    }

    // =============================================================================================
    //  Groups (backlog F8)
    // =============================================================================================

    /// <summary>Put the selection in a named group, creating or replacing it.</summary>
    public bool GroupSelection(string name)
    {
        if (_session is null || _document is null || string.IsNullOrWhiteSpace(name))
            return false;

        List<int> brushes = _session.SelectedBrushIds();
        List<int> patches = SelectedPatchIds();
        List<int> entities = SelectedEntityIds();
        if (brushes.Count == 0 && patches.Count == 0 && entities.Count == 0)
        {
            Log.Info("editor: select the objects to group");
            return false;
        }

        // Re-using an existing group by NAME is what makes "group these too" work; a second group with the
        // same name would be indistinguishable in every list the mapper reads.
        int existing = _document.FindGroup(name)?.Id ?? 0;
        var op = new SetGroupOp(name, hidden: false, brushes, patches, entities, _document, existing);
        if (!Commit(op))
        {
            Log.Info($"editor: could not group as '{name}'");
            return false;
        }

        GeometryVersion++;
        Log.Info($"editor: '{name}' now has {brushes.Count + patches.Count + entities.Count} object(s)");
        return true;
    }

    /// <summary>Take the selection out of whatever groups it is in.</summary>
    public bool UngroupSelection()
    {
        if (_session is null || _document is null)
            return false;

        var ids = new List<int>();
        void Note(int groupId)
        {
            if (groupId != 0 && !ids.Contains(groupId))
                ids.Add(groupId);
        }

        foreach (int id in _session.SelectedBrushIds())
            Note(_document.FindBrush(id)?.GroupId ?? 0);
        foreach (int id in SelectedPatchIds())
            Note(_document.FindPatch(id)?.GroupId ?? 0);
        foreach (int id in SelectedEntityIds())
            Note(_document.FindEntity(id)?.GroupId ?? 0);

        if (ids.Count == 0)
        {
            Log.Info("editor: nothing selected is in a group");
            return false;
        }

        bool any = false;
        foreach (int groupId in ids)
        {
            VmapGroup? g = _document.FindGroup(groupId);
            if (g is null)
                continue;
            // An empty member list IS the dissolve: one op, no second verb for two peers to disagree about.
            any |= Commit(new SetGroupOp(g.Name, g.Hidden, Array.Empty<int>(), Array.Empty<int>(),
                Array.Empty<int>(), _document, groupId));
        }

        if (!any)
            return false;
        GeometryVersion++;
        Log.Info($"editor: dissolved {ids.Count} group(s)");
        return true;
    }

    /// <summary>Show or hide a named group. The flag is DOCUMENT state, so it saves and it replicates.</summary>
    public bool SetGroupHidden(string name, bool hidden)
    {
        if (_session is null || _document is null)
            return false;
        if (_document.FindGroup(name) is not { } g)
        {
            Log.Info($"editor: no group called '{name}'");
            return false;
        }

        var brushes = new List<int>();
        var patches = new List<int>();
        var entities = new List<int>();
        foreach (VmapBrush b in _document.Brushes)
            if (b.GroupId == g.Id)
                brushes.Add(b.Id);
        foreach (VmapPatch p in _document.Patches)
            if (p.GroupId == g.Id)
                patches.Add(p.Id);
        foreach (VmapEntity e in _document.Entities)
            if (e.GroupId == g.Id)
                entities.Add(e.Id);

        if (!Commit(new SetGroupOp(g.Name, hidden, brushes, patches, entities, _document, g.Id)))
            return false;

        SyncHiddenGroups();
        GeometryVersion++;
        Log.Info($"editor: '{g.Name}' {(hidden ? "hidden" : "shown")}");
        return true;
    }

    /// <summary>
    /// Mirror every group's persisted Hidden flag into the view filter.
    ///
    /// Two representations because they are two different things: the flag is the map's, the filter is this
    /// mapper's view. Copying one into the other at the few points that change it is cheaper than making
    /// every visibility query walk the group list.
    /// </summary>
    public void SyncHiddenGroups()
    {
        if (_document is null)
            return;

        Visibility.HiddenGroups.Clear();
        foreach (VmapGroup g in _document.Groups)
            if (g.Hidden)
                Visibility.HiddenGroups.Add(g.Id);
        RefreshVisibility();
    }

    /// <summary>
    /// Expand a selection to the whole group its target belongs to (backlog F8). That is what a group IS from
    /// the mapper's side: clicking one brush of a light fixture takes the fixture.
    /// </summary>
    private void SelectWithGroup(VmapSelection sel, bool addToSelection)
    {
        if (_session is null)
            return;

        int groupId = GroupOf(sel);
        if (groupId == 0 || _document is null || !GroupSelectEnabled)
        {
            if (addToSelection)
                _session.ToggleSelect(sel);
            else
                _session.Select(sel);
            return;
        }

        if (!addToSelection)
            _session.Selection.Clear();

        foreach (VmapBrush b in _document.Brushes)
            if (b.GroupId == groupId)
                _session.Selection.Add(VmapSelection.OfBrush(b.Id));
        foreach (VmapPatch p in _document.Patches)
            if (p.GroupId == groupId)
                _session.Selection.Add(VmapSelection.OfPatch(p.Id));
        foreach (VmapEntity e in _document.Entities)
            if (e.GroupId == groupId)
                _session.Selection.Add(VmapSelection.OfEntity(e.Id));
        _session.RecordSelectionSnapshot("Select group");
    }

    private int GroupOf(VmapSelection sel) => sel.Kind switch
    {
        VmapSelectionKind.Brush or VmapSelectionKind.Face or VmapSelectionKind.Edge
            or VmapSelectionKind.Vertex => _document?.FindBrush(sel.BrushId)?.GroupId ?? 0,
        VmapSelectionKind.Patch => _document?.FindPatch(sel.PatchId)?.GroupId ?? 0,
        VmapSelectionKind.Entity => _document?.FindEntity(sel.EntityId)?.GroupId ?? 0,
        _ => 0,
    };

    /// <summary>
    /// Turn the selected geometry into a brush entity of <paramref name="className"/> (backlog F4).
    ///
    /// The gesture every dynamic element of a Xonotic map needs and the editor had no way to perform: a door,
    /// a platform, a trigger volume and a team-only wall are all brushes assigned to an entity, and until now
    /// the editor could author only static geometry and point entities.
    /// </summary>
    public bool AssignSelectionToEntity(string className)
    {
        if (_session is null || _document is null || string.IsNullOrWhiteSpace(className))
            return false;

        List<int> brushIds = _session.SelectedBrushIds();
        List<int> patchIds = SelectedPatchIds();
        if (brushIds.Count == 0 && patchIds.Count == 0)
        {
            Log.Info("editor: select the geometry to assign first");
            return false;
        }

        var op = new CreateBrushEntityOp(className, brushIds, patchIds);
        if (!Commit(op))
        {
            Log.Info($"editor: could not make a {className} out of that selection");
            return false;
        }

        // Select the entity itself, so its keys are immediately editable. Skipped on a guest, where nothing
        // exists until the server's echo lands and there is no id yet.
        if (!LastOpDeferred)
        {
            _session.SetSelection(new[] { VmapSelection.OfEntity(op.CreatedEntityId) }, $"Select {className}");
        }

        GeometryVersion++;
        Log.Info($"editor: {brushIds.Count + patchIds.Count} object(s) are now a {className}"
                 + " — it still RENDERS statically; its collision moves in playtest");
        return true;
    }

    /// <summary>
    /// Return the selected brush entities' geometry to worldspawn and delete the entities (backlog F4).
    ///
    /// Resolves owner-from-geometry as well as reading the entity selection, because a brush entity is not
    /// pickable directly — the mapper may well have a door's brush selected rather than the door.
    /// </summary>
    public bool DissolveSelectedBrushEntities()
    {
        if (_session is null || _document is null)
            return false;

        List<int> ids = SelectedEntityIds();
        void Owner(VmapEntity? e)
        {
            if (e is not null && e.IsBrushEntity && !ids.Contains(e.Id))
                ids.Add(e.Id);
        }

        foreach (int b in _session.SelectedBrushIds())
            Owner(_document.OwnerOfBrush(b));
        foreach (int p in SelectedPatchIds())
            Owner(_document.OwnerOfPatch(p));

        if (ids.Count == 0)
        {
            Log.Info("editor: select a brush entity (or its geometry) to dissolve");
            return false;
        }

        if (!Commit(new DissolveBrushEntityOp(ids, _document)))
        {
            Log.Info("editor: nothing in the selection is a brush entity");
            return false;
        }

        _session.ClearSelection("Clear dissolved entity");
        GeometryVersion++;
        Log.Info($"editor: dissolved {ids.Count} brush entit{(ids.Count == 1 ? "y" : "ies")}"
                 + " — the geometry stays, as worldspawn");
        return true;
    }

    /// <summary>
    /// Rotate the selection about the vertical axis through its own centre, by the angle step. Bound to a key
    /// rather than a drag for now: a rotation ring gizmo needs the cursor, which the 3D view does not own.
    /// </summary>
    public bool RotateSelection(float degrees)
    {
        if (_session is null)
            return false;
        List<int> ids = _session.SelectedBrushIds();
        if (ids.Count == 0 || !VmapEdit.TryGetSelectionCenter(_document!, ids, out NVec3 center))
            return false;
        if (!Commit(new RotateBrushesOp(ids, center, new NVec3(0f, 0f, 1f), degrees, TextureLock)))
            return false;
        GeometryVersion++;
        return true;
    }

    /// <summary>Save the session back to its package.</summary>
    public bool Save(string path)
    {
        if (_session is null)
            return false;
        _session.Save(path);
        Log.Info($"editor: saved {path}");
        return true;
    }

    // =============================================================================================
    //  Cvar reads
    // =============================================================================================

    /// <summary>
    /// Spacing of the DRAWN grid. A reference, not a constraint — nothing snaps to this (backlog T3).
    /// </summary>
    public float GridSize => Cvar(EditorGrid.CvarSize, 64f);

    /// <summary>
    /// Spacing of the ALIGNMENT grid: what an edit actually quantizes to.
    ///
    /// Separate from the drawn size because the two are read for opposite reasons. You coarsen what is drawn
    /// until the lines stop being noise in a big room; coarsening what you snap to, to get that, quietly
    /// starts rounding the work. Sharing one value made every mapper trade one against the other.
    /// </summary>
    public float GridSnapSize => Cvar(EditorGrid.CvarSnapSize, 16f);

    private float GrabRadius => Cvar(CvarGrabRadius, 12f);

    private float SnapRadius => Cvar(CvarSnapEnabled, 1f) != 0f ? Cvar(CvarSnapRadius, 16f) : 0f;

    /// <summary>Blend-map resolution for the next painted face, in world units per texel.</summary>
    public float BlendTexelSize => Math.Clamp(Cvar(CvarBlendTexel, 4f), 0.5f, 64f);

    /// <summary>Paint brush radius as a fraction of the face.</summary>
    public float PaintRadius => Math.Clamp(Cvar(CvarPaintRadius, 0.15f), 0.01f, 2f);

    /// <summary>Paint strength, 0-1.</summary>
    public float PaintStrength => Math.Clamp(Cvar(CvarPaintStrength, 0.6f), 0.01f, 1f);

    /// <summary>Paint hardness, 0-1.</summary>
    public float PaintHardness => Math.Clamp(Cvar(CvarPaintHardness, 0.35f), 0f, 1f);

    /// <summary>Which weight channel a stroke paints, 0-3.</summary>
    public int PaintChannel => (int)Math.Clamp(Cvar(CvarPaintChannel, 0f), 0f, 3f);

    /// <summary>Whether clicking one member of a group takes the whole group.</summary>
    public bool GroupSelectEnabled => Cvar(CvarGroupSelect, 1f) != 0f;

    /// <summary>Whether selection changes participate in integrated Ctrl+Z Undo/Redo (backlog T9).</summary>
    public bool SelectionUndoEnabled => Cvar(CvarSelectionUndo, 1f) != 0f;

    /// <summary>True when geometry snapping is enabled (shown in the HUD).</summary>
    public bool SnapEnabled => Cvar(CvarSnapEnabled, 1f) != 0f;

    /// <summary>Geometry-snap radius currently in force (shown in the HUD).</summary>
    public float SnapRadiusDisplay => Cvar(CvarSnapRadius, 16f);

    /// <summary>
    /// Whether q3map2 TOOL brushes take part in picking. Off by default: hint/skip/clip/trigger/caulk brushes
    /// are compiler and gameplay scaffolding, not level architecture, and on a real map they vastly outnumber
    /// the visible geometry and sit in front of it â€” so with them pickable, the crosshair mostly grabs invisible
    /// volumes instead of the wall behind them.
    /// </summary>
    public bool IncludeToolBrushes => Cvar(CvarShowToolBrushes, 0f) != 0f;

    /// <summary>True when the vertices overlay is on.</summary>
    public bool ShowVertices => Cvar(CvarShowVertices, 0f) != 0f;

    /// <summary>True when the collision overlay is on.</summary>
    public bool ShowCollision => Cvar(CvarShowCollision, 0f) != 0f;

    /// <summary>True when directed entity links overlay is enabled (backlog T15).</summary>
    public bool ShowEntityLinks => Cvar(CvarEntityLinks, 1f) != 0f;

    /// <summary>True when jump-pad ballistic trajectory arcs are enabled (backlog T15).</summary>
    public bool ShowJumpPadArcs => Cvar(CvarJumpPadArcs, 1f) != 0f;

    /// <summary>
    /// How far the overlays reach. Ranged rather than whole-map on purpose: stormkeep has 5400 brushes and
    /// drawing a marker at every corner of every one of them is both unreadable and a per-frame line budget
    /// nothing else in the editor comes close to.
    /// </summary>
    public float OverlayRange => MathF.Max(64f, Cvar(CvarOverlayRange, 1024f));

    /// <summary>Where the overlays are centred: the eye, or the ortho view when it owns the screen.</summary>
    public NVec3 OverlayCenter
        => OrthoActive ? OrthoRayOrigin
            : _camera is not null ? Coords.ToQuake(_camera.GlobalTransform.Origin) : NVec3.Zero;

    /// <summary>Whether the world build removes faces buried inside other solids.</summary>
    public bool CullOccludedFaces => Cvar(CvarCullOccluded, 1f) != 0f;

    /// <summary>
    /// The taste multiplier on every light's derived range. Read here so the light tool's range rings are
    /// drawn from the same number the rig builds the omni with.
    /// </summary>
    public float LightRangeScale => Cvar(EditorLighting.CvarRangeScale, 1f);

    /// <summary>
    /// Whether entity boxes behind solid geometry are hidden (backlog T1). Read ONCE per frame into
    /// <see cref="IsEntityVisible"/>'s gate rather than per entity: the gizmo asks the question hundreds of
    /// times a frame and a cvar read is a dictionary lookup and a parse.
    /// </summary>
    public bool EntityOcclusion => Cvar(CvarEntityOcclusion, 1f) != 0f;

    /// <summary>
    /// Whether a geometry move carries its texture along (backlog F7). Read at the moment the op is BUILT and
    /// baked into it, never at apply time: the op replicates, and a peer that consulted its own setting would
    /// build a differently-textured map from the same edit.
    /// </summary>
    public bool TextureLock => Cvar(CvarTextureLock, 1f) != 0f;

    private static float Cvar(string name, float fallback)
    {
        if (Menu.MenuState.Cvars is not { } cvars)
            return fallback;
        string s = cvars.GetString(name);
        return string.IsNullOrEmpty(s) ? fallback : cvars.GetFloat(name);
    }
}
