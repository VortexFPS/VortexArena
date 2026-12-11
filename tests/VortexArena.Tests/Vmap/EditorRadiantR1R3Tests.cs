using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Unit tests for Phase 2 Radiant Workspace R1 (Pane Layout), R2 (Ortho Projection &amp; Grid),
/// and R3 (NetRadiant-style 2D Mouse Editing) in <see cref="EditorRadiantInteraction"/>,
/// <see cref="OrthoPaneViewport"/>, <see cref="RadiantLayoutState"/>, and <see cref="MoveSelectionOp"/>.
/// </summary>
public class EditorRadiantR1R3Tests
{
    private static readonly Rect2D DefaultRect = new(40f, 40f, 800f, 600f);

    private static (VmapDocument Doc, VmapEditSession Session) CreateTestSession(params (Vector3 Mins, Vector3 Maxs)[] boxes)
    {
        var doc = new VmapDocument();
        var worldspawn = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        worldspawn.Fields["classname"] = "worldspawn";
        doc.Entities.Add(worldspawn);

        for (int i = 0; i < boxes.Length; i++)
        {
            VmapBrush b = EditorRadiantInteraction.BuildBoxBrush(boxes[i].Mins, boxes[i].Maxs, "textures/exx/base_wall01");
            b.Id = i + 1;
            doc.Brushes.Add(b);
        }

        return (doc, new VmapEditSession(doc));
    }

    // =========================================================================
    //  1. Axis projection round-trips, slab filtering & adaptive grid
    // =========================================================================

    [Theory]
    [InlineData(RadiantPaneAxis.TopXY, 128f, -64f, 96f)]
    [InlineData(RadiantPaneAxis.FrontXZ, 128f, -64f, 96f)]
    [InlineData(RadiantPaneAxis.SideYZ, 128f, -64f, 96f)]
    [InlineData(RadiantPaneAxis.TopXY, -512.5f, 384.25f, -128f)]
    [InlineData(RadiantPaneAxis.FrontXZ, 0f, 512f, 256f)]
    [InlineData(RadiantPaneAxis.SideYZ, -256f, 1024f, -32f)]
    public void ProjectionRoundTripsAcrossAllThreeAxes(RadiantPaneAxis axis, float x, float y, float z)
    {
        var vp = new OrthoPaneViewport(axis, center: new Vector2(32f, -48f), unitsPerPixel: 1.5f);
        var world = new Vector3(x, y, z);
        float depth = RadiantPaneAxisInfo.Depth(axis, world);

        Vector2 screen = vp.WorldToScreen(world, DefaultRect);
        Vector3 back = vp.ScreenToWorld(screen, DefaultRect, depth);

        Assert.InRange(MathF.Abs(back.X - world.X), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(back.Y - world.Y), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(back.Z - world.Z), 0f, 1e-3f);
    }

    [Fact]
    public void AxisScreenDirectionsMatchQuakeConventions()
    {
        var rect = new Rect2D(0f, 0f, 400f, 400f);

        // TopXY: +X goes right (+screen X), +Y goes up (-screen Y)
        var top = new OrthoPaneViewport(RadiantPaneAxis.TopXY, Vector2.Zero, 1f);
        Vector2 topOrigin = top.WorldToScreen(Vector3.Zero, rect);
        Assert.Equal(new Vector2(200f, 200f), topOrigin);
        Assert.True(top.WorldToScreen(new Vector3(64f, 0f, 0f), rect).X > topOrigin.X);
        Assert.True(top.WorldToScreen(new Vector3(0f, 64f, 0f), rect).Y < topOrigin.Y);

        // FrontXZ: +X goes right, +Z goes up
        var front = new OrthoPaneViewport(RadiantPaneAxis.FrontXZ, Vector2.Zero, 1f);
        Vector2 frontOrigin = front.WorldToScreen(Vector3.Zero, rect);
        Assert.True(front.WorldToScreen(new Vector3(64f, 0f, 0f), rect).X > frontOrigin.X);
        Assert.True(front.WorldToScreen(new Vector3(0f, 0f, 64f), rect).Y < frontOrigin.Y);

        // SideYZ: +Y goes right, +Z goes up
        var side = new OrthoPaneViewport(RadiantPaneAxis.SideYZ, Vector2.Zero, 1f);
        Vector2 sideOrigin = side.WorldToScreen(Vector3.Zero, rect);
        Assert.True(side.WorldToScreen(new Vector3(0f, 64f, 0f), rect).X > sideOrigin.X);
        Assert.True(side.WorldToScreen(new Vector3(0f, 0f, 64f), rect).Y < sideOrigin.Y);
    }

    [Fact]
    public void AdaptiveGridDoublesWhenZoomedOutAndSlabFiltersDepth()
    {
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, Vector2.Zero, unitsPerPixel: 16f);
        (float minor, float major) = vp.ComputeAdaptiveGridStep(visualGridSize: 16f, majorInterval: 8, minMinorPixels: 12f);
        Assert.True(minor / vp.UnitsPerPixel >= 12f);
        Assert.Equal(minor * 8f, major);

        vp.SlabMin = 0f;
        vp.SlabMax = 128f;
        Assert.True(vp.IsDepthInSlab(32f, 96f));
        Assert.True(vp.IsDepthInSlab(-32f, 16f));
        Assert.False(vp.IsDepthInSlab(200f, 256f));
        Assert.False(vp.IsDepthInSlab(-128f, -16f));
    }

    // =========================================================================
    //  2. Pan & zoom-toward-cursor invariants
    // =========================================================================

    [Fact]
    public void PanShiftsProjectedScreenPointsByExactPixelDelta()
    {
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(100f, -50f), unitsPerPixel: 2.5f);
        var worldPt = new Vector3(240f, 80f, 16f);
        Vector2 before = vp.WorldToScreen(worldPt, DefaultRect);

        var deltaPx = new Vector2(73f, -41f);
        vp.Pan(deltaPx);
        Vector2 after = vp.WorldToScreen(worldPt, DefaultRect);

        Assert.InRange(Vector2.Distance(after, before + deltaPx), 0f, 1e-3f);
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.85f)]
    [InlineData(1.25f)]
    [InlineData(2.0f)]
    public void ZoomAtKeepsWorldPointUnderCursorPinned(float factor)
    {
        var vp = new OrthoPaneViewport(RadiantPaneAxis.FrontXZ, new Vector2(-120f, 64f), unitsPerPixel: 2f);
        var cursorScreen = new Vector2(615f, 210f);

        Vector2 worldBefore = vp.ScreenToWorld2D(cursorScreen, DefaultRect);
        vp.ZoomAt(cursorScreen, factor, DefaultRect);
        Vector2 worldAfter = vp.ScreenToWorld2D(cursorScreen, DefaultRect);
        Vector2 projectedBack = vp.World2DToScreen(worldBefore, DefaultRect);

        Assert.InRange(Vector2.Distance(worldBefore, worldAfter), 0f, 1e-3f);
        Assert.InRange(Vector2.Distance(projectedBack, cursorScreen), 0f, 1e-3f);
    }

    [Fact]
    public void WheelZoomAndRmbPanThroughInteractionWorkCleanly()
    {
        (_, VmapEditSession session) = CreateTestSession();
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, Vector2.Zero, unitsPerPixel: 2f);
        var inter = new EditorRadiantInteraction();
        var cursor = new Vector2(220f, 180f);

        Vector2 anchor = vp.ScreenToWorld2D(cursor, DefaultRect);
        RadiantInteractionResult zoomRes = inter.OnMouseWheel(vp, DefaultRect, cursor, wheelSteps: +2);
        Assert.True(zoomRes.Handled);
        Assert.True(vp.UnitsPerPixel < 2f);
        Assert.InRange(Vector2.Distance(anchor, vp.ScreenToWorld2D(cursor, DefaultRect)), 0f, 1e-3f);

        // RMB pan
        Vector2 centerBefore = vp.Center;
        inter.OnMouseDown(session, vp, DefaultRect, cursor, RadiantMouseButton.Right);
        Assert.Equal(RadiantDragMode.Pan, inter.DragMode);
        inter.OnMouseMove(session, vp, DefaultRect, cursor + new Vector2(40f, 20f), new Vector2(40f, 20f));
        Assert.NotEqual(centerBefore, vp.Center);
        inter.OnMouseUp(session, vp, DefaultRect, cursor + new Vector2(40f, 20f), RadiantMouseButton.Right);
        Assert.Equal(RadiantDragMode.None, inter.DragMode);
    }

    // =========================================================================
    //  3. Plain click select & stacked overlapping cycling
    // =========================================================================

    [Fact]
    public void PlainClickSelectsAndRepeatClicksCycleThroughStackedBrushes()
    {
        // Three stacked brushes sharing the same XY footprint at Z = [0..64], [128..192], [256..320]
        (_, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)),     // Brush #1 (lowest)
            (new Vector3(0f, 0f, 128f), new Vector3(128f, 128f, 192f)), // Brush #2 (middle)
            (new Vector3(0f, 0f, 256f), new Vector3(128f, 128f, 320f))); // Brush #3 (topmost in TopXY)

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction();
        Vector2 clickPt = vp.WorldToScreen(new Vector3(64f, 64f, 0f), DefaultRect);

        // Click 1 -> Brush #3 (highest Z, closest to TopXY viewer)
        Click(inter, session, vp, clickPt);
        Assert.Single(session.Selection);
        Assert.Equal(3, session.Selection[0].BrushId);
        Assert.Contains("1 of 3", inter.LastStatus.Message);

        // Click 2 at same spot -> Brush #2
        Click(inter, session, vp, clickPt);
        Assert.Single(session.Selection);
        Assert.Equal(2, session.Selection[0].BrushId);
        Assert.Contains("2 of 3", inter.LastStatus.Message);

        // Click 3 at same spot -> Brush #1
        Click(inter, session, vp, clickPt);
        Assert.Single(session.Selection);
        Assert.Equal(1, session.Selection[0].BrushId);

        // Click 4 wraps back to Brush #3
        Click(inter, session, vp, clickPt);
        Assert.Single(session.Selection);
        Assert.Equal(3, session.Selection[0].BrushId);

        // Click in empty space clears selection
        Vector2 emptyPt = vp.WorldToScreen(new Vector3(-200f, -200f, 0f), DefaultRect);
        Click(inter, session, vp, emptyPt);
        Assert.Empty(session.Selection);
    }

    [Fact]
    public void PickingHonorsVmapVisibilityAndEntitySelection()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));

        var spawn = new VmapEntity { Id = 2, ClassName = "info_player_deathmatch" };
        spawn.Fields["classname"] = "info_player_deathmatch";
        spawn.SetOrigin(new Vector3(256f, 64f, 32f));
        doc.Entities.Add(spawn);

        var vis = new VmapVisibility();
        vis.HiddenBrushIds.Add(1);

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(128f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction();

        // Hidden brush cannot be picked
        Vector2 brushPt = vp.WorldToScreen(new Vector3(64f, 64f, 32f), DefaultRect);
        Click(inter, session, vp, brushPt, visibility: vis);
        Assert.Empty(session.Selection);

        // Point entity can be picked
        Vector2 entPt = vp.WorldToScreen(new Vector3(256f, 64f, 32f), DefaultRect);
        Click(inter, session, vp, entPt, visibility: vis);
        Assert.Single(session.Selection);
        Assert.Equal(VmapSelectionKind.Entity, session.Selection[0].Kind);
        Assert.Equal(2, session.Selection[0].EntityId);
    }

    // =========================================================================
    //  4. Shift+Click multi-select
    // =========================================================================

    [Fact]
    public void ShiftClickAddsAndTogglesSelection()
    {
        (_, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(64f, 64f, 64f)),
            (new Vector3(128f, 0f, 0f), new Vector3(192f, 64f, 64f)));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(96f, 32f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction();

        Vector2 p1 = vp.WorldToScreen(new Vector3(32f, 32f, 32f), DefaultRect);
        Vector2 p2 = vp.WorldToScreen(new Vector3(160f, 32f, 32f), DefaultRect);

        Click(inter, session, vp, p1);
        Assert.Equal(new[] { 1 }, session.SelectedBrushIds());

        Click(inter, session, vp, p2, new RadiantModifiers(Shift: true));
        Assert.Equal(new[] { 1, 2 }, session.SelectedBrushIds());

        // Shift+click Brush #1 again toggles it off
        Click(inter, session, vp, p1, new RadiantModifiers(Shift: true));
        Assert.Equal(new[] { 2 }, session.SelectedBrushIds());
    }

    // =========================================================================
    //  5. Drag empty space creates grid-snapped brush via AddObjectsOp
    // =========================================================================

    [Fact]
    public void DragEmptySpaceDrawsGridSnappedBrushWithActiveMaterialAndThickness()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession();
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, Vector2.Zero, unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction
        {
            SnapGridSize = 16f,
            GridSnapEnabled = true,
            ActiveMaterial = "textures/test/trim_orange",
            LastBrushThickness = 96f,
            LastBrushDepthMin = 32f,
        };

        Vector2 startScreen = vp.WorldToScreen(new Vector3(5f, 3f, 0f), DefaultRect);       // snaps to (0, 0)
        Vector2 endScreen = vp.WorldToScreen(new Vector3(131f, 62f, 0f), DefaultRect);      // snaps to (128, 64)

        RadiantInteractionResult res = Drag(inter, session, vp, startScreen, endScreen);

        AddObjectsOp addOp = Assert.IsType<AddObjectsOp>(res.CommittedOp);
        Assert.Single(addOp.CreatedBrushIds);
        Assert.Single(doc.Brushes);
        Assert.Single(session.Selection);
        Assert.Equal(addOp.CreatedBrushIds[0], session.Selection[0].BrushId);

        VmapBrush created = doc.Brushes[0];
        Assert.True(VmapWinding.TryGetBounds(created, out Vector3 mins, out Vector3 maxs));
        Assert.Equal(new Vector3(0f, 0f, 32f), mins);
        Assert.Equal(new Vector3(128f, 64f, 128f), maxs);
        Assert.All(created.Faces, f => Assert.Equal("textures/test/trim_orange", f.Material));

        // Undo removes the created brush cleanly
        Assert.True(session.Undo());
        Assert.Empty(doc.Brushes);
    }

    [Fact]
    public void ZeroAreaBrushDragRefusesCleanlyWithoutMutatingDocument()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession();
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, Vector2.Zero, unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { SnapGridSize = 64f, GridSnapEnabled = true };

        Vector2 a = vp.WorldToScreen(new Vector3(0f, 0f, 0f), DefaultRect);
        Vector2 b = vp.WorldToScreen(new Vector3(10f, 0f, 0f), DefaultRect); // >4px drag, but snaps back to (0, 0)

        RadiantInteractionResult res = Drag(inter, session, vp, a, b);
        Assert.Null(res.CommittedOp);
        Assert.True(res.Status.IsRefusal);
        Assert.Empty(doc.Brushes);
    }

    // =========================================================================
    //  6. Drag inside selection moves selection via MoveSelectionOp
    // =========================================================================

    [Fact]
    public void DragInsideSelectionMovesBrushGridSnappedViaMoveSelectionOp()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { SnapGridSize = 16f, GridSnapEnabled = true };

        Vector2 startScreen = vp.WorldToScreen(new Vector3(64f, 64f, 0f), DefaultRect);
        Vector2 endScreen = vp.WorldToScreen(new Vector3(130f, 30f, 0f), DefaultRect); // raw (+66, -34) -> snaps (+64, -32)

        RadiantInteractionResult res = Drag(inter, session, vp, startScreen, endScreen);

        MoveSelectionOp moveOp = Assert.IsType<MoveSelectionOp>(res.CommittedOp);
        Assert.Equal(new Vector3(64f, -32f, 0f), moveOp.Delta);

        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        Assert.Equal(new Vector3(64f, -32f, 0f), mins);
        Assert.Equal(new Vector3(192f, 96f, 64f), maxs);

        // Verify wire serialization round-trip of MoveSelectionOp
        string? wire = VmapOpWire.Serialize(moveOp);
        Assert.NotNull(wire);
        Assert.StartsWith("movesel ", wire!);
        MoveSelectionOp decoded = Assert.IsType<MoveSelectionOp>(VmapOpWire.Deserialize(wire!, doc));
        Assert.Equal(moveOp.Delta, decoded.Delta);
        Assert.Equal(moveOp.TextureLock, decoded.TextureLock);

        // Undo restores exact original coordinates
        Assert.True(session.Undo());
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out mins, out maxs));
        Assert.Equal(new Vector3(0f, 0f, 0f), mins);
        Assert.Equal(new Vector3(128f, 128f, 64f), maxs);
    }

    // =========================================================================
    //  7. Drag outside selection stretches nearest edge or corner
    // =========================================================================

    [Fact]
    public void DragOutsideEastFaceStretchesEastEdgeKeepingWestAnchored()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { SnapGridSize = 16f, GridSnapEnabled = true };

        // Start outside East (+X) of selection [0..128], drag +64u East
        Vector2 startOutsideEast = vp.WorldToScreen(new Vector3(160f, 64f, 0f), DefaultRect);
        Vector2 endEast = vp.WorldToScreen(new Vector3(224f, 64f, 0f), DefaultRect);

        RadiantInteractionResult res = Drag(inter, session, vp, startOutsideEast, endEast);
        Assert.IsType<ScaleSelectionOp>(res.CommittedOp);

        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        Assert.InRange(MathF.Abs(mins.X - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.X - 192f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(mins.Y - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.Y - 128f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(mins.Z - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.Z - 64f), 0f, 1e-2f);
    }

    [Fact]
    public void DragOutsideNorthEastCornerStretchesBothAxesKeepingSouthWestAnchored()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 64f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 32f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { SnapGridSize = 16f, GridSnapEnabled = true };

        Vector2 startNE = vp.WorldToScreen(new Vector3(160f, 96f, 0f), DefaultRect);
        Vector2 endNE = vp.WorldToScreen(new Vector3(224f, 128f, 0f), DefaultRect); // +64 X, +32 Y

        RadiantInteractionResult res = Drag(inter, session, vp, startNE, endNE);
        Assert.IsType<ScaleSelectionOp>(res.CommittedOp);

        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        Assert.InRange(MathF.Abs(mins.X - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(mins.Y - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.X - 192f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.Y - 96f), 0f, 1e-2f);
    }

    [Fact]
    public void DragOutsideTopFaceInFrontViewStretchesHeight()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.FrontXZ, new Vector2(64f, 32f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { SnapGridSize = 16f, GridSnapEnabled = true };

        Vector2 startAboveTop = vp.WorldToScreen(new Vector3(64f, 0f, 96f), DefaultRect);
        Vector2 endAboveTop = vp.WorldToScreen(new Vector3(64f, 0f, 160f), DefaultRect); // +64 Z

        RadiantInteractionResult res = Drag(inter, session, vp, startAboveTop, endAboveTop);
        Assert.IsType<ScaleSelectionOp>(res.CommittedOp);

        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        Assert.InRange(MathF.Abs(mins.Z - 0f), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(maxs.Z - 128f), 0f, 1e-2f);
    }

    // =========================================================================
    //  8. Hover action preview (pre-drag cursor & plain-English status line)
    // =========================================================================

    [Fact]
    public void HoverActionPreviewPredictsCreateMoveStretchAndRefusalsBeforeMouseDown()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction();

        // 1) Nothing selected, hovering empty space => CreateBrush
        RadiantHoverPreview emptyHover = inter.HoverActionPreview(
            session, vp, DefaultRect, vp.WorldToScreen(new Vector3(-128f, -128f, 0f), DefaultRect));
        Assert.Equal(RadiantDragMode.CreateBrush, emptyHover.PredictedDragMode);
        Assert.Equal(RadiantCursorHint.Crosshair, emptyHover.Cursor);
        Assert.Contains("Drag to draw new brush", emptyHover.Status.Message);

        // 2) Brush selected: inside => MoveSelection
        session.Select(VmapSelection.OfBrush(1));
        RadiantHoverPreview insideHover = inter.HoverActionPreview(
            session, vp, DefaultRect, vp.WorldToScreen(new Vector3(64f, 64f, 0f), DefaultRect));
        Assert.Equal(RadiantDragMode.MoveSelection, insideHover.PredictedDragMode);
        Assert.Equal(RadiantCursorHint.Move, insideHover.Cursor);
        Assert.Equal("Drag to move selection", insideHover.Status.Message);

        // 3) Outside East => StretchEdge PosU
        RadiantHoverPreview eastHover = inter.HoverActionPreview(
            session, vp, DefaultRect, vp.WorldToScreen(new Vector3(192f, 64f, 0f), DefaultRect));
        Assert.Equal(RadiantDragMode.StretchEdge, eastHover.PredictedDragMode);
        Assert.Equal(RadiantStretchHandle.PosU, eastHover.StretchHandle);
        Assert.Equal(RadiantCursorHint.ResizeH, eastHover.Cursor);
        Assert.Equal("Drag to stretch East face", eastHover.Status.Message);

        // 4) Outside North-East => StretchCorner PosUPosV
        RadiantHoverPreview neHover = inter.HoverActionPreview(
            session, vp, DefaultRect, vp.WorldToScreen(new Vector3(192f, 192f, 0f), DefaultRect));
        Assert.Equal(RadiantDragMode.StretchCorner, neHover.PredictedDragMode);
        Assert.Equal(RadiantStretchHandle.PosUPosV, neHover.StretchHandle);
        Assert.Equal(RadiantCursorHint.ResizeDiagNESW, neHover.Cursor);
        Assert.Equal("Drag to stretch North-East corner", neHover.Status.Message);

        // 5) Single point entity selected, hovering outside => clear stretch refusal
        var ent = new VmapEntity { Id = 2, ClassName = "info_player_deathmatch" };
        ent.Fields["classname"] = "info_player_deathmatch";
        ent.SetOrigin(new Vector3(64f, 64f, 32f));
        doc.Entities.Add(ent);
        session.Select(VmapSelection.OfEntity(2));

        RadiantHoverPreview entOutside = inter.HoverActionPreview(
            session, vp, DefaultRect, vp.WorldToScreen(new Vector3(192f, 64f, 0f), DefaultRect));
        Assert.True(entOutside.Status.IsRefusal);
        Assert.Contains("Cannot stretch", entOutside.Status.Message);
    }

    // =========================================================================
    //  9. Clip points split brush (X mode)
    // =========================================================================

    [Fact]
    public void TwoClipPointsInOrthoViewSplitSelectedBrushCleanly()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction
        {
            ActiveTool = EditorTool.Clip,
            SnapGridSize = 16f,
            GridSnapEnabled = true,
        };

        // Place vertical cut line at X = 64 from Y = -32 to Y = 160
        Vector2 pt1 = vp.WorldToScreen(new Vector3(64f, -32f, 0f), DefaultRect);
        Vector2 pt2 = vp.WorldToScreen(new Vector3(64f, 160f, 0f), DefaultRect);
        Click(inter, session, vp, pt1);
        Assert.Single(inter.ClipPoints);
        Assert.False(inter.HasPendingClip);

        Click(inter, session, vp, pt2);
        Assert.Equal(2, inter.ClipPoints.Count);
        Assert.True(inter.HasPendingClip);
        Assert.True(inter.TryGetClipPlane(out VmapPlane plane));
        Assert.InRange(MathF.Abs(MathF.Abs(plane.Normal.X) - 1f), 0f, 1e-4f);

        // Commit split keeping both halves
        RadiantInteractionResult clipRes = inter.CommitClip(session, ClipKeep.Both);
        ClipSelectionOp clipOp = Assert.IsType<ClipSelectionOp>(clipRes.CommittedOp);
        Assert.Equal(1, clipOp.ClippedCount);
        Assert.Single(clipOp.CreatedBrushIds);
        Assert.Equal(2, doc.Brushes.Count);
        Assert.Equal(2, session.SelectedBrushIds().Count);
        Assert.Empty(inter.ClipPoints);

        // Both halves are valid closed convex 64×128×64 solids summing to original volume
        float vol0 = VmapWinding.Volume(doc.Brushes[0]);
        float vol1 = VmapWinding.Volume(doc.Brushes[1]);
        Assert.InRange(MathF.Abs(vol0 - 64f * 128f * 64f), 0f, 1f);
        Assert.InRange(MathF.Abs(vol1 - 64f * 128f * 64f), 0f, 1f);
    }

    [Fact]
    public void ClipRefusesWhenNoBrushSelectedOrLineMisses()
    {
        (_, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 128f, 64f)));
        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 64f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { ActiveTool = EditorTool.Clip };

        // No brush selected => refusal
        RadiantInteractionResult noSel = inter.OnMouseDown(session, vp, DefaultRect, vp.WorldToScreen(Vector3.Zero, DefaultRect), RadiantMouseButton.Left);
        Assert.True(noSel.Status.IsRefusal);
        Assert.Contains("Cannot clip", noSel.Status.Message);

        // Brush selected, cut line far outside brush => refusal on commit
        session.Select(VmapSelection.OfBrush(1));
        Click(inter, session, vp, vp.WorldToScreen(new Vector3(512f, 0f, 0f), DefaultRect));
        Click(inter, session, vp, vp.WorldToScreen(new Vector3(512f, 128f, 0f), DefaultRect));

        RadiantInteractionResult missed = inter.CommitClip(session, ClipKeep.Back);
        Assert.Null(missed.CommittedOp);
        Assert.True(missed.Status.IsRefusal);
        Assert.Contains("missed", missed.Status.Message);
    }

    // =========================================================================
    //  10. Rotate & Scale 2D handles + Drag Cancel
    // =========================================================================

    [Fact]
    public void RotateAndScaleHandlesTransformSelectionAndRmbCancelsDrag()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(128f, 64f, 64f)));
        session.Select(VmapSelection.OfBrush(1));

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(64f, 32f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction
        {
            ActiveMode = ToolMode.Rotate,
            RotationSnapDegrees = 15f,
        };

        // Rotate 90 degrees CCW around Z in TopXY: start at (164, 32) (+X from center 64,32), end at (64, 132) (+Y)
        Vector2 rotStart = vp.WorldToScreen(new Vector3(164f, 32f, 0f), DefaultRect);
        Vector2 rotEnd = vp.WorldToScreen(new Vector3(64f, 132f, 0f), DefaultRect);
        RadiantInteractionResult rotRes = Drag(inter, session, vp, rotStart, rotEnd);

        RotateSelectionOp rotOp = Assert.IsType<RotateSelectionOp>(rotRes.CommittedOp);
        Assert.InRange(MathF.Abs(rotOp.Degrees - 90f), 0f, 1e-2f);
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        // After 90° rotation, 128×64 box becomes 64×128
        Assert.InRange(MathF.Abs((maxs.X - mins.X) - 64f), 0f, 1e-1f);
        Assert.InRange(MathF.Abs((maxs.Y - mins.Y) - 128f), 0f, 1e-1f);

        // Scale handle in ToolMode.Scale: scale uniformly 2x from NE corner
        inter.ActiveMode = ToolMode.Scale;
        Vector2 cornerNE = vp.WorldToScreen(new Vector3(maxs.X, maxs.Y, 0f), DefaultRect);
        Vector2 center2 = vp.WorldToScreen((mins + maxs) * 0.5f, DefaultRect);
        Vector2 twiceOut = center2 + (cornerNE - center2) * 2f;
        RadiantInteractionResult scaleRes = Drag(inter, session, vp, cornerNE, twiceOut);

        Assert.IsType<ScaleSelectionOp>(scaleRes.CommittedOp);
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out mins, out maxs));
        Assert.InRange(MathF.Abs((maxs.X - mins.X) - 128f), 0f, 1e-1f);
        Assert.InRange(MathF.Abs((maxs.Y - mins.Y) - 256f), 0f, 1e-1f);

        // RMB mid-drag cancels cleanly without committing
        inter.ActiveMode = ToolMode.Move;
        Vector2 insideStart = vp.WorldToScreen((mins + maxs) * 0.5f, DefaultRect);
        inter.OnMouseDown(session, vp, DefaultRect, insideStart, RadiantMouseButton.Left);
        inter.OnMouseMove(session, vp, DefaultRect, insideStart + new Vector2(64f, 0f), new Vector2(64f, 0f));
        Assert.Equal(RadiantDragMode.MoveSelection, inter.DragMode);

        RadiantInteractionResult cancelRes = inter.OnMouseDown(session, vp, DefaultRect, insideStart + new Vector2(64f, 0f), RadiantMouseButton.Right);
        Assert.Equal(RadiantDragMode.None, inter.DragMode);
        Assert.Contains("cancelled", cancelRes.Status.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    //  11. Layout presets, double-click maximize/restore & single-ortho cycling
    // =========================================================================

    [Fact]
    public void LayoutStatePresetsMaximizeRestoreAndSingleOrthoCyclingWork()
    {
        var layout = new RadiantLayoutState();

        // Default: Quad2x2 shows all 4 panes
        Assert.Equal(RadiantLayoutPreset.Quad2x2, layout.Preset);
        Assert.Equal(4, layout.GetVisiblePanes().Count);
        Assert.False(layout.IsMaximized);

        // Double-click maximize TopXY => only TopXY visible
        Assert.True(layout.ToggleMaximize(RadiantPaneId.TopXY));
        Assert.True(layout.IsMaximized);
        Assert.Equal(new[] { RadiantPaneId.TopXY }, layout.GetVisiblePanes());
        Assert.False(layout.IsPaneVisible(RadiantPaneId.Camera));

        // Double-click TopXY again => restores all 4 panes
        Assert.False(layout.ToggleMaximize(RadiantPaneId.TopXY));
        Assert.False(layout.IsMaximized);
        Assert.Equal(4, layout.GetVisiblePanes().Count);

        // LargeCamera preset shows Camera + TopXY + FrontXZ
        Assert.True(layout.SetPreset(RadiantLayoutPreset.LargeCamera));
        Assert.Equal(new[] { RadiantPaneId.Camera, RadiantPaneId.TopXY, RadiantPaneId.FrontXZ }, layout.GetVisiblePanes());
        Assert.True(layout.HorizontalSplitRatio > 0.5f);

        // SingleOrtho preset shows Camera + 1 cycling ortho axis
        Assert.True(layout.SetPreset(RadiantLayoutPreset.SingleOrtho));
        Assert.Equal(new[] { RadiantPaneId.Camera, RadiantPaneId.TopXY }, layout.GetVisiblePanes());
        Assert.Equal(RadiantPaneAxis.FrontXZ, layout.CycleSingleOrthoAxis());
        Assert.Equal(new[] { RadiantPaneId.Camera, RadiantPaneId.FrontXZ }, layout.GetVisiblePanes());
        Assert.Equal(RadiantPaneAxis.SideYZ, layout.CycleSingleOrthoAxis());
        Assert.Equal(new[] { RadiantPaneId.Camera, RadiantPaneId.SideYZ }, layout.GetVisiblePanes());
        Assert.Equal(RadiantPaneAxis.TopXY, layout.CycleSingleOrthoAxis());

        // Cvar parser accepts both EditorCvarRegistry tokens and friendly aliases
        Assert.Equal(RadiantLayoutPreset.Quad2x2, RadiantLayoutPresetInfo.ParseOrDefault("quad"));
        Assert.Equal(RadiantLayoutPreset.LargeCamera, RadiantLayoutPresetInfo.ParseOrDefault("camera_focus"));
        Assert.Equal(RadiantLayoutPreset.LargeCamera, RadiantLayoutPresetInfo.ParseOrDefault("large_cam"));
        Assert.Equal(RadiantLayoutPreset.SingleOrtho, RadiantLayoutPresetInfo.ParseOrDefault("split"));
        Assert.Equal(RadiantLayoutPreset.SingleOrtho, RadiantLayoutPresetInfo.ParseOrDefault("single_ortho"));
    }

    [Fact]
    public void ClassicShiftClickAndMixedBrushEntityMoveWorkCleanly()
    {
        (VmapDocument doc, VmapEditSession session) = CreateTestSession(
            (new Vector3(0f, 0f, 0f), new Vector3(64f, 64f, 64f)));

        var spawn = new VmapEntity { Id = 2, ClassName = "info_player_deathmatch" };
        spawn.Fields["classname"] = "info_player_deathmatch";
        spawn.SetOrigin(new Vector3(32f, 32f, 80f));
        doc.Entities.Add(spawn);

        var vp = new OrthoPaneViewport(RadiantPaneAxis.TopXY, new Vector2(32f, 32f), unitsPerPixel: 1f);
        var inter = new EditorRadiantInteraction { ClassicShiftClick = true, SnapGridSize = 16f };

        Vector2 centerPt = vp.WorldToScreen(new Vector3(32f, 32f, 0f), DefaultRect);
        // Plain click does not select when ClassicShiftClick is enabled
        Click(inter, session, vp, centerPt);
        Assert.Empty(session.Selection);

        // Shift+click selects under ClassicShiftClick
        Click(inter, session, vp, centerPt, new RadiantModifiers(Shift: true));
        Assert.Single(session.Selection);

        // Select both brush #1 and point entity #2 and drag inside bounds -> single MoveSelectionOp moves both
        session.SetSelection(new[] { VmapSelection.OfBrush(1), VmapSelection.OfEntity(2) });
        inter.ClassicShiftClick = false;
        Vector2 dstPt = vp.WorldToScreen(new Vector3(96f, 64f, 0f), DefaultRect);
        RadiantInteractionResult res = Drag(inter, session, vp, centerPt, dstPt);

        MoveSelectionOp moveOp = Assert.IsType<MoveSelectionOp>(res.CommittedOp);
        Assert.Equal(new Vector3(64f, 32f, 0f), moveOp.Delta);
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out Vector3 mins, out Vector3 maxs));
        Assert.Equal(new Vector3(64f, 32f, 0f), mins);
        Assert.Equal(new Vector3(128f, 96f, 64f), maxs);
        Assert.Equal(new Vector3(96f, 64f, 80f), spawn.Origin());

        // Single undo restores both brush and entity
        Assert.True(session.Undo());
        Assert.Equal(new Vector3(32f, 32f, 80f), spawn.Origin());
        Assert.True(VmapWinding.TryGetBounds(doc.Brushes[0], out mins, out maxs));
        Assert.Equal(new Vector3(0f, 0f, 0f), mins);
    }

    [Fact]
    public void FrameBoundsCentersAndFitsBoxInsideRect()
    {
        var vp = new OrthoPaneViewport(RadiantPaneAxis.SideYZ, Vector2.Zero, unitsPerPixel: 10f);
        vp.FrameBounds(new Vector3(0f, 100f, 50f), new Vector3(128f, 500f, 250f), DefaultRect);

        Assert.Equal(new Vector2(300f, 150f), vp.Center);
        Vector2 pLo = vp.WorldToScreen(new Vector3(0f, 100f, 50f), DefaultRect);
        Vector2 pHi = vp.WorldToScreen(new Vector3(128f, 500f, 250f), DefaultRect);
        Assert.True(DefaultRect.Contains(pLo));
        Assert.True(DefaultRect.Contains(pHi));
    }

    // =========================================================================
    //  Helpers
    // =========================================================================

    private static RadiantInteractionResult Click(
        EditorRadiantInteraction inter,
        VmapEditSession session,
        OrthoPaneViewport vp,
        Vector2 screenPos,
        RadiantModifiers mods = default,
        VmapVisibility? visibility = null)
    {
        inter.OnMouseDown(session, vp, DefaultRect, screenPos, RadiantMouseButton.Left, mods, visibility);
        return inter.OnMouseUp(session, vp, DefaultRect, screenPos, RadiantMouseButton.Left, mods, visibility);
    }

    private static RadiantInteractionResult Drag(
        EditorRadiantInteraction inter,
        VmapEditSession session,
        OrthoPaneViewport vp,
        Vector2 startPos,
        Vector2 endPos,
        RadiantModifiers mods = default,
        VmapVisibility? visibility = null)
    {
        inter.OnMouseDown(session, vp, DefaultRect, startPos, RadiantMouseButton.Left, mods, visibility);
        Vector2 mid = (startPos + endPos) * 0.5f;
        inter.OnMouseMove(session, vp, DefaultRect, mid, mid - startPos, mods, visibility);
        inter.OnMouseMove(session, vp, DefaultRect, endPos, endPos - mid, mods, visibility);
        return inter.OnMouseUp(session, vp, DefaultRect, endPos, RadiantMouseButton.Left, mods, visibility);
    }
}
