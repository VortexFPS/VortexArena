using System.Globalization;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Phase 1 QoL tools T13–T16 on <see cref="EditorController"/>:
/// Repeat &amp; Arrange (T13), Smarter Selecting &amp; Kind Filters (T14), Jump-Pad Target Re-Aim &amp; Drag (T15),
/// Texture Stamp Copy/Paste, Align to Edge, Fit, and Hide Unseen Faces (T16), plus console command bindings.
/// </summary>
public sealed partial class EditorController
{
    // =============================================================================================
    //  T15 — Jump-pad landing target handle & drag
    // =============================================================================================

    private EditorHandle? _jumpPadTargetHandle;
    private int _jumpPadTargetPadId;
    private bool _hoverJumpPadTarget;
    private int _draggingJumpPadId;
    private NVec3 _draggingJumpPadStartPos;
    private VmapDocument? _cachedPadArcDoc;
    private int _cachedPadArcGeomVer = -1;
    private int _cachedPadArcEntityId;
    private NVec3 _cachedPadTargetPos;

    /// <summary>Grabbable landing-target handle for the currently selected jump pad, if any (backlog T15).</summary>
    public EditorHandle? JumpPadTargetHandle => _jumpPadTargetHandle;

    /// <summary>True when the crosshair is hovering the selected jump pad's landing ring.</summary>
    public bool HoverJumpPadTarget => _hoverJumpPadTarget;

    /// <summary>True while actively dragging a jump pad's landing target to re-aim it.</summary>
    public bool IsDraggingJumpPadTarget => _dragging && _draggingJumpPadId != 0;

    /// <summary>Entity id of the jump pad currently being re-aimed, or 0.</summary>
    public int DraggingJumpPadId => _draggingJumpPadId;

    /// <summary>Live preview landing position while dragging a jump pad's target ring.</summary>
    public NVec3 DraggingJumpPadPreviewPos => _draggingJumpPadStartPos + _dragDelta;

    private void UpdateJumpPadTargetHandle()
    {
        _jumpPadTargetHandle = null;
        _jumpPadTargetPadId = 0;
        _hoverJumpPadTarget = false;

        if (!ShowJumpPadArcs || _document is null || _session is null || _camera is null)
            return;

        if (!TryResolveSelectedJumpPad(out VmapEntity pad))
            return;

        if (!ReferenceEquals(_cachedPadArcDoc, _document)
            || _cachedPadArcGeomVer != GeometryVersion
            || _cachedPadArcEntityId != pad.Id)
        {
            JumpPadArc? arc = VmapEntityLinks.ComputeJumpPadArc(_document, pad);
            _cachedPadTargetPos = arc is not null
                ? arc.TargetPos
                : VmapEntityLinks.GetEntityPosition(_document, pad) + new NVec3(0f, 0f, 128f);
            _cachedPadArcDoc = _document;
            _cachedPadArcGeomVer = GeometryVersion;
            _cachedPadArcEntityId = pad.Id;
        }
        NVec3 targetPos = _cachedPadTargetPos;

        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        float tanHalfFov = MathF.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f);
        float radius = MathF.Max(14f, VmapHandles.ScreenScale((targetPos - eye).Length(), tanHalfFov, viewportFraction: 0.025f));

        var handle = new EditorHandle(HandleKind.ScaleUniform, NVec3.UnitZ, targetPos, targetPos, radius) { Sign = 1f };
        _jumpPadTargetHandle = handle;
        _jumpPadTargetPadId = pad.Id;

        if (_dragging)
        {
            _hoverJumpPadTarget = _draggingJumpPadId == pad.Id;
            return;
        }

        (NVec3 rayOrigin, NVec3 rayDir) = CameraRay();
        _hoverJumpPadTarget = VmapHandles.TryPick(new[] { handle }, rayOrigin, rayDir, out _, out _);
    }

    private bool TryGrabJumpPadTargetHandle()
    {
        if (_jumpPadTargetHandle is not { } handle || _jumpPadTargetPadId == 0 || !_hoverJumpPadTarget || _camera is null)
            return false;

        NVec3 eye = Coords.ToQuake(_camera.GlobalTransform.Origin);
        _draggingJumpPadId = _jumpPadTargetPadId;
        _draggingJumpPadStartPos = handle.Tip;
        _dragSelection = VmapSelection.OfEntity(_jumpPadTargetPadId);
        _dragStartPoint = handle.Tip;
        _dragDistance = MathF.Max(1f, (handle.Tip - eye).Length());
        _dragDelta = NVec3.Zero;
        _dragRaw = NVec3.Zero;
        _dragAngle = 0f;
        _dragScale = NVec3.One;
        _dragAxis = NVec3.Zero;
        _dragSnap = default;
        TypedDrag.Clear();
        _dragging = true;
        return true;
    }

    private bool EndJumpPadTargetDrag(int padId, NVec3 delta)
    {
        if (_document is null || _session is null || delta == NVec3.Zero)
            return false;

        NVec3 newPos = _draggingJumpPadStartPos + delta;
        return ReaimJumpPad(padId, newPos);
    }

    private bool TryResolveSelectedJumpPad(out VmapEntity pad)
    {
        pad = null!;
        if (_document is null || _session is null || _session.Selection.Count == 0)
            return false;

        foreach (int entityId in SelectedEntityIds())
        {
            if (_document.FindEntity(entityId) is { } e && VmapEntityLinks.IsJumpPad(e))
            {
                pad = e;
                return true;
            }
        }

        // Jump pads are usually brush entities (trigger_push), so clicking one in Brush/Select tool selects its brush.
        foreach (int brushId in _session.SelectedBrushIds())
        {
            if (_document.OwnerOfBrush(brushId) is { } owner && VmapEntityLinks.IsJumpPad(owner))
            {
                pad = owner;
                return true;
            }
        }

        return false;
    }

    /// <summary>Re-aim the currently selected jump pad (or jump-pad brush) toward <paramref name="newLandingPos"/>.</summary>
    public bool ReaimSelectedJumpPad(NVec3 newLandingPos)
    {
        if (!TryResolveSelectedJumpPad(out VmapEntity pad))
        {
            Log.Info("editor: select a trigger_push jump pad first");
            return false;
        }
        return ReaimJumpPad(pad.Id, newLandingPos);
    }

    /// <summary>Re-aim jump pad <paramref name="padEntityId"/> toward <paramref name="newLandingPos"/> in one undoable op.</summary>
    public bool ReaimJumpPad(int padEntityId, NVec3 newLandingPos)
    {
        if (_document is null || _session is null)
            return false;

        SetObjectsOp? op = VmapEntityLinks.BuildReaimJumpPadOp(_document, padEntityId, newLandingPos);
        if (op is null || !Commit(op))
            return false;

        Visibility.SyncDocumentKinds(_document);
        GeometryVersion++;
        Log.Info($"editor: re-aimed jump pad #{padEntityId} to ({newLandingPos.X:0.#} {newLandingPos.Y:0.#} {newLandingPos.Z:0.#})");
        return true;
    }

    // =============================================================================================
    //  T13 — Repeat & Arrange
    // =============================================================================================

    public bool ArraySelection(int countX, int countY, int countZ, NVec3 spacing)
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select something to array");
            return false;
        }

        AddObjectsOp? op = VmapArrangeOps.BuildArrayOp(
            _document, _session.Selection, countX, countY, countZ, spacing, TextureLock);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: array refused (check counts >= 1 with total > 1)");
            return false;
        }

        Visibility.SyncDocumentKinds(_document);
        GeometryVersion++;
        int created = op.CreatedBrushIds.Count + op.CreatedPatchIds.Count + op.CreatedEntityIds.Count;
        Log.Info($"editor: arrayed selection ({countX}x{countY}x{countZ}, created {created} object(s))");
        return true;
    }

    public bool MirrorSelection(int axis)
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select something to mirror");
            return false;
        }

        SetObjectsOp? op = VmapArrangeOps.BuildMirrorOp(_document, _session.Selection, axis, TextureLock, Defs);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: mirror refused");
            return false;
        }

        GeometryVersion++;
        Log.Info($"editor: {op.Describe()}");
        return true;
    }

    public bool TurnSelection90(int axis, bool clockwise = true)
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select something to turn");
            return false;
        }

        SetObjectsOp? op = VmapArrangeOps.BuildTurn90Op(_document, _session.Selection, axis, clockwise, TextureLock, Defs);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: turn90 refused");
            return false;
        }

        GeometryVersion++;
        Log.Info($"editor: {op.Describe()}");
        return true;
    }

    public bool DropSelectionToFloor()
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select something to drop to floor");
            return false;
        }

        SetObjectsOp? op = VmapArrangeOps.BuildDropToFloorOp(_document, _session.Selection, TextureLock, Defs);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: no floor surface found below selection (or already resting on floor)");
            return false;
        }

        GeometryVersion++;
        Log.Info("editor: dropped selection to floor");
        return true;
    }

    public bool AlignSelection(int axis, AlignMode mode)
    {
        if (_document is null || _session is null || _session.Selection.Count < 2)
        {
            Log.Info("editor: select at least 2 objects to align");
            return false;
        }

        SetObjectsOp? op = VmapArrangeOps.BuildAlignOp(_document, _session.Selection, axis, mode, TextureLock, Defs);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: selection already aligned");
            return false;
        }

        GeometryVersion++;
        Log.Info($"editor: {op.Describe()}");
        return true;
    }

    public bool DistributeSelection(int axis)
    {
        if (_document is null || _session is null || _session.Selection.Count < 3)
        {
            Log.Info("editor: select at least 3 objects to distribute");
            return false;
        }

        SetObjectsOp? op = VmapArrangeOps.BuildDistributeOp(_document, _session.Selection, axis, TextureLock, Defs);
        if (op is null || !Commit(op))
        {
            Log.Info("editor: selection already evenly distributed");
            return false;
        }

        GeometryVersion++;
        Log.Info($"editor: {op.Describe()}");
        return true;
    }

    // =============================================================================================
    //  T14 — Smarter Selecting & Kind Filters
    // =============================================================================================

    public bool SelectTouching()
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select something first to query touching objects");
            return false;
        }

        Visibility.SyncDocumentKinds(_document);
        List<VmapSelection> found = VmapSelectionQueries.SelectTouching(_document, _session.Selection, Visibility, Defs);
        _session.Selection.Clear();
        _session.Selection.AddRange(found);
        UpdateHandles();
        Log.Info($"editor: selected {found.Count} touching object(s)");
        return found.Count > 0;
    }

    public bool SelectInside()
    {
        if (_document is null || _session is null || _session.Selection.Count == 0)
        {
            Log.Info("editor: select a bounding volume first");
            return false;
        }

        Visibility.SyncDocumentKinds(_document);
        List<VmapSelection> found = VmapSelectionQueries.SelectInside(_document, _session.Selection, Visibility, Defs);
        _session.Selection.Clear();
        _session.Selection.AddRange(found);
        UpdateHandles();
        Log.Info($"editor: selected {found.Count} object(s) inside bounds");
        return found.Count > 0;
    }

    public bool SelectByMaterial(string? material = null, bool selectFaces = false)
    {
        if (_document is null || _session is null)
            return false;

        string target = material?.Trim() ?? string.Empty;
        if (target.Length == 0)
        {
            if (HoveredFace() is { } hit)
                target = hit.Brush.Faces[hit.FaceIndex].Material;
            else if (ShaderTargets() is { Count: > 0 } targets
                && _document.FindBrush(targets[0].BrushId) is { } b
                && targets[0].FaceIndex < b.Faces.Count)
                target = b.Faces[targets[0].FaceIndex].Material;
        }

        if (target.Length == 0)
        {
            Log.Info("editor: specify a material or aim at a textured face");
            return false;
        }

        Visibility.SyncDocumentKinds(_document);
        List<VmapSelection> found = VmapSelectionQueries.SelectByMaterial(_document, target, selectFaces, Visibility);
        _session.Selection.Clear();
        _session.Selection.AddRange(found);
        UpdateHandles();
        Log.Info($"editor: selected {found.Count} {(selectFaces ? "face(s)" : "object(s)")} using {target}");
        return found.Count > 0;
    }

    public bool SelectByEntityClass(string? classname = null)
    {
        if (_document is null || _session is null)
            return false;

        string target = classname?.Trim() ?? string.Empty;
        if (target.Length == 0)
        {
            List<int> selEnts = SelectedEntityIds();
            if (selEnts.Count > 0 && _document.FindEntity(selEnts[0]) is { } e)
                target = e.ClassName;
        }

        if (target.Length == 0)
        {
            Log.Info("editor: specify an entity classname or select an entity first");
            return false;
        }

        Visibility.SyncDocumentKinds(_document);
        List<VmapSelection> found = VmapSelectionQueries.SelectByEntityClass(_document, target, Visibility);
        _session.Selection.Clear();
        _session.Selection.AddRange(found);
        UpdateHandles();
        Log.Info($"editor: selected {found.Count} '{target}' entit{(found.Count == 1 ? "y" : "ies")}");
        return found.Count > 0;
    }

    /// <summary>Toggle or set a kind-level visibility filter (backlog T14). Returns true if visibility changed.</summary>
    public bool SetKindFilter(string kind, bool? hide)
    {
        if (_document is not null)
            Visibility.SyncDocumentKinds(_document);

        int before = Visibility.Version;
        switch (kind.Trim().ToLowerInvariant())
        {
            case "curves" or "curve" or "patches" or "patch":
                Visibility.HideCurves = hide ?? !Visibility.HideCurves;
                break;
            case "detail" or "details":
                Visibility.HideDetail = hide ?? !Visibility.HideDetail;
                break;
            case "triggers" or "trigger":
                Visibility.HideTriggers = hide ?? !Visibility.HideTriggers;
                break;
            case "lights" or "light":
                Visibility.HideLights = hide ?? !Visibility.HideLights;
                break;
            case "world" or "structural":
                Visibility.HideWorld = hide ?? !Visibility.HideWorld;
                break;
            case "entities" or "entity":
                Visibility.HideEntities = hide ?? !Visibility.HideEntities;
                break;
            case "blocks" or "block":
                Visibility.HideBlocks = hide ?? !Visibility.HideBlocks;
                break;
            default:
                return false;
        }

        if (Visibility.Version == before)
            return false;

        PickIndex.Invalidate();
        return true;
    }

    /// <summary>Clear all kind-level filters (and ad-hoc hidden objects if any) (backlog T14).</summary>
    public bool ResetAllKindFilters(bool alsoShowExplicitHidden = true)
    {
        int before = Visibility.Version;
        Visibility.ResetKindFilters();
        if (alsoShowExplicitHidden)
            Visibility.ShowAllHidden();

        if (Visibility.Version == before)
            return false;

        PickIndex.Invalidate();
        Log.Info("editor: all kind filters cleared");
        return true;
    }

    // =============================================================================================
    //  T16 — Texture Copy/Paste, Align to Edge, Fit, Hide Unseen Faces
    // =============================================================================================

    /// <summary>Most recently copied face texture stamp (backlog T16).</summary>
    public FaceTextureStamp? PickedTextureStamp { get; private set; }

    public bool CopyFaceTextureStamp()
    {
        if (_document is null)
            return false;

        VmapFace? source = null;
        if (HoveredFace() is { } hit)
        {
            source = hit.Brush.Faces[hit.FaceIndex];
        }
        else if (ShaderTargets() is { Count: > 0 } targets
            && _document.FindBrush(targets[0].BrushId) is { } brush
            && targets[0].FaceIndex >= 0 && targets[0].FaceIndex < brush.Faces.Count)
        {
            source = brush.Faces[targets[0].FaceIndex];
        }

        if (source is null)
        {
            Log.Info("editor: aim at or select a face to copy its texture");
            return false;
        }

        PickedTextureStamp = VmapTexTools.CopyFaceTexture(source);
        PickedMaterial = PickedTextureStamp.Material;
        PickedProjection = PickedTextureStamp.Projection;
        PickedSurfaceFlags = PickedTextureStamp.SurfaceFlags;
        PickedContentFlags = PickedTextureStamp.ContentFlags;
        Log.Info($"editor: copied texture stamp '{PickedTextureStamp.Material}' (scale {PickedTextureStamp.ScaleX:0.#}x{PickedTextureStamp.ScaleY:0.#}, rot {PickedTextureStamp.RotationDegrees:0.#}°)");
        return true;
    }

    public bool PasteFaceTextureStamp(bool includeAlignment = true)
    {
        if (_document is null || _session is null)
            return false;
        if (PickedTextureStamp is null)
        {
            Log.Info("editor: no texture copied — run editor_tex_copy first");
            return false;
        }

        List<(int BrushId, int FaceIndex)> targets = ResolveFaceTargetsIncludingBrushes();
        if (targets.Count == 0)
        {
            Log.Info("editor: select or aim at faces/brushes to paste texture onto");
            return false;
        }

        SetObjectsOp? op = VmapTexTools.BuildPasteFaceTextureOp(_document, targets, PickedTextureStamp, includeAlignment);
        if (op is null || !Commit(op))
            return false;

        GeometryVersion++;
        Log.Info($"editor: pasted '{PickedTextureStamp.Material}' onto {targets.Count} face(s)");
        return true;
    }

    public bool AlignFaceTextureToEdge(int edgeIndex = 0)
    {
        if (_document is null || _session is null)
            return false;

        List<(int BrushId, int FaceIndex)> targets = ShaderTargets();
        if (targets.Count == 0)
        {
            Log.Info("editor: select or aim at a face to align texture to edge");
            return false;
        }

        int changed = 0;
        foreach ((int brushId, int faceIndex) in targets)
        {
            SetFaceProjectionOp? op = VmapTexTools.BuildAlignTextureToEdgeOp(_document, brushId, faceIndex, edgeIndex);
            if (op is not null && Commit(op))
                changed++;
        }

        if (changed == 0)
            return false;

        GeometryVersion++;
        Log.Info($"editor: aligned texture to edge {edgeIndex} on {changed} face(s)");
        return true;
    }

    public bool FitFaceTexture(float tilesU = 1f, float tilesV = 1f)
    {
        if (_document is null || _session is null)
            return false;

        List<(int BrushId, int FaceIndex)> targets = ResolveFaceTargetsIncludingBrushes();
        if (targets.Count == 0)
        {
            Log.Info("editor: select or aim at a face to fit texture");
            return false;
        }

        int changed = 0;
        foreach ((int brushId, int faceIndex) in targets)
        {
            SetFaceProjectionOp? op = VmapTexTools.BuildFitTextureOp(_document, brushId, faceIndex, tilesU, tilesV);
            if (op is not null && Commit(op))
                changed++;
        }

        if (changed == 0)
            return false;

        GeometryVersion++;
        Log.Info($"editor: fit texture ({tilesU:0.##}x{tilesV:0.##}) on {changed} face(s)");
        return true;
    }

    public bool HideUnseenFaces(string unseenMaterial = "common/caulk")
    {
        if (_document is null || _session is null)
            return false;

        (IVmapOp? op, int hiddenCount) = VmapTexTools.BuildHideUnseenFacesOp(_document, unseenMaterial);
        if (op is null || hiddenCount == 0)
        {
            Log.Info("editor: no unseen buried faces found");
            return false;
        }

        if (!Commit(op))
            return false;

        GeometryVersion++;
        Log.Info($"editor: marked {hiddenCount} unseen buried face(s) as {unseenMaterial}");
        return true;
    }

    private List<(int BrushId, int FaceIndex)> ResolveFaceTargetsIncludingBrushes()
    {
        List<(int BrushId, int FaceIndex)> targets = ShaderTargets();
        if (targets.Count > 0 || _session is null || _document is null)
            return targets;

        foreach (int brushId in _session.SelectedBrushIds())
        {
            if (_document.FindBrush(brushId) is not { } b)
                continue;
            for (int fi = 0; fi < b.Faces.Count; fi++)
                targets.Add((brushId, fi));
        }
        return targets;
    }

    // =============================================================================================
    //  Console command registration (T13–T16)
    // =============================================================================================

    /// <summary>
    /// Register all Phase 1 QoL T13–T16 console commands on <paramref name="interp"/>.
    /// </summary>
    public static void RegisterToolCommands(
        ConfigInterpreter interp,
        Func<EditorController?> controllerResolver,
        Action refreshWorld,
        Func<EditorHudShell?>? hudResolver = null)
    {
        ArgumentNullException.ThrowIfNull(interp);
        ArgumentNullException.ThrowIfNull(controllerResolver);
        ArgumentNullException.ThrowIfNull(refreshWorld);

        static bool TryParseAxis(string token, out int axis)
        {
            switch (token.Trim().ToLowerInvariant())
            {
                case "x" or "0": axis = 0; return true;
                case "y" or "1": axis = 1; return true;
                case "z" or "2": axis = 2; return true;
                default: axis = -1; return false;
            }
        }

        static bool TryParseFloat(string token, out float value)
            => float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && float.IsFinite(value);

        static bool TryParseInt(string token, out int value)
            => int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        // ---- T13: Repeat & Arrange ----

        interp.RegisterCommand("editor_array", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            // Usage:
            //   editor_array <countX> <spacingX>
            //   editor_array <countX> <countY> <countZ> <stepX> <stepY> <stepZ>
            int cx = 1, cy = 1, cz = 1;
            NVec3 spacing = NVec3.Zero;

            if (args.Count == 3 && TryParseInt(args[1], out cx) && TryParseFloat(args[2], out float sx))
            {
                spacing = new NVec3(sx, 0f, 0f);
            }
            else if (args.Count >= 7
                && TryParseInt(args[1], out cx) && TryParseInt(args[2], out cy) && TryParseInt(args[3], out cz)
                && TryParseFloat(args[4], out float dx) && TryParseFloat(args[5], out float dy) && TryParseFloat(args[6], out float dz))
            {
                spacing = new NVec3(dx, dy, dz);
            }
            else
            {
                Log.Help("usage: editor_array <countX> <stepX> | editor_array <cx> <cy> <cz> <sx> <sy> <sz>");
                return;
            }

            if (ed.ArraySelection(cx, cy, cz, spacing))
                refreshWorld();
        });

        interp.RegisterCommand("editor_mirror", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            if (args.Count < 2 || !TryParseAxis(args[1], out int axis))
            {
                Log.Help("usage: editor_mirror <x|y|z>");
                return;
            }
            if (ed.MirrorSelection(axis))
                refreshWorld();
        });

        interp.RegisterCommand("editor_turn90", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            int axis = 2;
            bool clockwise = true;

            for (int i = 1; i < args.Count; i++)
            {
                string tok = args[i].Trim().ToLowerInvariant();
                if (TryParseAxis(tok, out int parsedAxis))
                    axis = parsedAxis;
                else if (tok is "ccw" or "left" or "-1" or "0" or "false")
                    clockwise = false;
                else if (tok is "cw" or "right" or "1" or "true")
                    clockwise = true;
                else
                {
                    Log.Help("usage: editor_turn90 [x|y|z] [cw|ccw]");
                    return;
                }
            }

            if (ed.TurnSelection90(axis, clockwise))
                refreshWorld();
        });

        interp.RegisterCommand("editor_drop_floor", _ =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            if (ed.DropSelectionToFloor())
                refreshWorld();
        });

        interp.RegisterCommand("editor_align", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            if (args.Count < 3 || !TryParseAxis(args[1], out int axis)
                || !Enum.TryParse(args[2], ignoreCase: true, out AlignMode mode))
            {
                Log.Help("usage: editor_align <x|y|z> <min|center|max>");
                return;
            }
            if (ed.AlignSelection(axis, mode))
                refreshWorld();
        });

        interp.RegisterCommand("editor_distribute", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            if (args.Count < 2 || !TryParseAxis(args[1], out int axis))
            {
                Log.Help("usage: editor_distribute <x|y|z>");
                return;
            }
            if (ed.DistributeSelection(axis))
                refreshWorld();
        });

        // ---- T14: Smarter Selecting & Filter Panel ----

        interp.RegisterCommand("editor_select_touching", _ =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            ed.SelectTouching();
        });

        interp.RegisterCommand("editor_select_inside", _ =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            ed.SelectInside();
        });

        interp.RegisterCommand("editor_select_material", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            string? mat = args.Count > 1 ? args[1] : null;
            bool faces = args.Count > 2 && args[2].Equals("faces", StringComparison.OrdinalIgnoreCase);
            ed.SelectByMaterial(mat, faces);
        });

        interp.RegisterCommand("editor_select_class", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            string? cls = args.Count > 1 ? args[1] : null;
            ed.SelectByEntityClass(cls);
        });

        interp.RegisterCommand("editor_filter", args =>
        {
            EditorHudShell? hud = hudResolver?.Invoke();
            EditorController? ed = controllerResolver();

            if (args.Count <= 1)
            {
                if (hud is not null)
                {
                    hud.ToggleFilterPanel();
                    Log.Info($"editor filter panel: {(hud.FilterPanel.IsOpen ? "open" : "closed")}");
                }
                else
                {
                    Log.Help("usage: editor_filter [open|close|all | <world|detail|curves|entities|lights|triggers|blocks> [0|1]]");
                }
                return;
            }

            string verb = args[1].Trim().ToLowerInvariant();
            if (verb is "open" or "show" or "on")
            {
                hud?.SetFilterPanelOpen(true);
                return;
            }
            if (verb is "close" or "hide" or "off")
            {
                hud?.SetFilterPanelOpen(false);
                return;
            }
            if (verb is "toggle")
            {
                hud?.ToggleFilterPanel();
                return;
            }
            if (verb is "all" or "reset" or "clear")
            {
                if (ed?.ResetAllKindFilters() == true)
                    refreshWorld();
                return;
            }

            if (ed is null)
                return;

            bool? hide = null;
            if (args.Count > 2)
            {
                string val = args[2].Trim().ToLowerInvariant();
                if (val is "1" or "true" or "hide" or "on") hide = true;
                else if (val is "0" or "false" or "show" or "off") hide = false;
            }

            if (ed.SetKindFilter(verb, hide))
                refreshWorld();
            else
                Log.Help("usage: editor_filter [open|close|all | <world|detail|curves|entities|lights|triggers|blocks> [0|1]]");
        });

        // ---- T15: Re-aim jump pad ----

        interp.RegisterCommand("editor_reaim_jumppad", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;

            NVec3 target;
            if (args.Count >= 4
                && TryParseFloat(args[1], out float x)
                && TryParseFloat(args[2], out float y)
                && TryParseFloat(args[3], out float z))
            {
                target = new NVec3(x, y, z);
            }
            else if (args.Count == 1 && ed.Hover.Hit)
            {
                target = ed.Hover.Point;
            }
            else
            {
                Log.Help("usage: editor_reaim_jumppad [<x> <y> <z>] (with no coords, aims at crosshair)");
                return;
            }

            if (ed.ReaimSelectedJumpPad(target))
                refreshWorld();
        });

        // ---- T16: Texture copy/paste, align to edge, fit, hide unseen faces ----

        interp.RegisterCommand("editor_tex_copy", _ =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            ed.CopyFaceTextureStamp();
        });

        interp.RegisterCommand("editor_tex_paste", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            bool includeAlignment = !(args.Count > 1
                && args[1].Trim().ToLowerInvariant() is "0" or "false" or "material" or "material_only");
            if (ed.PasteFaceTextureStamp(includeAlignment))
                refreshWorld();
        });

        interp.RegisterCommand("editor_tex_align_edge", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            int edgeIndex = args.Count > 1 && TryParseInt(args[1], out int parsed) ? parsed : 0;
            if (ed.AlignFaceTextureToEdge(edgeIndex))
                refreshWorld();
        });

        interp.RegisterCommand("editor_tex_fit", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            float tilesU = args.Count > 1 && TryParseFloat(args[1], out float u) ? u : 1f;
            float tilesV = args.Count > 2 && TryParseFloat(args[2], out float v) ? v : tilesU;
            if (ed.FitFaceTexture(tilesU, tilesV))
                refreshWorld();
        });

        interp.RegisterCommand("editor_hide_unseen", args =>
        {
            if (controllerResolver() is not { Session: not null } ed) return;
            string unseenMat = args.Count > 1 && !string.IsNullOrWhiteSpace(args[1]) ? args[1] : "common/caulk";
            if (ed.HideUnseenFaces(unseenMat))
                refreshWorld();
        });
    }
}
