using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>Moving, removing and adding single decorations, and keeping those edits through everything done afterwards.</summary>
public sealed class DecorHandEditTests
{
    internal sealed class Scene
    {
        public readonly DecorThemeCatalog Catalog = DecorSolverFairnessTests.LoadShippedCatalog();
        public readonly VmapDocument Doc = DecorSolverFairnessTests.BuildMultiRoomArena();
        public readonly InterpretedMap Map;
        public readonly DecorFieldSampler Fields;
        public DecorSolution Shown;

        public Scene(string theme = "canopy_lab")
        {
            Map = MapInterpreter.Interpret(Doc);
            Fields = new DecorFieldSampler(Doc, Map);
            var r = Doc.Decor.Recipe;
            (r.ThemeId, r.Seed, r.Detail, r.Clutter, r.Greenery) = (theme, 7, .9f, 1, 1);
            Shown = Solve();
        }

        public DecorRecipeState Recipe => Doc.Decor.Recipe;

        public DecorSolution Solve()
        {
            Assert.True(Catalog.TryGetById(Recipe.ThemeId, out var theme));
            return DecorSolver.Solve(Doc, Map, theme, fields: Fields, themeCatalog: Catalog, keepEditable: true);
        }

        /// <summary>Does an edit the way the editor does it, and checks that a full solve comes to the same.</summary>
        public void Do(SetDecorStateOp op)
        {
            Assert.True(op.Apply(Doc));
            Assert.True(DecorSolver.TryApplyHandEdits(Shown, Recipe, out var now));
            Same(Solve(), now);
            Shown = now;
        }

        public DecorSolvedPiece Piece(string id) => Assert.Single(Shown.Pieces, p => p.PieceId == id);
        public DecorSolvedPiece Any(Func<DecorSolvedPiece, bool> which) => Shown.Pieces.First(p => DecorHandEdits.IsMovable(p) && which(p));
        public DecorPose Pose(string id) => Assert.NotNull(DecorHandEdits.PoseOf(Shown, Recipe, id));
    }

    private static void Same(DecorSolution a, DecorSolution b)
    {
        Assert.Equal(a.Pieces.Select(p => p.PieceId), b.Pieces.Select(p => p.PieceId));
        for (int i = 0; i < a.Pieces.Count; i++)
        {
            Assert.Equal(a.Pieces[i].Mesh.ComputeGeometryHash(), b.Pieces[i].Mesh.ComputeGeometryHash());
            Assert.Equal(a.Pieces[i].AnchorPos, b.Pieces[i].AnchorPos);
            Assert.Equal(a.Pieces[i].IsPinned, b.Pieces[i].IsPinned);
        }
        Assert.Equal(a.Lights.Select(l => (l.LightId, l.Position, l.Intensity, l.Color, l.Radius)),
            b.Lights.Select(l => (l.LightId, l.Position, l.Intensity, l.Color, l.Radius)));
    }

    [Fact]
    public void SwappingAPieceShowsAtOnceAndLeavesTheOthersAlone()
    {
        var s = new Scene();
        var untouched = s.Shown;
        foreach (var piece in new[] { s.Any(p => !p.EmitsLight), s.Any(p => p.EmitsLight) })
            foreach (string kit in new[] { "fern_cluster", "brazier", "hanging_vines" })
            {
                if (kit == piece.ProfileOrModuleId) continue;
                var others = s.Shown.Pieces.Where(p => p.PieceId != piece.PieceId).ToArray();
                s.Do(DecorHandEdits.Swap(s.Doc, s.Shown, [piece.PieceId], kit));
                var now = s.Piece(piece.PieceId);
                Assert.Equal((kit, true, piece.AnchorPos), (now.ProfileOrModuleId, now.IsUserSwapped, now.AnchorPos));
                Assert.Equal(others, s.Shown.Pieces.Where(p => p.PieceId != piece.PieceId));
                Assert.Equal(now.EmitsLight ? 1 : 0, s.Shown.Lights.Count(l => l.SourcePieceId == piece.PieceId));

                // It can be moved like any other piece, and the swap goes with it.
                s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [piece.PieceId] = s.Pose(piece.PieceId) with { Turn = 40, Scale = 1.5f } }));
                Assert.Equal(kit, s.Piece(piece.PieceId).ProfileOrModuleId);
                s.Do(DecorHandEdits.Reset(s.Doc, s.Shown, [piece.PieceId]));
            }
        Same(untouched, s.Shown);
    }

    [Fact]
    public void WhatStandsInForAHangingPlantFillsTheSameStretchOfWall()
    {
        var s = new Scene();
        foreach (var vine in s.Shown.Pieces.Where(p => p.ProfileOrModuleId == "hanging_vines").ToArray())
        {
            var kinds = DecorWorkspaceModel.GetCompatibleSwapIds(vine.LayerKind, vine.ProfileOrModuleId);
            Assert.Equal(["alien_tendrils", "hanging_vines", "ivy_patch", "spider_web"], kinds.Order(StringComparer.Ordinal));
            var right = Vector3.Normalize(Vector3.Cross(vine.AnchorNormal, Vector3.UnitZ));
            float Width(DecorSolvedPiece p) => p.Mesh.Vertices.Max(v => Vector3.Dot(v, right)) - p.Mesh.Vertices.Min(v => Vector3.Dot(v, right));
            foreach (string kind in kinds.Where(k => k != "hanging_vines"))
            {
                s.Do(DecorHandEdits.Swap(s.Doc, s.Shown, [vine.PieceId], kind));
                var now = s.Piece(vine.PieceId);
                Assert.Equal(kind, now.ProfileOrModuleId);
                Assert.InRange(Width(now), Width(vine) * .6f, Width(vine) * 1.5f + 24);
                Assert.True(now.BoundsMax.Z < vine.AnchorPos.Z + 12, $"{kind} grows into the ceiling: {now.BoundsMax.Z - vine.AnchorPos.Z}");
                Assert.True(now.BoundsMin.Z < vine.AnchorPos.Z - 24, $"{kind} is hardly there: {vine.AnchorPos.Z - now.BoundsMin.Z}");
            }
            s.Do(DecorHandEdits.Reset(s.Doc, s.Shown, [vine.PieceId]));
        }
    }

    [Fact]
    public void RemovingOnePieceTakesOnlyThatPieceAway()
    {
        var s = new Scene();
        foreach (var kind in new[] { DecorKitRuleKind.FoliageCluster, DecorKitRuleKind.LightFixture })
        {
            var before = s.Shown;
            var gone = s.Any(p => p.LayerKind == kind);
            s.Do(DecorHandEdits.Remove(s.Doc, s.Shown, [gone.PieceId]));
            Assert.Equal(before.Pieces.Where(p => p != gone), s.Shown.Pieces);
            Assert.DoesNotContain(s.Shown.Lights, l => l.SourcePieceId == gone.PieceId);
        }
        Assert.Equal(2, DecorHandEdits.CountRemoved(s.Recipe));
        s.Do(DecorHandEdits.RestoreRemoved(s.Doc, s.Shown));
        Assert.Equal(0, DecorHandEdits.CountRemoved(s.Recipe));
        Same(new Scene().Shown, s.Shown);
    }

    [Fact]
    public void MovedLampTakesItsLightAlongAndNothingElseMoves()
    {
        var s = new Scene("cathedral");
        var lamp = s.Any(p => p.EmitsLight && DecorSolver.MountOf(p.AnchorNormal) == DecorMount.Wall);
        var light = Assert.Single(s.Shown.Lights, l => l.SourcePieceId == lamp.PieceId);
        var others = s.Shown.Pieces.Where(p => p != lamp).ToArray();
        var pose = new DecorPose(new(300, 448, 120), -Vector3.UnitY, 0, 1);

        s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [lamp.PieceId] = pose }));

        var moved = s.Piece(lamp.PieceId);
        Assert.Equal(pose, s.Pose(lamp.PieceId));
        Assert.True(moved.Mesh.ValidateGeometry(out var error), error);
        Assert.InRange(moved.BoundsMax.Y, 440, 448.1f);
        Assert.Equal(lamp.BoundsMax.Z - lamp.AnchorPos.Z, moved.BoundsMax.Z - 120, 2);
        var relit = Assert.Single(s.Shown.Lights, l => l.SourcePieceId == lamp.PieceId);
        Assert.Equal(Vector3.Distance(light.Position, lamp.AnchorPos), Vector3.Distance(relit.Position, pose.Position), 2);
        Assert.Equal(light.Intensity, relit.Intensity);
        Assert.Equal(others, s.Shown.Pieces.Where(p => p != moved));

        // Back where it came from it is the generated piece again, with nothing left to store.
        s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [lamp.PieceId] = new(lamp.AnchorPos, lamp.AnchorNormal, 0, 1) }));
        Assert.Empty(s.Recipe.PieceOverrides);
        Assert.Same(lamp, s.Piece(lamp.PieceId));
    }

    [Fact]
    public void TurningAndResizingHappenAroundTheAnchor()
    {
        var s = new Scene();
        var plant = s.Any(p => p.LayerKind == DecorKitRuleKind.FoliageCluster && p.AnchorNormal == Vector3.UnitZ);
        s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [plant.PieceId] = s.Pose(plant.PieceId) with { Turn = 90, Scale = 2 } }));
        var now = s.Piece(plant.PieceId);
        for (int i = 0; i < now.Mesh.VertexCount; i++)
        {
            var d = plant.Mesh.Vertices[i] - plant.AnchorPos;
            var expected = plant.AnchorPos + 2 * new Vector3(-d.Y, d.X, d.Z);
            Assert.True(Vector3.Distance(expected, now.Mesh.Vertices[i]) < .01f);
        }
        s.Do(DecorHandEdits.Reset(s.Doc, s.Shown, [plant.PieceId]));
        Assert.Same(plant, s.Piece(plant.PieceId));
    }

    [Fact]
    public void AddedPiecesStayPutThroughSeedDialsAndStyle()
    {
        var s = new Scene();
        DecorPlacedPiece[] added =
        [
            DecorHandEdits.NewPlaced("hanging_vines", new(100, 448, 200), -Vector3.UnitY),
            DecorHandEdits.NewPlaced("fern_cluster", new(80, 300, 0), Vector3.UnitZ, 30, 1.5f),
            DecorHandEdits.NewPlaced("torch_sconce", new(0, 200, 110), Vector3.UnitX),
            DecorHandEdits.NewPlaced("ceiling_pendant", new(400, 200, 256), -Vector3.UnitZ),
        ];
        s.Do(DecorHandEdits.Add(s.Doc, added));
        foreach (var p in added)
        {
            var piece = s.Piece(p.Id);
            Assert.True(piece.Mesh.ValidateGeometry(out var error), error);
            Assert.Equal(p.Position, piece.AnchorPos);
            Assert.True(piece.BoundsMin.Z > -1, p.KitId + " reaches into the floor");
        }
        Assert.Contains(s.Shown.Lights, l => l.SourcePieceId == added[2].Id && l.Position.X > 5);
        Assert.Contains(s.Shown.Lights, l => l.SourcePieceId == added[3].Id);
        var shapes = added.ToDictionary(p => p.Id, p => s.Piece(p.Id).Mesh.VertexCount);

        (s.Recipe.Seed, s.Recipe.Detail, s.Recipe.Clutter, s.Recipe.Greenery, s.Recipe.ThemeId) = (991, .1f, 0, 0, "installation");
        s.Shown = s.Solve();
        Assert.All(added, p => Assert.Equal(p.Position, s.Piece(p.Id).AnchorPos));
        Assert.Equal(shapes[added[1].Id], s.Piece(added[1].Id).Mesh.VertexCount);
        Assert.Empty(s.Shown.OrphanedOverrides);

        s.Do(DecorHandEdits.Remove(s.Doc, s.Shown, [added[0].Id]));
        Assert.Equal(3, s.Recipe.PlacedPieces.Count);
        Assert.Empty(s.Recipe.PieceOverrides);
    }

    [Fact]
    public void MovedPieceSurvivesAnotherSeedAndLowerDials()
    {
        var s = new Scene();
        var vine = s.Any(p => p.ProfileOrModuleId is "ivy_patch" or "hanging_vines");
        var pose = new DecorPose(new(700, 448, 180), -Vector3.UnitY, 0, .8f);
        s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [vine.PieceId] = pose }));
        s.Recipe.Greenery = .15f;
        s.Shown = s.Solve();
        Assert.Equal(pose.Position, s.Piece(vine.PieceId).AnchorPos);
        Assert.False(s.Piece(vine.PieceId).IsPinned);
    }

    [Fact]
    public void EditsMadeInAnotherStyleCanStillBeEdited()
    {
        var s = new Scene("cathedral");
        var arch = s.Shown.Pieces.First(p => p.TargetClass == DecorTargetClass.Doorway);
        Assert.True(DecorHandEdits.SetBrightness(s.Doc, s.Shown, [arch.PieceId], 2).Apply(s.Doc));
        s.Recipe.ThemeId = "installation";
        s.Shown = s.Solve();
        var successor = s.Shown.Pieces.First(p => p.AnchorKey == arch.AnchorKey);
        Assert.NotEqual(arch.PieceId, successor.PieceId);
        Assert.NotNull(DecorSolver.FindEdit(s.Shown, s.Recipe, successor.PieceId));
        Assert.True(DecorHandEdits.Remove(s.Doc, s.Shown, [successor.PieceId]).Apply(s.Doc));
        Assert.Equal(successor.PieceId, Assert.Single(s.Recipe.PieceOverrides).PieceId);
        s.Shown = s.Solve();
        Assert.DoesNotContain(s.Shown.Pieces, p => p.AnchorKey == arch.AnchorKey);
    }

    [Fact]
    public void DarkenedRoomGetsItsFillLightBack()
    {
        var s = new Scene("cathedral");
        var lamps = s.Shown.Pieces.Where(p => p.EmitsLight).Select(p => p.PieceId).ToArray();
        Assert.NotEmpty(lamps);
        s.Do(DecorHandEdits.SetBrightness(s.Doc, s.Shown, lamps, 0));
        Assert.DoesNotContain(s.Shown.Lights, l => lamps.Contains(l.SourcePieceId));
        s.Do(DecorHandEdits.SetBrightness(s.Doc, s.Shown, lamps, null));
        Assert.Empty(s.Recipe.PieceOverrides);
    }

    [Fact]
    public void OnlyEditsByHandSkipTheFullSolve()
    {
        var s = new Scene();
        var next = s.Recipe.Clone();
        next.Seed++;
        Assert.False(DecorSolver.TryApplyHandEdits(s.Shown, next, out _));
        next = s.Recipe.Clone();
        // Another moulding or module has to be fitted to what is around it.
        string module = s.Shown.Pieces.First(p => !DecorHandEdits.IsMovable(p)).PieceId;
        next.PieceOverrides.Add(new() { PieceId = module, SwapModuleOrPropId = "pointed_arch" });
        Assert.False(DecorSolver.TryApplyHandEdits(s.Shown, next, out _));
        // One can be taken away at once, but putting one back that was never built cannot.
        next = s.Recipe.Clone();
        next.PieceOverrides.Add(new() { PieceId = module, Removed = true });
        Assert.True(DecorSolver.TryApplyHandEdits(s.Shown, next, out var without));
        Assert.DoesNotContain(without.Pieces, p => p.PieceId == module);
        Assert.True(DecorSolver.TryApplyHandEdits(without, s.Recipe, out _));
        s.Doc.Decor.Recipe.CopyFrom(next);
        Assert.False(DecorSolver.TryApplyHandEdits(s.Solve(), new Scene().Recipe, out _));
        // Solutions made for playing do not carry the material for editing.
        Assert.True(s.Catalog.TryGetById(s.Recipe.ThemeId, out var theme));
        Assert.False(DecorSolver.TryApplyHandEdits(DecorSolver.Solve(s.Doc, s.Map, theme), s.Recipe, out _));
    }

    [Fact]
    public void PreviewShowsWhatTheEditWillMake()
    {
        var s = new Scene();
        var fern = DecorHandEdits.NewPlaced("fern_cluster", new(80, 300, 0), Vector3.UnitZ);
        string ghost = Assert.IsType<DecorSolvedPiece>(DecorSolver.PreviewPlaced(s.Shown, fern)).Mesh.ComputeGeometryHash();
        s.Do(DecorHandEdits.Add(s.Doc, [fern]));
        Assert.Equal(ghost, s.Piece(fern.Id).Mesh.ComputeGeometryHash());
        foreach (string id in new[] { fern.Id, s.Any(p => p.PieceId != fern.Id).PieceId })
        {
            var pose = s.Pose(id) with { Turn = 20, Scale = 1.4f };
            string shape = Assert.IsType<DecorSolvedPiece>(DecorHandEdits.Preview(s.Shown, s.Recipe, id, pose)).Mesh.ComputeGeometryHash();
            s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [id] = pose }));
            Assert.Equal(shape, s.Piece(id).Mesh.ComputeGeometryHash());
        }
    }

    [Fact]
    public void CopyLooksLikeItsOriginal()
    {
        var s = new Scene();
        var step = new Vector3(8, 0, 0);
        static Vector3[] Shape(DecorSolvedPiece p) => [.. p.Mesh.Vertices.Select(v => v - p.AnchorPos)];
        foreach (string kit in new[] { "hanging_vines", "moss_clump" })
        {
            var original = s.Any(p => p.ProfileOrModuleId == kit);
            string id = original.PieceId;
            // A copy of the copy as well.
            for (int i = 0; i < 2; i++)
            {
                var pose = s.Pose(id);
                var copy = DecorHandEdits.CopyOf(s.Shown, s.Recipe, id, pose with { Position = pose.Position + step })!;
                s.Do(DecorHandEdits.Add(s.Doc, [copy]));
                var now = s.Piece(id = copy.Id);
                var (a, b) = (Shape(original), Shape(now));
                Assert.Equal(a.Length, b.Length);
                for (int v = 0; v < a.Length; v++) Assert.InRange(Vector3.Distance(a[v], b[v]), 0, .02f);
                Assert.Equal(original.Mesh.Colors, now.Mesh.Colors);
            }
        }
    }

    [Fact]
    public void AnotherShapeReplacesTheOldOne()
    {
        var s = new Scene();
        var plant = s.Any(p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        s.Do(DecorHandEdits.Reshape(s.Doc, s.Shown, plant.PieceId, out string id));
        Assert.NotEqual(plant.PieceId, id);
        Assert.Equal(plant.AnchorPos, s.Piece(id).AnchorPos);
        Assert.DoesNotContain(s.Shown.Pieces, p => p.PieceId == plant.PieceId);
        string shape = s.Piece(id).Mesh.ComputeGeometryHash();
        s.Do(DecorHandEdits.Reshape(s.Doc, s.Shown, id, out string same));
        Assert.Equal(id, same);
        Assert.NotEqual(shape, s.Piece(id).Mesh.ComputeGeometryHash());
        // Bringing back what was removed must not put the first shape inside the new one.
        Assert.False(DecorHandEdits.RestoreRemoved(s.Doc, s.Shown).Apply(s.Doc));
    }

    [Fact]
    public void PaletteOffersOnlyKnownPiecesOnce()
    {
        var all = DecorHandEdits.Palette.SelectMany(g => g.KitIds).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal(DecorKitGeometry.PropIds.Order(StringComparer.Ordinal), all.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EditsAreSavedSharedAndFingerprinted()
    {
        var s = new Scene();
        var r = s.Recipe;
        string untouched = VmapText.Write(s.Doc), hash = DecorCacheHelper.ComputeRecipeFingerprint(r);
        Assert.DoesNotContain("placed", untouched, StringComparison.Ordinal);
        Assert.DoesNotContain("moved", untouched, StringComparison.Ordinal);
        var plant = s.Any(p => p.LayerKind == DecorKitRuleKind.FoliageCluster);
        s.Do(DecorHandEdits.Move(s.Doc, s.Shown, new Dictionary<string, DecorPose> { [plant.PieceId] = new(new(80.25f, 300, 0), Vector3.UnitZ, 12.5f, 1.3f) }));
        var lamp = DecorHandEdits.NewPlaced("torch_sconce", new(0, 200.125f, 110), Vector3.UnitX, -7, .75f);
        lamp.LightIntensity = 2.5f;
        s.Do(DecorHandEdits.Add(s.Doc, [lamp, DecorHandEdits.NewPlaced("crate_box", new(80, 100, 0), Vector3.UnitZ)]));

        var read = VmapText.Read(VmapText.Write(s.Doc));
        Assert.True(read.Decor.ContentEquals(s.Doc.Decor));
        Assert.Equal(VmapText.Write(s.Doc), VmapText.Write(read));

        string line = Assert.IsType<string>(VmapOpWire.Serialize(new SetDecorStateOp(s.Doc.Decor)));
        var other = DecorSolverFairnessTests.BuildMultiRoomArena();
        Assert.True(Assert.IsAssignableFrom<IVmapOp>(VmapOpWire.Deserialize(line)).Apply(other));
        Assert.True(other.Decor.ContentEquals(s.Doc.Decor));

        string edited = DecorCacheHelper.ComputeRecipeFingerprint(r);
        Assert.NotEqual(hash, edited);
        r.PlacedPieces[0].Position += Vector3.UnitZ;
        Assert.NotEqual(edited, DecorCacheHelper.ComputeRecipeFingerprint(r));

        var solved = s.Solve();
        Assert.Equal(solved.SolutionFingerprint, DecorCacheCodec.Decode(DecorCacheCodec.Encode(solved)).SolutionFingerprint);
    }
}
