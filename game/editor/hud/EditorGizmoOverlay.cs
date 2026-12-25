using System;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Full-rect click-through custom-drawn overlay hosted in <see cref="EditorHudShell"/> for H9 gizmo read-outs
/// and the H10 3D orientation tripod (overhaul plan §4–§5, mockups 1 &amp; 3C).
///
/// Draws in a single <c>_Draw</c> pass with zero <c>_Process</c> overhead (driven from <c>EditorHudShell</c>'s
/// existing per-frame sync loop and redrawn only when camera, selection, drag, or settings change):
/// <list type="bullet">
///   <item>Crisp on-selection bounding-box edge size labels (<c>W</c>, <c>D</c>, <c>H</c>) respecting
///         <c>cl_editor_size_labels</c> and <c>cl_editor_units</c>.</item>
///   <item>Live drag delta pill (<c>+32 X</c>, <c>+45° Z</c>, <c>1.5×</c>), snap guide callout
///         (<c>Lines up with Brush #12 face</c>) + projected snap marker, and mid-drag typed numeric entry pill.</item>
///   <item>Bottom-left 3D orientation tripod projected from the active camera basis with <c>X</c>/<c>Y</c>/<c>Z</c>
///         letters always drawn beside the axis tips, supporting <c>cl_editor_colorblind_axes</c> and hidden
///         in <see cref="EditorWorkspace.Blocks"/>.</item>
/// </list>
/// </summary>
public sealed partial class EditorGizmoOverlay : Control
{
    private const float MinEdgeLengthPx = 18f;
    private const float BaseTripodRadius = 32f;
    private const float BaseTripodArm = 21f;

    private readonly StyleBoxFlat _pillBox = new()
    {
        AntiAliasing = true,
    };
    private readonly TripodArm[] _tripodArms = new TripodArm[3];

    private EditorController? _controller;
    private EditorWorkspace _workspace = EditorWorkspace.Fly;
    private EditorSizeLabelMode _sizeLabelsMode = EditorSizeLabelMode.Always;
    private EditorUnitMode _unitMode = EditorUnitMode.GameUnits;
    private bool _colorblindAxes;
    private bool _suppressed = true;
    private float _hudScale = 1f;

    // Cached state to avoid redrawing static frames (e.g. cursor mode with stationary camera).
    private bool _hasCache;
    private Transform3D _lastCamTransform;
    private float _lastCamFov;
    private Vector2 _lastViewportSize;
    private bool _lastHasSelection;
    private NVec3 _lastSelMins;
    private NVec3 _lastSelMaxs;
    private bool _lastDragging;
    private ToolMode _lastMode;
    private NVec3 _lastDragDelta;
    private float _lastDragAngle;
    private NVec3 _lastDragScale;
    private NVec3 _lastDragAxis;
    private bool _lastDragSnapped;
    private VmapSelectionKind _lastSnapKind;
    private int _lastSnapBrushId;
    private NVec3 _lastSnapPos;
    private string _lastTypedText = string.Empty;

    // Cached selection bounds so steady frames never recompute brush windings on every tick.
    private VmapDocument? _boundsDoc;
    private int _boundsGeomVer = -1;
    private int _boundsSelCount = -1;
    private int _boundsSelHash;
    private bool _boundsHasBase;
    private NVec3 _boundsBaseMins;
    private NVec3 _boundsBaseMaxs;
    private bool _boundsHasPivot;
    private NVec3 _boundsPivot;

    public EditorGizmoOverlay()
    {
        Name = "EditorGizmoOverlay";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _pillBox.SetBorderWidthAll(1);
    }

    /// <summary>Hide the overlay immediately and reset change-detection state.</summary>
    public void Clear()
    {
        _controller = null;
        _suppressed = true;
        _hasCache = false;
        if (Visible)
            Visible = false;
    }

    /// <summary>
    /// Push live editor state from <see cref="EditorHudShell"/> and trigger <see cref="CanvasItem.QueueRedraw"/>
    /// only when something visible actually changed.
    /// </summary>
    public void Sync(
        EditorController? controller,
        EditorWorkspace workspace,
        EditorSizeLabelMode sizeLabelsMode,
        EditorUnitMode unitMode,
        bool colorblindAxes,
        bool suppressed,
        float hudScale)
    {
        float clampedScale = EditorHudStyle.ClampScale(hudScale);
        bool active = !suppressed
                      && controller is { Active: true, Document: not null, Camera: { } cam }
                      && GodotObject.IsInstanceValid(cam)
                      && !controller.OrthoActive;

        if (!active)
        {
            Clear();
            return;
        }

        Camera3D camera = controller!.Camera!;
        bool showTripod = workspace != EditorWorkspace.Blocks;
        bool hasSel = TryGetDisplayedSelectionBoundsCached(controller, out NVec3 selMins, out NVec3 selMaxs);
        bool showSizes = hasSel
                         && sizeLabelsMode != EditorSizeLabelMode.Never
                         && (sizeLabelsMode == EditorSizeLabelMode.Always || controller.IsDragging);
        bool isDragging = controller.IsDragging;

        if (!showTripod && !showSizes && !isDragging)
        {
            if (Visible)
                Visible = false;
            _hasCache = false;
            return;
        }

        Transform3D camXf = camera.GlobalTransform;
        float camFov = camera.Fov;
        Vector2 vpSize = Size;
        string typedText = isDragging ? controller.TypedDrag.Text : string.Empty;
        VmapPicking.SnapResult snap = isDragging ? controller.DragSnap : default;

        bool changed = !_hasCache
                       || !Visible
                       || _controller != controller
                       || _workspace != workspace
                       || _sizeLabelsMode != sizeLabelsMode
                       || _unitMode != unitMode
                       || _colorblindAxes != colorblindAxes
                       || _suppressed != suppressed
                       || MathF.Abs(_hudScale - clampedScale) >= 0.005f
                       || !camXf.IsEqualApprox(_lastCamTransform)
                       || MathF.Abs(camFov - _lastCamFov) >= 0.01f
                       || !vpSize.IsEqualApprox(_lastViewportSize)
                       || hasSel != _lastHasSelection
                       || (hasSel && (selMins != _lastSelMins || selMaxs != _lastSelMaxs))
                       || isDragging != _lastDragging
                       || (isDragging && (
                           controller.Mode != _lastMode
                           || controller.DragDelta != _lastDragDelta
                           || MathF.Abs(controller.DragAngle - _lastDragAngle) >= 0.01f
                           || controller.DragScale != _lastDragScale
                           || controller.DragAxis != _lastDragAxis
                           || snap.Snapped != _lastDragSnapped
                           || snap.TargetKind != _lastSnapKind
                           || snap.TargetBrushId != _lastSnapBrushId
                           || snap.Position != _lastSnapPos
                           || !string.Equals(typedText, _lastTypedText, StringComparison.Ordinal)));

        _controller = controller;
        _workspace = workspace;
        _sizeLabelsMode = sizeLabelsMode;
        _unitMode = unitMode;
        _colorblindAxes = colorblindAxes;
        _suppressed = suppressed;
        _hudScale = clampedScale;

        if (!Visible)
            Visible = true;

        if (!changed)
            return;

        _hasCache = true;
        _lastCamTransform = camXf;
        _lastCamFov = camFov;
        _lastViewportSize = vpSize;
        _lastHasSelection = hasSel;
        _lastSelMins = selMins;
        _lastSelMaxs = selMaxs;
        _lastDragging = isDragging;
        _lastMode = controller.Mode;
        _lastDragDelta = controller.DragDelta;
        _lastDragAngle = controller.DragAngle;
        _lastDragScale = controller.DragScale;
        _lastDragAxis = controller.DragAxis;
        _lastDragSnapped = snap.Snapped;
        _lastSnapKind = snap.TargetKind;
        _lastSnapBrushId = snap.TargetBrushId;
        _lastSnapPos = snap.Position;
        _lastTypedText = typedText;

        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_suppressed || _controller is null || !_controller.Active || _controller.Document is null)
            return;

        Camera3D? cam = _controller.Camera;
        if (cam is null || !GodotObject.IsInstanceValid(cam) || _controller.OrthoActive)
            return;

        Font? bodyFont = EditorHudStyle.BodyFont;
        Font? boldFont = EditorHudStyle.BoldFont ?? bodyFont;
        if (bodyFont is null || boldFont is null)
            return;

        (Color colX, Color colY, Color colZ) = EditorHudPalette.AxisColors(_colorblindAxes);

        // 1. On-selection edge dimension labels (H9)
        bool showSizes = _sizeLabelsMode == EditorSizeLabelMode.Always
                         || (_sizeLabelsMode == EditorSizeLabelMode.WhileDragging && _controller.IsDragging);
        if (showSizes && _lastHasSelection)
            DrawSelectionSizeLabels(cam, _lastSelMins, _lastSelMaxs, colX, colY, colZ, bodyFont, boldFont);

        // 2. Live drag delta pill, snap guide callout, and mid-drag typed numeric entry pill (H9)
        if (_controller.IsDragging)
            DrawDragReadout(cam, _controller, colX, colY, colZ, bodyFont, boldFont);

        // 3. Bottom-left 3D Orientation Tripod (H10, hidden in Blocks workspace per plan §5)
        if (_workspace != EditorWorkspace.Blocks)
            DrawOrientationTripod(cam, colX, colY, colZ, boldFont);
    }

    // =========================================================================
    //  Selection bounding-box edge size labels (H9)
    // =========================================================================

    private void DrawSelectionSizeLabels(
        Camera3D cam,
        NVec3 mins,
        NVec3 maxs,
        Color colX,
        Color colY,
        Color colZ,
        Font bodyFont,
        Font boldFont)
    {
        NVec3 camPos = Coords.ToQuake(cam.GlobalTransform.Origin);
        NVec3 mid = (mins + maxs) * 0.5f;

        // Choose the outer corner facing the camera so the three visible W/D/H edges frame the box cleanly.
        float cx = camPos.X >= mid.X ? maxs.X : mins.X;
        float cy = camPos.Y >= mid.Y ? maxs.Y : mins.Y;
        float cz = camPos.Z >= mid.Z ? mins.Z : maxs.Z;

        Vector2 midScreen = TryProject(cam, mid, out Vector2 ms) ? ms : Size * 0.5f;

        // X edge (W)
        DrawEdgeDimensionLabel(
            cam,
            new NVec3(mins.X, cy, cz),
            new NVec3(maxs.X, cy, cz),
            maxs.X - mins.X,
            colX,
            midScreen,
            bodyFont,
            boldFont);

        // Y edge (D)
        DrawEdgeDimensionLabel(
            cam,
            new NVec3(cx, mins.Y, cz),
            new NVec3(cx, maxs.Y, cz),
            maxs.Y - mins.Y,
            colY,
            midScreen,
            bodyFont,
            boldFont);

        // Z edge (H)
        DrawEdgeDimensionLabel(
            cam,
            new NVec3(cx, cy, mins.Z),
            new NVec3(cx, cy, maxs.Z),
            maxs.Z - mins.Z,
            colZ,
            midScreen,
            bodyFont,
            boldFont);
    }

    private void DrawEdgeDimensionLabel(
        Camera3D cam,
        NVec3 worldA,
        NVec3 worldB,
        float extentQuake,
        Color axisColor,
        Vector2 boxCenterScreen,
        Font bodyFont,
        Font boldFont)
    {
        if (extentQuake < 0.1f)
            return;
        if (!TryProject(cam, worldA, out Vector2 sa) || !TryProject(cam, worldB, out Vector2 sb))
            return;

        Vector2 edge = sb - sa;
        float edgeLen = edge.Length();
        if (edgeLen < MinEdgeLengthPx * _hudScale)
            return;

        Vector2 edgeMid = (sa + sb) * 0.5f;
        Vector2 perp = new(-edge.Y / edgeLen, edge.X / edgeLen);
        // Push the label outward from the box centre so it never covers the wireframe or handles.
        if ((edgeMid + perp * 10f - boxCenterScreen).LengthSquared()
            < (edgeMid - perp * 10f - boxCenterScreen).LengthSquared())
        {
            perp = -perp;
        }

        float offsetDist = 14f * _hudScale;
        Vector2 labelCenter = edgeMid + perp * offsetDist;

        // Keep edge labels out of the top/bottom docked bars.
        float topSafe = (EditorTopBar.BaseHeight + 40f) * _hudScale;
        float bottomSafe = Size.Y - (EditorStatusBar.BaseHeight + 18f) * _hudScale;
        if (labelCenter.X < -40f || labelCenter.X > Size.X + 40f
            || labelCenter.Y < topSafe || labelCenter.Y > bottomSafe)
        {
            return;
        }

        // Subtle leader tick from edge midpoint to pill
        Color tickColor = EditorHudPalette.WithAlpha(axisColor, 0.55f);
        DrawLine(edgeMid, edgeMid + perp * (offsetDist * 0.65f), tickColor, MathF.Max(1f, 1.2f * _hudScale), antialiased: true);

        string text = EditorDragReadoutModel.FormatDimension(extentQuake, _unitMode);
        int fontSize = EditorHudStyle.Px(11f, _hudScale);
        DrawPill(
            labelCenter,
            text,
            boldFont,
            fontSize,
            EditorHudPalette.Bright,
            EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceRaised, 0.86f),
            EditorHudPalette.WithAlpha(axisColor, 0.65f),
            centered: true);
        _ = bodyFont;
    }

    // =========================================================================
    //  Live drag delta pill, snap guide callout, and typed entry pill (H9)
    // =========================================================================

    private void DrawDragReadout(
        Camera3D cam,
        EditorController c,
        Color colX,
        Color colY,
        Color colZ,
        Font bodyFont,
        Font boldFont)
    {
        // Anchor near the moving selection pivot, falling back cleanly near viewport center.
        Vector2 anchor = new(Size.X * 0.5f + 28f * _hudScale, Size.Y * 0.44f);
        if (c.TryGetManipulatorOrigin(out NVec3 origin))
        {
            NVec3 anchorWorld = c.Mode is ToolMode.Rotate or ToolMode.Scale
                ? origin
                : origin + c.DragDelta;
            if (TryProject(cam, anchorWorld, out Vector2 projected))
                anchor = projected + new Vector2(26f * _hudScale, -44f * _hudScale);
        }

        float marginX = 16f * _hudScale;
        float topSafe = (EditorTopBar.BaseHeight + 48f) * _hudScale;
        float bottomSafe = Size.Y - (EditorStatusBar.BaseHeight + 110f) * _hudScale;
        anchor.X = Math.Clamp(anchor.X, marginX, MathF.Max(marginX, Size.X - 240f * _hudScale));
        anchor.Y = Math.Clamp(anchor.Y, topSafe, MathF.Max(topSafe, bottomSafe));

        // Delta pill
        string deltaText = EditorDragReadoutModel.FormatDragDelta(
            c.Mode, c.DragDelta, c.DragAngle, c.DragScale, c.DragAxis, _unitMode);
        Color axisTint = ResolveAxisColor(c.DragAxis, colX, colY, colZ, EditorHudPalette.Accent);

        int deltaFontPx = EditorHudStyle.Px(13f, _hudScale);
        Rect2 deltaRect = DrawPill(
            anchor,
            deltaText,
            boldFont,
            deltaFontPx,
            EditorHudPalette.Bright,
            EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceRaised, 0.94f),
            EditorHudPalette.WithAlpha(axisTint, 0.92f),
            centered: false);

        float nextY = deltaRect.End.Y + 5f * _hudScale;

        // Snap guide callout + projected snap target dot
        VmapPicking.SnapResult snap = c.DragSnap;
        if (snap.Snapped)
        {
            string snapText = EditorDragReadoutModel.FormatSnapGuide(true, snap.TargetKind, snap.TargetBrushId);
            if (snapText.Length > 0)
            {
                int snapFontPx = EditorHudStyle.Px(11.5f, _hudScale);
                Rect2 snapRect = DrawPill(
                    new Vector2(anchor.X, nextY),
                    snapText,
                    bodyFont,
                    snapFontPx,
                    EditorHudPalette.Info,
                    EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceRaised, 0.92f),
                    EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.85f),
                    centered: false);
                nextY = snapRect.End.Y + 5f * _hudScale;
            }

            if (TryProject(cam, snap.Position, out Vector2 snapScreen))
            {
                float dotR = 4.5f * _hudScale;
                DrawCircle(snapScreen, dotR + 1.5f * _hudScale, EditorHudPalette.SurfaceRaised);
                DrawCircle(snapScreen, dotR, EditorHudPalette.Info);
            }
        }

        // Mid-drag typed numeric entry pill
        if (c.TypedDrag.HasInput)
        {
            bool valid = c.TypedDrag.TryEvaluate(out _);
            string entryText = EditorDragReadoutModel.FormatTypedEntry(
                c.Mode, c.TypedDrag.Text, c.DragAxis, _unitMode) + "  [Enter]";
            Color border = valid ? EditorHudPalette.Accent : EditorHudPalette.Bad;
            Color bg = valid
                ? EditorHudPalette.SurfaceRaised.Lerp(EditorHudPalette.Accent, 0.22f)
                : EditorHudPalette.SurfaceRaised.Lerp(EditorHudPalette.Bad, 0.22f);
            bg.A = 0.96f;

            int entryFontPx = EditorHudStyle.Px(12.5f, _hudScale);
            DrawPill(
                new Vector2(anchor.X, nextY),
                entryText,
                boldFont,
                entryFontPx,
                EditorHudPalette.Bright,
                bg,
                border,
                centered: false);
        }
    }

    // =========================================================================
    //  3D Orientation Tripod (H10, mockup 1)
    // =========================================================================

    private void DrawOrientationTripod(
        Camera3D cam,
        Color colX,
        Color colY,
        Color colZ,
        Font boldFont)
    {
        float radius = BaseTripodRadius * _hudScale;
        float armLen = BaseTripodArm * _hudScale;

        // Place bottom-left, clearing EditorToolRail on the left and EditorStatusBar at the bottom.
        float railClear = (EditorToolRail.RailLeftPx
                           + EditorToolRail.ButtonWidthPx
                           + EditorToolRail.RailPadPx * 2f
                           + 18f) * _hudScale;
        float bottomClear = (EditorStatusBar.BaseHeight + 14f) * _hudScale;
        Vector2 center = new(railClear + radius, Size.Y - bottomClear - radius);
        if (center.Y < radius + 10f)
            return;

        // Translucent circular badge backdrop
        DrawCircle(center, radius, EditorHudPalette.WithAlpha(EditorHudPalette.Surface, 0.72f));
        DrawArc(center, radius, 0f, MathF.Tau, 32, EditorHudPalette.WithAlpha(EditorHudPalette.BorderBright, 0.7f), MathF.Max(1f, _hudScale), antialiased: true);

        // Camera basis in Quake world space (+X forward, +Y left, +Z up)
        Basis basis = cam.GlobalTransform.Basis;
        NVec3 camRight = Coords.ToQuake(basis.X);
        NVec3 camUp = Coords.ToQuake(basis.Y);
        NVec3 camFwd = Coords.ToQuake(-basis.Z);

        // Project world X, Y, Z onto the 2D tripod plane and painter-sort back-to-front by depth.
        _tripodArms[0] = MakeArm(new NVec3(1f, 0f, 0f), colX, "X", camRight, camUp, camFwd, armLen);
        _tripodArms[1] = MakeArm(new NVec3(0f, 1f, 0f), colY, "Y", camRight, camUp, camFwd, armLen);
        _tripodArms[2] = MakeArm(new NVec3(0f, 0f, 1f), colZ, "Z", camRight, camUp, camFwd, armLen);

        // Descending depth: furthest (+depth, pointing away) draws first; nearest (-depth, pointing toward camera) draws last.
        if (_tripodArms[0].Depth < _tripodArms[1].Depth) (_tripodArms[0], _tripodArms[1]) = (_tripodArms[1], _tripodArms[0]);
        if (_tripodArms[1].Depth < _tripodArms[2].Depth) (_tripodArms[1], _tripodArms[2]) = (_tripodArms[2], _tripodArms[1]);
        if (_tripodArms[0].Depth < _tripodArms[1].Depth) (_tripodArms[0], _tripodArms[1]) = (_tripodArms[1], _tripodArms[0]);

        float strokeW = MathF.Max(1.8f, 2.5f * _hudScale);
        float tipDotR = 2.2f * _hudScale;
        int labelPx = EditorHudStyle.Px(10.5f, _hudScale);
        float ascent = boldFont.GetAscent(labelPx);
        float descent = boldFont.GetDescent(labelPx);

        for (int i = 0; i < 3; i++)
        {
            TripodArm arm = _tripodArms[i];
            Vector2 tip = center + arm.ScreenOffset;
            float alpha = arm.Depth > 0.35f ? 0.65f : 1f;
            Color c = EditorHudPalette.WithAlpha(arm.Color, alpha);

            if (arm.ScreenOffset.LengthSquared() >= 1f)
                DrawLine(center, tip, c, strokeW, antialiased: true);
            DrawCircle(tip, tipDotR, c);

            // Always draw X / Y / Z letter beside the axis tip (accessibility requirement, plan §10).
            Vector2 labelDir = arm.ScreenOffset.LengthSquared() >= 9f
                ? arm.ScreenOffset.Normalized()
                : new Vector2(0f, -1f);
            Vector2 labelCenter = tip + labelDir * (7.5f * _hudScale);
            Vector2 textSize = boldFont.GetStringSize(arm.Label, HorizontalAlignment.Left, -1, labelPx);
            Vector2 baseline = new(
                labelCenter.X - textSize.X * 0.5f,
                labelCenter.Y + (ascent - descent) * 0.5f);

            // Crisp dark halo for high legibility over arbitrary level art
            DrawString(boldFont, baseline + new Vector2(1f, 1f), arm.Label, HorizontalAlignment.Left, -1, labelPx, new Color(0f, 0f, 0f, 0.75f));
            DrawString(boldFont, baseline, arm.Label, HorizontalAlignment.Left, -1, labelPx, c);
        }

        // Centre hub dot
        DrawCircle(center, 2.2f * _hudScale, EditorHudPalette.Bright);
    }

    private static TripodArm MakeArm(
        NVec3 axis,
        Color color,
        string label,
        NVec3 camRight,
        NVec3 camUp,
        NVec3 camFwd,
        float armLen)
    {
        float sx = NVec3.Dot(axis, camRight) * armLen;
        float sy = -NVec3.Dot(axis, camUp) * armLen;
        float depth = NVec3.Dot(axis, camFwd);
        return new TripodArm(new Vector2(sx, sy), depth, color, label);
    }

    // =========================================================================
    //  Drawing & projection helpers
    // =========================================================================

    private Rect2 DrawPill(
        Vector2 origin,
        string text,
        Font font,
        int fontSize,
        Color textColor,
        Color bgColor,
        Color borderColor,
        bool centered)
    {
        Vector2 textSize = font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize);
        float padH = 7f * _hudScale;
        float padV = 3f * _hudScale;
        float w = textSize.X + padH * 2f;
        float h = MathF.Max(textSize.Y, fontSize) + padV * 2f;

        Vector2 topLeft = centered
            ? new Vector2(origin.X - w * 0.5f, origin.Y - h * 0.5f)
            : origin;
        var rect = new Rect2(topLeft, new Vector2(w, h));

        _pillBox.BgColor = bgColor;
        _pillBox.BorderColor = borderColor;
        _pillBox.SetCornerRadiusAll(EditorHudStyle.Px(4f, _hudScale));
        DrawStyleBox(_pillBox, rect);

        float ascent = font.GetAscent(fontSize);
        float descent = font.GetDescent(fontSize);
        Vector2 baseline = new(
            topLeft.X + padH,
            topLeft.Y + h * 0.5f + (ascent - descent) * 0.5f);
        DrawString(font, baseline, text, HorizontalAlignment.Left, -1, fontSize, textColor);
        return rect;
    }

    private static bool TryProject(Camera3D cam, NVec3 quakePos, out Vector2 screenPos)
    {
        Vector3 gPos = Coords.ToGodot(quakePos);
        if (cam.IsPositionBehind(gPos))
        {
            screenPos = Vector2.Zero;
            return false;
        }

        screenPos = cam.UnprojectPosition(gPos);
        return float.IsFinite(screenPos.X) && float.IsFinite(screenPos.Y);
    }

    private bool TryGetDisplayedSelectionBoundsCached(EditorController c, out NVec3 mins, out NVec3 maxs)
    {
        var session = c.Session;
        var doc = c.Document;
        if (session is null || doc is null || session.Selection.Count == 0)
        {
            _boundsDoc = doc;
            _boundsGeomVer = c.GeometryVersion;
            _boundsSelCount = 0;
            _boundsSelHash = 0;
            _boundsHasBase = false;
            _boundsHasPivot = false;
            mins = default;
            maxs = default;
            return false;
        }

        IReadOnlyList<VmapSelection> selList = session.Selection;
        int selCount = selList.Count;
        int selHash = 17;
        unchecked
        {
            for (int i = 0; i < selCount; i++)
            {
                VmapSelection s = selList[i];
                selHash = selHash * 31 + (int)s.Kind;
                selHash = selHash * 31 + s.BrushId;
                selHash = selHash * 31 + s.FaceIndex;
                selHash = selHash * 31 + s.PatchId;
                selHash = selHash * 31 + s.EntityId;
            }
        }

        if (!ReferenceEquals(doc, _boundsDoc) || c.GeometryVersion != _boundsGeomVer
            || selCount != _boundsSelCount || selHash != _boundsSelHash)
        {
            _boundsDoc = doc;
            _boundsGeomVer = c.GeometryVersion;
            _boundsSelCount = selCount;
            _boundsSelHash = selHash;
            _boundsHasBase = c.TryGetSelectionBounds(out _boundsBaseMins, out _boundsBaseMaxs);
            _boundsHasPivot = _boundsHasBase && c.TryGetManipulatorOrigin(out _boundsPivot);
        }

        if (!_boundsHasBase)
        {
            mins = default;
            maxs = default;
            return false;
        }

        mins = _boundsBaseMins;
        maxs = _boundsBaseMaxs;

        if (c.IsDragging)
        {
            if (c.Mode == ToolMode.Scale && _boundsHasPivot)
            {
                NVec3 s = c.DragScale;
                NVec3 a = _boundsPivot + (mins - _boundsPivot) * s;
                NVec3 b = _boundsPivot + (maxs - _boundsPivot) * s;
                mins = NVec3.Min(a, b);
                maxs = NVec3.Max(a, b);
            }
            else if (c.Mode != ToolMode.Rotate && c.DragDelta != NVec3.Zero)
            {
                mins += c.DragDelta;
                maxs += c.DragDelta;
            }
        }

        return true;
    }

    private static bool TryGetDisplayedSelectionBounds(EditorController c, out NVec3 mins, out NVec3 maxs)
    {
        if (!c.TryGetSelectionBounds(out mins, out maxs))
            return false;

        if (c.IsDragging)
        {
            if (c.Mode == ToolMode.Scale && c.TryGetManipulatorOrigin(out NVec3 pivot))
            {
                NVec3 s = c.DragScale;
                NVec3 a = pivot + (mins - pivot) * s;
                NVec3 b = pivot + (maxs - pivot) * s;
                mins = NVec3.Min(a, b);
                maxs = NVec3.Max(a, b);
            }
            else if (c.Mode != ToolMode.Rotate && c.DragDelta != NVec3.Zero)
            {
                mins += c.DragDelta;
                maxs += c.DragDelta;
            }
        }

        return true;
    }

    private static Color ResolveAxisColor(NVec3 axis, Color colX, Color colY, Color colZ, Color fallback)
    {
        return EditorDragReadoutModel.AxisLabel(axis) switch
        {
            "X" => colX,
            "Y" => colY,
            "Z" => colZ,
            _ => fallback,
        };
    }

    private readonly struct TripodArm
    {
        public readonly Vector2 ScreenOffset;
        public readonly float Depth;
        public readonly Color Color;
        public readonly string Label;

        public TripodArm(Vector2 screenOffset, float depth, Color color, string label)
        {
            ScreenOffset = screenOffset;
            Depth = depth;
            Color = color;
            Label = label;
        }
    }
}
