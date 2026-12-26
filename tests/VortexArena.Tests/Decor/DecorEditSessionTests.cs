using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>What the mouse does to decorations, from the press to the stored edit.</summary>
public sealed class DecorEditSessionTests
{
    /// <summary>The editor around a session: applies ops, shows the outcome and counts steps of undo.</summary>
    private sealed class Editor
    {
        public readonly DecorHandEditTests.Scene Scene = new();
        public readonly DecorWorkspaceState State = new();
        public readonly DecorEditSession Edit;
        public int Ops, Solves;
        private readonly VmapPickIndex _index = new();

        // The brush strews at random, and now and then leaves gaps that a second stroke fills. A fixed seed
        // gives every run the same pieces.
        public Editor()
        {
            _index.EnsureBuilt(Scene.Doc, 0);
            Edit = new(State, (o, d, far) => DecorEditSession.Trace(_index, o, d, far), new Random(1)) { Commit = Apply };
            Edit.SetContext(Scene.Doc, Scene.Shown, Scene.Map);
        }

        private bool Apply(IVmapOp op)
        {
            if (!op.Apply(Scene.Doc)) return false;
            Ops++;
            if (DecorSolver.TryApplyHandEdits(Scene.Shown, Scene.Recipe, out var now)) Scene.Shown = now;
            else { Solves++; Scene.Shown = Scene.Solve(); }
            Edit.SetContext(Scene.Doc, Scene.Shown, Scene.Map);
            return true;
        }

        public static DecorPointer At(Vector3 from, Vector3 to, bool extend = false, bool copy = false) => new(from, Vector3.Normalize(to - from), extend, copy);

        /// <summary>A piece that can be pointed at from a little way off, and that view of it.</summary>
        public (DecorSolvedPiece Piece, DecorPointer View) Visible(Func<DecorSolvedPiece, bool> which, float away = 90)
        {
            foreach (var piece in Scene.Shown.Pieces.Where(which))
            {
                var middle = (piece.BoundsMin + piece.BoundsMax) / 2;
                var view = At(piece.AnchorPos + piece.AnchorNormal * away + new Vector3(3, 5, 7), middle);
                Edit.Point(view);
                if (Edit.Hover == piece.PieceId) return (piece, view);
            }
            throw new InvalidOperationException("No such piece can be seen.");
        }

        public void Drag(DecorPointer from, DecorPointer to)
        {
            Edit.Press(from);
            for (int i = 1; i <= 4; i++)
                Edit.Point(to with { Direction = Vector3.Normalize(Vector3.Lerp(from.Direction, to.Direction, i / 4f)), Origin = Vector3.Lerp(from.Origin, to.Origin, i / 4f) });
            Edit.Release();
        }
    }

    private static bool Loose(DecorSolvedPiece p) => DecorHandEdits.IsMovable(p);
    private static bool OnFloor(DecorSolvedPiece p) => Loose(p) && p.AnchorNormal.Z > .9f && DecorSolver.MountOf(p.ProfileOrModuleId) == DecorMount.Floor;

    // A clear stretch of floor in the middle of the first room.
    private static readonly Vector3 Eye = new(300, 220, 150), Floor = new(280, 215, 0);

    [Fact]
    public void ClickingSelectsAndDeleteRemoves()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(Loose);
        e.Edit.Press(view);
        e.Edit.Release();
        Assert.Equal([piece.PieceId], e.Edit.Selection);
        Assert.Equal(piece.PieceId, e.State.SelectedPieceId);
        Assert.Equal(0, e.Ops);

        Assert.True(e.Edit.DeleteSelection());
        Assert.Equal(1, e.Ops);
        Assert.Empty(e.Edit.Selection);
        Assert.DoesNotContain(e.Scene.Shown.Pieces, p => p.PieceId == piece.PieceId);
    }

    [Fact]
    public void ExtendAddsToTheSelectionAndAPlainClickNarrowsIt()
    {
        var e = new Editor();
        var (first, a) = e.Visible(Loose);
        var (second, b) = e.Visible(p => Loose(p) && p != first);
        e.Edit.Press(a); e.Edit.Release();
        e.Edit.Press(b with { Extend = true }); e.Edit.Release();
        Assert.Equal([first.PieceId, second.PieceId], e.Edit.Selection);
        e.Edit.Press(b); e.Edit.Release();
        Assert.Equal([second.PieceId], e.Edit.Selection);
        e.Edit.Press(b with { Extend = true }); e.Edit.Release();
        Assert.Empty(e.Edit.Selection);
    }

    [Fact]
    public void DraggingMovesAPieceAlongTheFloorInOneStep()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Edit.Press(view);
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.Contains(piece.PieceId, e.Edit.Lifted);
        Assert.False(Assert.Single(e.Edit.Ghosts).Blocked);
        Assert.Equal(0, e.Ops);
        e.Edit.Release();
        Assert.Equal(1, e.Ops);
        Assert.Empty(e.Edit.Lifted);
        Assert.Empty(e.Edit.Ghosts);
        Assert.Equal([piece.PieceId], e.Edit.Selection);
        var now = Assert.Single(e.Scene.Shown.Pieces, p => p.PieceId == piece.PieceId);
        Assert.True(Vector2.Distance(new(now.AnchorPos.X, now.AnchorPos.Y), new(Floor.X, Floor.Y)) < 40, $"{now.AnchorPos}");
        Assert.Equal(piece.AnchorPos.Z, now.AnchorPos.Z, 1f);
    }

    [Fact]
    public void AFloorPieceDroppedOnAWallGoesBack()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Edit.Press(view);
        e.Edit.Point(Editor.At(Eye, new Vector3(300, 0, 200)));
        Assert.True(Assert.Single(e.Edit.Ghosts).Blocked);
        Assert.Contains("floors", e.Edit.Hint);
        e.Edit.Release();
        Assert.Equal(0, e.Ops);
        Assert.Contains(piece, e.Scene.Shown.Pieces);
    }

    [Fact]
    public void EscapePutsADraggedPieceBack()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Edit.Press(view);
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.True(e.Edit.Cancel());
        e.Edit.Release();
        Assert.Equal(0, e.Ops);
        Assert.Empty(e.Edit.Lifted);
        Assert.Equal([piece.PieceId], e.Edit.Selection);
        Assert.True(e.Edit.Cancel());
        Assert.Empty(e.Edit.Selection);
        Assert.False(e.Edit.Cancel());
    }

    [Fact]
    public void DraggingWithAltLeavesTheOriginal()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Drag(view with { Duplicate = true }, Editor.At(Eye, Floor));
        Assert.Equal(1, e.Ops);
        Assert.Contains(piece, e.Scene.Shown.Pieces);
        string copy = Assert.Single(e.Edit.Selection);
        Assert.True(DecorPlacedPiece.IsPlacedId(copy));
        Assert.Equal(piece.ProfileOrModuleId, e.Edit.PieceOf(copy)?.ProfileOrModuleId);
    }

    [Fact]
    public void SeveralPiecesKeepTheirArrangement()
    {
        var e = new Editor();
        e.Edit.Kit = "barrel_cyl";
        foreach (var at in new[] { Floor, Floor + new Vector3(0, 60, 0) })
        {
            e.Edit.Press(Editor.At(Eye, at));
            e.Edit.Release();
        }
        Assert.Equal(2, e.Ops);
        var added = e.Scene.Recipe.PlacedPieces.Select(p => p.Id).ToArray();
        var apart = e.Scene.Recipe.PlacedPieces[1].Position - e.Scene.Recipe.PlacedPieces[0].Position;
        e.Edit.Tool = DecorEditTool.Select;
        e.Edit.Select(added[0]);
        e.Edit.Select(added[1], extend: true);
        var top = e.Edit.PieceOf(added[1])!;
        e.Drag(Editor.At(Eye, (top.BoundsMin + top.BoundsMax) / 2), Editor.At(Eye, Floor + new Vector3(110, 0, 0)));
        Assert.Equal(3, e.Ops);
        var placed = e.Scene.Recipe.PlacedPieces;
        Assert.True(Vector3.Distance(apart, placed[1].Position - placed[0].Position) < .1f);
        Assert.True(placed[0].Position.X > Floor.X + 40);
    }

    [Fact]
    public void TheWheelTurnsAndResizesInOneStepOfUndo()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        Assert.False(e.Edit.Wheel(1, resize: false));
        e.Edit.Press(view); e.Edit.Release();
        e.Edit.Tick(1);
        for (int i = 0; i < 3; i++) Assert.True(e.Edit.Wheel(1, resize: false));
        Assert.True(e.Edit.Wheel(2, resize: true));
        e.Edit.Tick(1.1);
        Assert.Equal(0, e.Ops);
        Assert.Single(e.Edit.Ghosts);
        e.Edit.Tick(2);
        Assert.Equal(1, e.Ops);
        var pose = e.Scene.Pose(piece.PieceId);
        Assert.Equal(45, pose.Turn, .01f);
        Assert.Equal(1.21f, pose.Scale, .01f);
        Assert.True(e.Edit.ResetSelection());
        Assert.Equal(1, e.Scene.Pose(piece.PieceId).Scale);
    }

    [Fact]
    public void AddingFollowsThePointerAndPlacesARow()
    {
        var e = new Editor();
        e.Edit.Kit = "fern_cluster";
        Assert.Equal(DecorEditTool.Add, e.Edit.Tool);
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.False(Assert.Single(e.Edit.Ghosts).Blocked);
        string shape = e.Edit.Ghosts[0].Piece.Mesh.ComputeGeometryHash();
        e.Edit.Point(Editor.At(Eye, new Vector3(300, 0, 200)));
        Assert.True(Assert.Single(e.Edit.Ghosts).Blocked);
        e.Edit.Press(Editor.At(Eye, Floor));
        for (int y = 0; y <= 150; y += 5) e.Edit.Point(Editor.At(Eye, Floor + new Vector3(0, y, 0)));
        e.Edit.Release();
        Assert.Equal(1, e.Ops);
        Assert.InRange(e.Scene.Recipe.PlacedPieces.Count, 2, 9);
        // What was under the pointer is what was placed.
        Assert.Equal(shape, e.Edit.PieceOf(e.Scene.Recipe.PlacedPieces[0].Id)?.Mesh.ComputeGeometryHash());
        Assert.True(e.Scene.Recipe.PlacedPieces.Select(p => p.Seed).Distinct().Count() > 1);
        Assert.True(e.Edit.Cancel());
        Assert.Equal(DecorEditTool.Select, e.Edit.Tool);
    }

    [Fact]
    public void TheEraserTakesAWholeStrokeInOneStep()
    {
        var e = new Editor();
        e.Edit.Kit = "grass_tuft";
        e.Edit.Press(Editor.At(Eye, Floor));
        for (int y = 0; y <= 100; y += 5) e.Edit.Point(Editor.At(Eye, Floor + new Vector3(0, y, 0)));
        e.Edit.Release();
        e.Edit.Kit = "barrel_cyl";
        e.Edit.Press(Editor.At(Eye, Floor + new Vector3(20, 40, 0)));
        e.Edit.Release();
        Assert.True(e.Scene.Recipe.PlacedPieces.Count > 2);

        e.Edit.Tool = DecorEditTool.Erase;
        e.Edit.EraseSameKind = true;
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.NotEmpty(e.Edit.Marked);
        int ops = e.Ops, there = e.Scene.Shown.Pieces.Count;
        e.Drag(Editor.At(Eye, Floor), Editor.At(Eye, Floor + new Vector3(0, 110, 0)));
        Assert.Equal(ops + 1, e.Ops);
        Assert.True(e.Scene.Shown.Pieces.Count < there);
        Assert.Contains(e.Scene.Recipe.PlacedPieces, p => p.KitId == "barrel_cyl");
    }

    [Fact]
    public void APaintStrokeIsOneStep()
    {
        var e = new Editor();
        e.Edit.Tool = DecorEditTool.Paint;
        e.Edit.Mask = DecorMaskBrushKind.Moss;
        e.State.MaskBrushRadius = 32;
        e.Edit.Press(Editor.At(Eye, Floor));
        for (int y = 0; y <= 100; y += 5) e.Edit.Point(Editor.At(Eye, Floor + new Vector3(0, y, 0)));
        Assert.True(e.Edit.Stroke.Count > 2);
        e.Edit.Release();
        Assert.Equal(1, e.Ops);
        Assert.True(e.Scene.Recipe.PaintedMasks.Count > 2);
        Assert.All(e.Scene.Recipe.PaintedMasks, m => Assert.Equal("moss", m.Channel));
    }

    [Fact]
    public void AQuickStrokeSkipsNothing()
    {
        var e = new Editor();
        var (from, to) = (Editor.At(Eye, Floor), Editor.At(Eye, Floor + new Vector3(0, 110, 0)));
        // One frame saw all of it.
        void Stroke() { e.Edit.Press(from); e.Edit.Point(to); e.Edit.Release(); }
        e.Edit.Kit = "grass_tuft";
        Stroke();
        Assert.True(e.Scene.Recipe.PlacedPieces.Count > 3);

        e.Edit.Tool = DecorEditTool.Paint;
        e.Edit.Mask = DecorMaskBrushKind.Moss;
        e.State.MaskBrushRadius = 32;
        Stroke();
        Assert.True(e.Scene.Recipe.PaintedMasks.Count > 3);

        e.Edit.Tool = DecorEditTool.Erase;
        e.Edit.EraseRadius = 16;
        Stroke();
        Assert.Empty(e.Scene.Recipe.PlacedPieces);
    }

    [Fact]
    public void SpreadingFillsTheBrushAndStopsWhenItIsFull()
    {
        var e = new Editor();
        e.Edit.Kit = "grass_tuft";
        e.Edit.Spread = 70;
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.Equal(70, e.Edit.Brush?.Radius);
        void Rub()
        {
            e.Edit.Press(Editor.At(Eye, Floor));
            for (int i = 0; i < 30; i++) e.Edit.Point(Editor.At(Eye, Floor + new Vector3(0, i % 2, 0)));
            e.Edit.Release();
        }
        Rub();
        Assert.Equal(1, e.Ops);
        var placed = e.Scene.Recipe.PlacedPieces;
        int first = placed.Count;
        Assert.True(first > 4, $"{first}");
        Assert.All(placed, p => Assert.InRange(Vector3.Distance(p.Position, Floor), 0, 73));
        Assert.All(placed, p => Assert.Equal(0, p.Position.Z, 1f));
        Assert.All(placed, p => Assert.DoesNotContain(placed, q => q != p && Vector3.Distance(p.Position, q.Position) < 18));
        // Over the same place again there is little room left.
        Rub();
        Assert.True(placed.Count <= first + 4, $"{first} then {placed.Count}");

        Assert.True(e.Edit.Wheel(1, resize: false));
        Assert.Equal(77, e.Edit.Spread, .1f);
        e.Edit.Spread = 0;
        Assert.Null(e.Edit.Brush);
        // On a wall there is no place for grass.
        e.Edit.Spread = 70;
        int ops = e.Ops;
        e.Edit.Press(Editor.At(Eye, new Vector3(300, 0, 200)));
        e.Edit.Release();
        Assert.Equal(ops, e.Ops);
    }

    [Fact]
    public void PaintedWearShowsOnTheFloorAndOnlyThere()
    {
        var e = new Editor();
        DecorSolvedSurface Ground() => e.Scene.Shown.Surfaces.First(s => s.SurfaceRole == SurfaceRole.Floor && s.BlendMaskRgba != null &&
            e.Scene.Map.Surfaces.First(r => r.Id == s.SurfaceRunId) is var run && run.BoundsMin.X < Floor.X && run.BoundsMax.X > Floor.X &&
            run.BoundsMin.Y < Floor.Y && run.BoundsMax.Y > Floor.Y);
        static double Share(DecorSolvedSurface s) => Enumerable.Range(0, s.MaskRes * s.MaskRes).Average(i => s.BlendMaskRgba![i * 4 + 1] > 130 ? 1.0 : 0);
        static float Layer(DecorSolvedSurface s) => s.ResolvedMaterial.OverlayLayers
            .Where(l => l.Channel is WeatheringChannel.Wear or WeatheringChannel.Rust).Select(l => l.Strength).DefaultIfEmpty(1).Max();
        // What the wear layer covers away from the brush, which paint must leave as it was.
        static double Generated(DecorSolvedSurface s) => Layer(s) * Enumerable.Range(0, s.MaskRes).Min(i => s.BlendMaskRgba![i * 4 + 1]);
        double before = Share(Ground()), quiet = Generated(Ground());
        e.Edit.Tool = DecorEditTool.Paint;
        e.Edit.Mask = DecorMaskBrushKind.Wear;
        e.State.MaskBrushRadius = 64;
        e.State.MaskBrushStrength = .8f;
        e.Edit.Press(Editor.At(Eye, Floor));
        e.Edit.Release();
        double after = Share(Ground());
        Assert.InRange(after - before, .001, .3);
        Assert.InRange(Layer(Ground()), .84f, 1);
        Assert.InRange(Generated(Ground()), quiet - 3, quiet + 3);
    }

    [Fact]
    public void KeepingAPlaceClearTakesOutWhatReachesIntoItAtOnce()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(Loose);
        var others = e.Scene.Shown.Pieces.Select(p => p.PieceId).ToHashSet();
        e.Edit.Tool = DecorEditTool.Paint;
        e.Edit.Mask = DecorMaskBrushKind.NoDecoration;
        Assert.False(e.Edit.MaskHasStrength);
        // Paint at the far end of the piece, not at the point it hangs from.
        e.State.MaskBrushStrength = .1f;
        var op = DecorWorkspaceModel.BuildPaintDecorMaskOp(e.Scene.Doc, DecorMaskBrushKind.NoDecoration,
            piece.Mesh.Vertices.MaxBy(v => Vector3.DistanceSquared(v, piece.AnchorPos)),
            16, 1, piece.RoomId);
        var before = e.Scene.Shown;
        Assert.True(DecorSolver.TryApplyHandEdits(before, op.NewState.Recipe, out var after));
        Assert.DoesNotContain(after!.Pieces, p => p.PieceId == piece.PieceId);
        Assert.All(before.Pieces.Where(p => !DecorHandEdits.IsMovable(p)), p => Assert.Contains(p, after.Pieces));
        // And back again without a new solve.
        Assert.True(DecorSolver.TryApplyHandEdits(after, e.Scene.Doc.Decor.Recipe, out var back));
        Assert.Equal(others, back!.Pieces.Select(p => p.PieceId).ToHashSet());
        e.Edit.Press(view);
        e.Edit.Release();
        Assert.All(e.Scene.Doc.Decor.Recipe.PaintedMasks, m => Assert.Equal(1, m.Strength));
    }

    [Fact]
    public void PaintingGoesOnWhileTheStyleCatchesUp()
    {
        var e = new Editor();
        var shown = e.Scene.Shown;
        e.Edit.Tool = DecorEditTool.Paint;
        e.Edit.Mask = DecorMaskBrushKind.Moss;
        IVmapOp? op = null;
        e.Edit.Commit = o => { op = o; return true; };
        void Dab(Vector3 at) { e.Edit.Press(Editor.At(Eye, at)); e.Edit.Release(); }
        Dab(Floor);
        Assert.NotNull(op);
        op = null;
        e.Edit.SetContext(e.Scene.Doc, null, e.Scene.Map, generating: true);
        Assert.Single(e.Edit.Painted);
        Dab(Floor + new Vector3(0, 90, 0));
        Assert.NotNull(op);
        Assert.Equal(2, e.Edit.Painted.Count);
        // A stroke that is given up leaves no mark.
        e.Edit.Press(Editor.At(Eye, Floor));
        Assert.Equal(3, e.Edit.Painted.Count);
        e.Edit.Cancel();
        Assert.Equal(2, e.Edit.Painted.Count);
        e.Edit.SetContext(e.Scene.Doc, shown, e.Scene.Map);
        Assert.Empty(e.Edit.Painted);
        // Nothing else works before there is something to edit.
        e.Edit.SetContext(e.Scene.Doc, null, e.Scene.Map, generating: true);
        e.Edit.Tool = DecorEditTool.Erase;
        e.Edit.Press(Editor.At(Eye, Floor));
        Assert.False(e.Edit.IsBusy);
    }

    [Fact]
    public void WallModulesAreSelectedAndRemovedButNotDragged()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(p => !Loose(p));
        e.Edit.Press(view);
        e.Edit.Point(Editor.At(Eye, Floor));
        Assert.Empty(e.Edit.Ghosts);
        Assert.NotNull(e.Edit.Hint);
        e.Edit.Release();
        Assert.Equal(0, e.Ops);
        Assert.Equal([piece.PieceId], e.Edit.Selection);
        Assert.True(e.Edit.DeleteSelection());
        Assert.DoesNotContain(e.Scene.Shown.Pieces, p => p.PieceId == piece.PieceId);
    }

    [Fact]
    public void AnotherShapeStaysSelectedAndInPlace()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Edit.Press(view); e.Edit.Release();
        Assert.True(e.Edit.ReshapeSelection());
        var now = e.Edit.PieceOf(Assert.Single(e.Edit.Selection))!;
        Assert.NotEqual(piece.PieceId, now.PieceId);
        Assert.True(Vector3.Distance(piece.AnchorPos, now.AnchorPos) < 1);
        Assert.True(e.Edit.PlaceMoreLikeSelection());
        Assert.Equal(piece.ProfileOrModuleId, e.Edit.Kit);
    }

    [Fact]
    public void SwappingAndPinningKeepTheSelection()
    {
        var e = new Editor();
        var (piece, view) = e.Visible(OnFloor);
        e.Edit.Press(view); e.Edit.Release();
        string kind = piece.ProfileOrModuleId == "barrel_cyl" ? "fern_cluster" : "barrel_cyl";
        Assert.True(e.Edit.SwapSelection(kind));
        Assert.Equal(kind, e.Edit.PieceOf(Assert.Single(e.Edit.Selection))?.ProfileOrModuleId);
        Assert.True(e.Edit.SwapSelection(null));
        Assert.Equal(piece.ProfileOrModuleId, e.Edit.PieceOf(Assert.Single(e.Edit.Selection))?.ProfileOrModuleId);

        Assert.True(e.Edit.PinSelection());
        Assert.True(e.Edit.PieceOf(piece.PieceId)?.IsPinned);
        Assert.True(e.Edit.PinSelection());
        Assert.False(e.Edit.PieceOf(piece.PieceId)?.IsPinned);
        Assert.Equal(4, e.Ops);
        Assert.Equal(0, e.Solves);
    }

    [Fact]
    public void AnotherChangesThePieceThatIsHeldButNothingOnTheMap()
    {
        var e = new Editor();
        e.Edit.Kit = "fern_cluster";
        e.Edit.Point(Editor.At(Eye, Floor));
        string shape = Assert.Single(e.Edit.Ghosts).Piece.Mesh.ComputeGeometryHash();
        Assert.True(e.Edit.Another());
        Assert.NotEqual(shape, Assert.Single(e.Edit.Ghosts).Piece.Mesh.ComputeGeometryHash());
        Assert.Equal(0, e.Ops);
    }

    [Fact]
    public void ClickingBareFloorChoosesItsRoom()
    {
        var e = new Editor();
        var (_, view) = e.Visible(Loose);
        e.Edit.Press(view); e.Edit.Release();
        e.State.SelectedRoomId = -1;
        e.Edit.Press(Editor.At(Eye, Floor)); e.Edit.Release();
        Assert.Empty(e.Edit.Selection);
        Assert.Equal(DecorWorkspaceModel.FindRoomAtPoint(e.Scene.Map, Floor + Vector3.UnitZ * 4)!.Id, e.State.SelectedRoomId);
    }

    [Fact]
    public void TurningAnAddedPieceIntoBrushesTakesItOffTheRecipe()
    {
        var e = new Editor();
        e.Edit.Kit = "barrel_cyl";
        e.Edit.Press(Editor.At(Eye, Floor)); e.Edit.Release();
        var added = e.Edit.PieceOf(Assert.Single(e.Scene.Recipe.PlacedPieces).Id)!;
        int brushes = e.Scene.Doc.Brushes.Count;
        var session = new VmapEditSession(e.Scene.Doc);
        Assert.True(session.Apply(DecorFreezeOps.BuildFreezePieceOp(e.Scene.Doc, added)));
        Assert.Empty(e.Scene.Recipe.PlacedPieces);
        Assert.True(e.Scene.Doc.Brushes.Count > brushes);
        Assert.True(session.Undo());
        Assert.Single(e.Scene.Recipe.PlacedPieces);
        Assert.Equal(brushes, e.Scene.Doc.Brushes.Count);
    }

    [Fact]
    public void NothingHappensWhileTheDecorationIsGenerated()
    {
        var e = new Editor();
        var (_, view) = e.Visible(Loose);
        e.Edit.Press(view); e.Edit.Release();
        e.Edit.SetContext(e.Scene.Doc, null, e.Scene.Map);
        Assert.False(e.Edit.CanEdit);
        e.Edit.Press(view);
        e.Edit.Release();
        Assert.False(e.Edit.DeleteSelection());
        Assert.False(e.Edit.Wheel(1, false));
        // The selection survives, and comes back with the pieces.
        e.Edit.SetContext(e.Scene.Doc, e.Scene.Shown, e.Scene.Map);
        Assert.Single(e.Edit.Selection);
    }
}
