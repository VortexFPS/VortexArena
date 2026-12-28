using System.Threading.Tasks;
using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Comprehensive unit tests for Phase 4 D15 (Decorate Panels — Steps 2 &amp; 4), D16 (Refine Panels — Step 3),
/// D3 (Mask Painting for wear/moss/damage/no-decoration/erase), and unified <c>EditorDecorateWorkspace</c>
/// wiring in <c>EditorHudShell</c> and <c>EditorCommandFinderModel</c>.
/// </summary>
public sealed class DecorUiModelTests
{
    private const int Q3ContentsSolid = 0x00000001;

    // =============================================================================================
    //  Geometry & Catalog Helpers
    // =============================================================================================

    private static string ShippedThemesDir => Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");

    private static DecorThemeCatalog LoadShippedCatalog()
        => DecorThemeCatalog.LoadFromDirectories(new[] { ShippedThemesDir });

    private static VmapBrush MakeBox(
        int id,
        Vector3 min,
        Vector3 max,
        string material = "textures/exx/base_wall01")
    {
        var b = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        });

        Face(new Vector3( 1,  0,  0),  max.X);
        Face(new Vector3(-1,  0,  0), -min.X);
        Face(new Vector3( 0,  1,  0),  max.Y);
        Face(new Vector3( 0, -1,  0), -min.Y);
        Face(new Vector3( 0,  0,  1),  max.Z);
        Face(new Vector3( 0,  0, -1), -min.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    private static VmapEntity MakePointEntity(int id, string className, Vector3 origin)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        return e;
    }

    private static void AddRoomShell(
        VmapDocument doc,
        Vector3 min,
        Vector3 max,
        float wall = 32f,
        bool omitEastWall = false,
        bool omitWestWall = false)
    {
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z - wall),
            new Vector3(max.X + wall, max.Y + wall, min.Z),
            "textures/trak5x/base/base_base1b"));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, max.Z),
            new Vector3(max.X + wall, max.Y + wall, max.Z + wall),
            "textures/trak5x/base/base_base1c"));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, max.Y, min.Z),
            new Vector3(max.X + wall, max.Y + wall, max.Z)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z),
            new Vector3(max.X + wall, min.Y, max.Z)));

        if (!omitEastWall)
        {
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(max.X, min.Y, min.Z),
                new Vector3(max.X + wall, max.Y, max.Z)));
        }
        if (!omitWestWall)
        {
            doc.Brushes.Add(MakeBox(doc.NextBrushId(),
                new Vector3(min.X - wall, min.Y, min.Z),
                new Vector3(min.X, max.Y, max.Z)));
        }
    }

    private static void AddWallWithOpeningX(
        VmapDocument doc,
        float x0, float x1,
        float yMin, float yMax,
        float zMin, float zMax,
        float openY0, float openY1,
        float openZ0, float openZ1)
    {
        if (openY0 > yMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, yMin, zMin), new Vector3(x1, openY0, zMax)));
        if (openY1 < yMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY1, zMin), new Vector3(x1, yMax, zMax)));
        if (openZ0 > zMin)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, zMin), new Vector3(x1, openY1, openZ0)));
        if (openZ1 < zMax)
            doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(x0, openY0, openZ1), new Vector3(x1, openY1, zMax)));
    }

    /// <summary>Build a two-room arena with doorway, pillars in both rooms, and spawns so all 3 scopes &amp; room ops are testable.</summary>
    private static VmapDocument BuildTwoRoomArena()
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 224), omitEastWall: true);
        AddWallWithOpeningX(doc, 512, 544, 0, 512, 0, 224, 192, 320, 0, 144);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, -32), new Vector3(544, 512, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, 224), new Vector3(544, 512, 256)));
        AddRoomShell(doc, new Vector3(544, 0, 0), new Vector3(1056, 512, 224), omitWestWall: true);

        // Two pillars in Room 1 and two pillars in Room 2 for rich multi-room same-rule scopes.
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(160, 160, 0), new Vector3(208, 208, 224)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(304, 304, 0), new Vector3(352, 352, 224)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(704, 160, 0), new Vector3(752, 208, 224)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(848, 304, 0), new Vector3(896, 352, 224)));

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(96, 96, 32)));
        doc.Entities.Add(MakePointEntity(2, "weapon_rocketlauncher", new Vector3(960, 96, 24)));
        return doc;
    }

    internal static (VmapDocument Doc, VmapEditSession Session, InterpretedMap Map, DecorThemeCatalog Catalog, DecorThemePack Cathedral)
        CreateSolvedFixture()
    {
        VmapDocument doc = BuildTwoRoomArena();
        var session = new VmapEditSession(doc);
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));

        Assert.True(session.Apply(DecorWorkspaceModel.BuildSelectThemeOp(doc, cathedral.Id, cathedral.DefaultVariant?.Id, cathedral)));
        Assert.True(session.LastTransitionWasDecorOnly);
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetDialsOp(doc, detail: 0.9f, wear: 0.45f, clutter: 0.8f, greenery: 0.65f)));

        InterpretedMap map = MapInterpreter.Interpret(doc);
        Assert.True(map.Rooms.Count >= 2, $"Expected at least 2 rooms, got {map.Rooms.Count}.");
        return (doc, session, map, catalog, cathedral);
    }

    // =============================================================================================
    //  1. Page Transitions & Workspace State
    // =============================================================================================

    [Fact]
    public void Pages_StartAtStyle_AndDetectionIsOnlyVisitedOnRequest()
    {
        var state = new DecorWorkspaceState();
        Assert.Equal(DecorateStep.Style, state.ActiveStep);
        Assert.False(state.PreviousStep());

        Assert.True(state.NextStep());
        Assert.Equal(DecorateStep.Refine, state.ActiveStep);

        // A brush does not stay on when its page closes.
        state.SetMaskBrush(DecorMaskBrushKind.Moss, radius: 96f, strength: 0.8f);
        Assert.Equal(DecorMaskBrushKind.Moss, state.ActiveMaskBrush);
        Assert.Equal(96f, state.MaskBrushRadius);
        Assert.Equal(0.8f, state.MaskBrushStrength);

        Assert.True(state.NextStep());
        Assert.Equal(DecorateStep.Finish, state.ActiveStep);
        Assert.Equal(DecorMaskBrushKind.None, state.ActiveMaskBrush);
        Assert.False(state.NextStep());

        foreach (var (token, step) in new[]
        {
            ("1", DecorateStep.Style), ("2", DecorateStep.Refine), ("3", DecorateStep.Finish),
            ("style", DecorateStep.Style), ("edit", DecorateStep.Refine), ("REFINE", DecorateStep.Refine),
            ("finish", DecorateStep.Finish), ("understand", DecorateStep.Understand),
        })
        {
            Assert.True(state.TrySetStepFromToken(token), token);
            Assert.Equal(step, state.ActiveStep);
        }
        Assert.False(state.TrySetStepFromToken("4"));
        Assert.False(state.TrySetStepFromToken("unknown_step"));

        // Compare mode precedence: HoldOriginal > SplitWipe > Decorated
        Assert.Equal(DecorCompareMode.Decorated, state.EffectiveCompareMode);
        Assert.Equal("decorated", state.EffectiveCompareModeToken);
        state.SplitCompareEnabled = true;
        Assert.Equal(DecorCompareMode.SplitWipe, state.EffectiveCompareMode);
        Assert.Equal("split", state.EffectiveCompareModeToken);
        state.HoldCompareOriginal = true;
        Assert.Equal(DecorCompareMode.HoldOriginal, state.EffectiveCompareMode);
        Assert.Equal("original", state.EffectiveCompareModeToken);
        state.ResetTransientTools();
        Assert.Equal(DecorCompareMode.Decorated, state.EffectiveCompareMode);
    }

    // =============================================================================================
    //  2. Style Gallery Search, Category Filter & Swatches (D15 Step 2)
    // =============================================================================================

    [Fact]
    public void StyleGallery_SearchFilterAndPaletteSwatches_WorkAcrossAll41ShippedThemes()
    {
        DecorThemeCatalog catalog = LoadShippedCatalog();
        Assert.Equal(41, catalog.Packs.Count);

        IReadOnlyList<DecorThemePack> all = DecorWorkspaceModel.FilterThemes(catalog);
        Assert.Equal(41, all.Count);

        // Plain-word search
        IReadOnlyList<DecorThemePack> gothicMatches = DecorWorkspaceModel.FilterThemes(catalog, search: "gothic");
        Assert.Contains(gothicMatches, p => p.Id == "cathedral");

        // Category filter
        IReadOnlyList<DecorThemePack> scifiOnly = DecorWorkspaceModel.FilterThemes(catalog, category: DecorThemeCategory.SciFi);
        Assert.NotEmpty(scifiOnly);
        Assert.All(scifiOnly, p => Assert.Equal(DecorThemeCategory.SciFi, p.Category));

        // Combined search + mismatched category yields empty
        IReadOnlyList<DecorThemePack> impossible = DecorWorkspaceModel.FilterThemes(catalog, search: "cathedral", category: DecorThemeCategory.SciFi);
        Assert.Empty(impossible);

        // Palette swatches are valid [0,1] RGB and reflect variant colour grading
        Assert.True(catalog.TryGetById("cathedral", out DecorThemePack cathedral));
        Assert.True(cathedral.Variants.Count >= 3);
        DecorThemePaletteSwatches s0 = DecorWorkspaceModel.GetPaletteSwatches(cathedral, cathedral.Variants[0]);
        DecorThemePaletteSwatches s1 = DecorWorkspaceModel.GetPaletteSwatches(cathedral, cathedral.Variants[1]);
        AssertValidRgb(s0.Floor);
        AssertValidRgb(s0.Wall);
        AssertValidRgb(s0.Trim);
        AssertValidRgb(s0.Accent);
        AssertValidRgb(s0.Light);
        Assert.NotEqual(s0, s1);
    }

    // =============================================================================================
    //  3. Variant Flip, 3 Roll Presets + Shuffle (R), 6 Dials, & Keep Switches (D15 Step 2)
    // =============================================================================================

    [Fact]
    public void VariantFlip_WrapsForwardAndBackwardAndUndoesCleanly()
    {
        (VmapDocument doc, VmapEditSession session, _, _, DecorThemePack cathedral) = CreateSolvedFixture();
        Assert.True(cathedral.Variants.Count >= 3);

        string v0 = cathedral.Variants[0].Id;
        string v1 = cathedral.Variants[1].Id;
        string vLast = cathedral.Variants[^1].Id;

        DecorVariantSpec? next = DecorWorkspaceModel.StepVariant(cathedral, v0, +1);
        Assert.NotNull(next);
        Assert.Equal(v1, next!.Id);

        DecorVariantSpec? prevWrap = DecorWorkspaceModel.StepVariant(cathedral, v0, -1);
        Assert.NotNull(prevWrap);
        Assert.Equal(vLast, prevWrap!.Id);

        DecorVariantSpec? nextWrap = DecorWorkspaceModel.StepVariant(cathedral, vLast, +1);
        Assert.NotNull(nextWrap);
        Assert.Equal(v0, nextWrap!.Id);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetVariantOp(doc, v1)));
        Assert.Equal(v1, doc.Decor.Recipe.VariantId);
        Assert.True(session.Undo());
        Assert.Equal(v0, doc.Decor.Recipe.VariantId);
        Assert.True(session.Redo());
        Assert.Equal(v1, doc.Decor.Recipe.VariantId);
    }

    [Fact]
    public void RollPresetsAndShuffle_AreDeterministicAndUpdateSolution()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        Assert.Equal(new[] { 1, 2, 3 }, DecorWorkspaceModel.RollPresetSeeds);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildRollSeedOp(doc, DecorWorkspaceModel.RollPresetSeeds[1])));
        Assert.Equal(2, doc.Decor.Recipe.Seed);
        DecorSolution sol2 = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildRollSeedOp(doc, DecorWorkspaceModel.RollPresetSeeds[2])));
        Assert.Equal(3, doc.Decor.Recipe.Seed);
        DecorSolution sol3 = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.NotEqual(sol2.SolutionFingerprint, sol3.SolutionFingerprint);

        // Deterministic Shuffle (R)
        int shuffleA = DecorWorkspaceModel.ComputeNextRollSeed(3);
        int shuffleB = DecorWorkspaceModel.ComputeNextRollSeed(3);
        Assert.Equal(shuffleA, shuffleB);
        Assert.NotEqual(3, shuffleA);
        Assert.True(shuffleA >= 4);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildRollSeedOp(doc, shuffleA)));
        Assert.Equal(shuffleA, doc.Decor.Recipe.Seed);
        Assert.True(session.Undo());
        Assert.Equal(3, doc.Decor.Recipe.Seed);
    }

    [Fact]
    public void SixLiveDials_ClampApplyAndUndoInOneStep()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();

        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetDialsOp(
            doc,
            detail: 1.5f,       // clamps -> 1.0
            wear: -0.2f,        // clamps -> 0.0
            clutter: 0.72f,
            greenery: 0.88f,
            lightWarmth: 2.0f,  // clamps -> 1.0
            brightness: 1.65f)));

        Assert.Equal(1f, doc.Decor.Recipe.Detail);
        Assert.Equal(0f, doc.Decor.Recipe.Wear);
        Assert.Equal(0.72f, doc.Decor.Recipe.Clutter);
        Assert.Equal(0.88f, doc.Decor.Recipe.Greenery);
        Assert.Equal(1f, doc.Decor.Recipe.LightWarmth);
        Assert.Equal(1.65f, doc.Decor.Recipe.Brightness);

        DecorSolution highSol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.True(highSol.Pieces.Count > 0);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetDialsOp(doc, detail: 0f, clutter: 0f, greenery: 0f)));
        DecorSolution lowSol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.True(lowSol.Pieces.Count < highSol.Pieces.Count);

        // 1-step undo restores high dial settings
        Assert.True(session.Undo());
        Assert.Equal(1f, doc.Decor.Recipe.Detail);
        Assert.Equal(0.72f, doc.Decor.Recipe.Clutter);
    }

    [Fact]
    public void KeepSwitches_KeepCollisionIsImmutablyTrue()
    {
        (VmapDocument doc, VmapEditSession session, _, _, _) = CreateSolvedFixture();

        // Attempting to pass keepCollision: false MUST NEVER disable collision preservation.
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetKeepSwitchesOp(
            doc,
            keepItems: false,
            keepCustomTextures: true,
            keepCustomLights: true,
            keepCollision: false)));

        DecorGameplayKeepDefaults effective = DecorWorkspaceModel.GetEffectiveKeepSwitches(doc);
        Assert.True(DecorWorkspaceModel.KeepCollisionLocked);
        Assert.True(effective.KeepCollision);
        Assert.True(effective.EffectiveKeepCollision);
        Assert.False(effective.KeepItems);
        Assert.True(effective.KeepCustomTextures);
        Assert.True(effective.KeepCustomLights);

        Assert.True(session.Undo());
        DecorGameplayKeepDefaults undone = DecorWorkspaceModel.GetEffectiveKeepSwitches(doc);
        Assert.True(undone.KeepCollision);
        Assert.True(undone.KeepItems);
        Assert.False(undone.KeepCustomTextures);
        Assert.False(undone.KeepCustomLights);
    }

    // =============================================================================================
    //  4. Step 3 Refine: "Why is this here", Pin, Swap & Remove across All 3 Scopes (D16)
    // =============================================================================================

    [Fact]
    public void PieceExplanation_WhyIsThisHere_ContainsRuleReasonAnchorRoomDialAndScopes()
    {
        (VmapDocument doc, _, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution sol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.NotEmpty(sol.Pieces);

        // Pick a piece whose rule repeats across both rooms (e.g. skirting or pillar module).
        DecorSolvedPiece multiRulePiece = FindMultiRoomRulePiece(sol);
        DecorPieceExplanation exp = DecorWorkspaceModel.BuildPieceExplanation(multiRulePiece, cathedral, map, sol);

        Assert.Equal(multiRulePiece.PieceId, exp.PieceId);
        Assert.Equal(multiRulePiece.RuleId, exp.RuleId);
        Assert.False(string.IsNullOrWhiteSpace(exp.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(exp.PlainReason));
        Assert.False(string.IsNullOrWhiteSpace(exp.AnchorSummary));
        Assert.Contains(exp.RoomName, exp.AnchorSummary);
        Assert.False(string.IsNullOrWhiteSpace(exp.DialSummary));
        Assert.Contains("render-only", exp.FairnessStatement, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(exp.CompatibleSwapIds);
        Assert.Equal(1, exp.ScopeThisOneCount);
        Assert.True(exp.ScopeLikeItHereCount >= 1);
        Assert.True(exp.ScopeAllCount > exp.ScopeLikeItHereCount,
            $"Expected multi-room rule to have more pieces across map ({exp.ScopeAllCount}) than in one room ({exp.ScopeLikeItHereCount}).");
    }

    [Fact]
    public void PiecePin_SurvivesSeedRollAndLowDetailDial_AndUndoesInOneStep()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution initial = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        DecorSolvedPiece target = initial.Pieces[0];

        Assert.True(session.Apply(DecorWorkspaceModel.BuildPinPieceOp(doc, target.PieceId, pinned: true)));
        Assert.True(session.Apply(DecorWorkspaceModel.BuildRollSeedOp(doc, 777)));
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetDialsOp(doc, detail: 0f, clutter: 0f, greenery: 0f)));

        DecorSolution afterPin = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        DecorSolvedPiece? stillPresent = DecorWorkspaceModel.FindPieceById(afterPin, target.PieceId);
        Assert.NotNull(stillPresent);
        Assert.True(stillPresent!.IsPinned);

        // Undo dials, undo roll, undo pin -> override cleanly removed.
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Null(doc.Decor.FindPieceOverride(target.PieceId));
    }

    [Fact]
    public void PieceSwap_WorksAcrossThisOne_LikeItHere_AndAllScopes()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution initial = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        DecorSolvedPiece target = FindMultiRoomRulePiece(initial, swappable: true);

        IReadOnlyList<string> compatible = DecorWorkspaceModel.GetCompatibleSwapIds(target.LayerKind, target.ProfileOrModuleId, target.TargetClass);
        string altId = compatible.First(id => !string.Equals(id, target.ProfileOrModuleId, StringComparison.OrdinalIgnoreCase));

        // 1. Scope: ThisOne
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSwapPieceOp(doc, initial, target.PieceId, altId, DecorRefineScope.ThisOne)));
        Assert.Single(doc.Decor.Recipe.PieceOverrides);
        DecorSolution solOne = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(1, solOne.Pieces.Count(p => p.IsUserSwapped && p.ProfileOrModuleId == altId));
        Assert.True(session.Undo());
        Assert.Empty(doc.Decor.Recipe.PieceOverrides);

        // 2. Scope: LikeItHere (same rule in same room only)
        IReadOnlyList<DecorSolvedPiece> roomPeers = DecorWorkspaceModel.ResolveScopedPieces(initial, target.PieceId, DecorRefineScope.LikeItHere);
        IReadOnlyList<DecorSolvedPiece> allPeers = DecorWorkspaceModel.ResolveScopedPieces(initial, target.PieceId, DecorRefineScope.All);
        Assert.True(roomPeers.Count >= 1);
        Assert.True(allPeers.Count > roomPeers.Count);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildSwapPieceOp(doc, initial, target.PieceId, altId, DecorRefineScope.LikeItHere)));
        Assert.Equal(roomPeers.Count, doc.Decor.Recipe.PieceOverrides.Count);
        DecorSolution solRoom = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(roomPeers.Count, solRoom.Pieces.Count(p => p.RoomId == target.RoomId && p.IsUserSwapped && p.ProfileOrModuleId == altId));
        Assert.Equal(0, solRoom.Pieces.Count(p => p.RoomId != target.RoomId && p.IsUserSwapped));
        Assert.True(session.Undo());

        // 3. Scope: All (same rule across whole map in ONE atomic undoable op)
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSwapPieceOp(doc, initial, target.PieceId, altId, DecorRefineScope.All)));
        Assert.Equal(allPeers.Count, doc.Decor.Recipe.PieceOverrides.Count);
        DecorSolution solAll = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(allPeers.Count, solAll.Pieces.Count(p => p.IsUserSwapped && p.ProfileOrModuleId == altId));
        Assert.True(session.Undo());
        Assert.Empty(doc.Decor.Recipe.PieceOverrides);
    }

    /// <summary>Both rooms keep the frame of the doorway between them, and no kind on offer stands in the opening.</summary>
    [Fact]
    public void SwappingDoorFramesKeepsBothSidesAndTheOpeningFree()
    {
        var (doc, _, map, catalog, cathedral) = CreateSolvedFixture();
        var initial = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        var frames = initial.Pieces.Where(p => p.TargetClass == DecorTargetClass.Doorway).ToArray();
        Assert.True(frames.Select(p => p.RoomId).Distinct().Count() > 1);
        var kinds = DecorWorkspaceModel.GetCompatibleSwapIds(DecorKitRuleKind.Module, "pointed_arch", DecorTargetClass.Doorway);
        Assert.Equal(["flat_lintel", "industrial_frame", "pointed_arch", "round_arch", "tech_bulkhead_frame"], kinds);

        // "bio_rib" is a column. A map saved with it keeps the frame of its style.
        foreach (string kind in kinds.Append("bio_rib"))
        {
            var recipe = doc.Decor.Recipe.Clone();
            Assert.True(DecorWorkspaceModel.BuildSwapPieceOp(doc, initial, frames[0].PieceId, kind, DecorRefineScope.All).Apply(doc));
            var now = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog).Pieces.Where(p => p.TargetClass == DecorTargetClass.Doorway).ToArray();
            Assert.Equal(frames.Select(p => p.PieceId), now.Select(p => p.PieceId));
            Assert.All(now, p => Assert.Equal(kind == "bio_rib" ? "pointed_arch" : kind, p.ProfileOrModuleId));
            var door = Assert.Single(map.Features, f => f.Kind == InterpretedFeatureKind.Doorway && frames[0].AnchorKey.Contains($":{f.Id}:"));
            foreach (var v in now.SelectMany(p => p.Mesh.Vertices))
                Assert.False(MathF.Abs(Vector3.Dot(v - door.Center, door.TangentRight)) < door.Width / 2 - .1f && v.Z > door.ClearMin.Z + .1f && v.Z < door.ClearMax.Z - .1f);
            doc.Decor.Recipe.CopyFrom(recipe);
        }
    }

    [Fact]
    public void FixedShapePortalArch_OffersNoFrameSwapOptions()
    {
        var portalArch = new DecorSolvedPiece
        {
            PieceId = "room:1:wallrun:4:portal:pointed_arch:0",
            AnchorKey = "room:1:wallrun:4:portal:module:0",
            RoomId = 1,
            LayerKind = DecorKitRuleKind.Module,
            TargetClass = DecorTargetClass.Doorway,
            ProfileOrModuleId = "pointed_arch",
        };
        var regularDoor = new DecorSolvedPiece
        {
            PieceId = "room:1:doorway:2:pointed_arch",
            AnchorKey = "room:1:doorway:2:module",
            RoomId = 1,
            LayerKind = DecorKitRuleKind.Module,
            TargetClass = DecorTargetClass.Doorway,
            ProfileOrModuleId = "pointed_arch",
        };

        Assert.True(DecorWorkspaceModel.IsFixedShapePortalArch(portalArch));
        Assert.Empty(DecorWorkspaceModel.GetCompatibleSwapIds(portalArch));
        Assert.Empty(DecorWorkspaceModel.BuildPieceExplanation(portalArch, theme: null, map: null).CompatibleSwapIds);

        Assert.False(DecorWorkspaceModel.IsFixedShapePortalArch(regularDoor));
        Assert.True(DecorWorkspaceModel.GetCompatibleSwapIds(regularDoor).Count > 1);
    }

    [Fact]
    public void PieceRemove_WorksAcrossThisOne_LikeItHere_AndAllScopes()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution initial = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        DecorSolvedPiece target = FindMultiRoomRulePiece(initial);

        int roomCount = DecorWorkspaceModel.ResolveScopedPieces(initial, target.PieceId, DecorRefineScope.LikeItHere).Count;
        int allCount = DecorWorkspaceModel.ResolveScopedPieces(initial, target.PieceId, DecorRefineScope.All).Count;

        // 1. ThisOne
        Assert.True(session.Apply(DecorWorkspaceModel.BuildRemovePieceOp(doc, initial, target.PieceId, DecorRefineScope.ThisOne)));
        DecorSolution solOne = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Null(DecorWorkspaceModel.FindPieceById(solOne, target.PieceId));
        Assert.Equal(allCount - 1, solOne.Pieces.Count(p => string.Equals(p.RuleId, target.RuleId, StringComparison.OrdinalIgnoreCase)));
        Assert.True(session.Undo());

        // 2. LikeItHere
        Assert.True(session.Apply(DecorWorkspaceModel.BuildRemovePieceOp(doc, initial, target.PieceId, DecorRefineScope.LikeItHere)));
        DecorSolution solRoom = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(0, solRoom.Pieces.Count(p => p.RoomId == target.RoomId && string.Equals(p.RuleId, target.RuleId, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(allCount - roomCount, solRoom.Pieces.Count(p => string.Equals(p.RuleId, target.RuleId, StringComparison.OrdinalIgnoreCase)));
        Assert.True(session.Undo());

        // 3. All
        Assert.True(session.Apply(DecorWorkspaceModel.BuildRemovePieceOp(doc, initial, target.PieceId, DecorRefineScope.All)));
        DecorSolution solAll = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(0, solAll.Pieces.Count(p => string.Equals(p.RuleId, target.RuleId, StringComparison.OrdinalIgnoreCase)));
        Assert.True(session.Undo());
        DecorSolution solRestored = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(allCount, solRestored.Pieces.Count(p => string.Equals(p.RuleId, target.RuleId, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void MakeItMine_FreezesPieceToBrushesAndUndoesAtomically()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution initial = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        DecorSolvedPiece piece = initial.Pieces[0];
        int brushesBefore = doc.Brushes.Count;

        FreezeDecorPieceOp freezeOp = DecorWorkspaceModel.BuildMakeItMineOp(doc, piece);
        Assert.True(session.Apply(freezeOp));
        Assert.True(doc.Brushes.Count > brushesBefore);
        // It made real brushes, so the editor must still rebuild the map for it.
        Assert.False(session.LastTransitionWasDecorOnly);
        Assert.NotEmpty(freezeOp.CreatedBrushIds);

        // Piece is suppressed from subsequent solves so it never duplicates.
        DecorSolution afterFreeze = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Null(DecorWorkspaceModel.FindPieceById(afterFreeze, piece.PieceId));

        // 1-step undo removes the frozen brush(es) AND restores the procedural piece.
        Assert.True(session.Undo());
        Assert.Equal(brushesBefore, doc.Brushes.Count);
        DecorSolution afterUndo = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.NotNull(DecorWorkspaceModel.FindPieceById(afterUndo, piece.PieceId));
    }

    // =============================================================================================
    //  5. Step 3 Room Card Overrides, Per-Layer Hide/Re-roll & Stale Override Cleanup (D16)
    // =============================================================================================

    [Fact]
    public void RoomCard_OverridesPerLayerVisibilityRerollAndResetWorkIndependently()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        InterpretedRoom room1 = map.Rooms[0];
        InterpretedRoom room2 = map.Rooms[1];

        DecorSolution baseSol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog, keepEditable: true);
        DecorRoomCardModel cardInitial = DecorWorkspaceModel.BuildRoomCardModel(doc, room1, baseSol);
        Assert.False(cardInitial.HasAnyOverride);
        Assert.False(cardInitial.DetailOverridden);
        Assert.All(cardInitial.Layers, l => Assert.True(l.Visible));

        // Override Room 1 theme & dials; Room 2 stays inherited
        Assert.True(session.Apply(DecorWorkspaceModel.BuildSetRoomOverrideOp(
            doc, room1.Id, themeId: "foundry", detail: 0.85f, wear: 0.9f)));
        DecorRoomCardModel cardOver = DecorWorkspaceModel.BuildRoomCardModel(doc, room1, baseSol);
        DecorRoomCardModel cardRoom2 = DecorWorkspaceModel.BuildRoomCardModel(doc, room2, baseSol);
        Assert.True(cardOver.HasAnyOverride);
        Assert.Equal("foundry", cardOver.ThemeIdOverride);
        Assert.True(cardOver.DetailOverridden);
        Assert.Equal(0.85f, cardOver.EffectiveDetail);
        Assert.False(cardRoom2.HasAnyOverride);

        // Toggle Sweep layer hidden in Room 1 ONLY and run incremental SolveRoom
        Assert.True(session.Apply(DecorWorkspaceModel.BuildToggleRoomLayerVisibilityOp(doc, room1.Id, DecorKitRuleKind.Sweep, visible: false)));
        DecorSolution hiddenSweepSol = DecorSolver.SolveRoom(doc, map, room1.Id, cathedral, existing: baseSol, themeCatalog: catalog, keepEditable: true);
        Assert.Equal(0, hiddenSweepSol.Pieces.Count(p => p.RoomId == room1.Id && p.LayerKind == DecorKitRuleKind.Sweep));
        Assert.True(hiddenSweepSol.Pieces.Any(p => p.RoomId == room2.Id && p.LayerKind == DecorKitRuleKind.Sweep),
            "Hiding Sweeps in Room 1 must not hide Sweeps in Room 2.");

        DecorRoomCardModel cardHidden = DecorWorkspaceModel.BuildRoomCardModel(doc, room1, hiddenSweepSol);
        Assert.False(cardHidden.Layers.First(l => l.Kind == DecorKitRuleKind.Sweep).Visible);

        // Re-roll Room 1 seed alone
        int seedBefore = cardHidden.EffectiveSeed;
        Assert.True(session.Apply(DecorWorkspaceModel.BuildRerollRoomSeedOp(doc, room1.Id)));
        DecorRoomCardModel cardRerolled = DecorWorkspaceModel.BuildRoomCardModel(doc, room1, hiddenSweepSol);
        Assert.True(cardRerolled.SeedOverridden);
        Assert.NotEqual(seedBefore, cardRerolled.EffectiveSeed);

        // Reset Room 1 to map defaults in one undoable op
        Assert.True(session.Apply(DecorWorkspaceModel.BuildResetRoomOverrideOp(doc, room1.Id)));
        DecorRoomCardModel cardReset = DecorWorkspaceModel.BuildRoomCardModel(doc, room1, hiddenSweepSol);
        Assert.False(cardReset.HasAnyOverride);
        Assert.True(session.Undo());
        Assert.True(DecorWorkspaceModel.BuildRoomCardModel(doc, room1, hiddenSweepSol).HasAnyOverride);
    }

    [Fact]
    public void OrphanedOverrides_AreListedAndCleanedInOneUndoableStep()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();

        // Author two stale overrides pointing to anchors that do not exist.
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPinPieceOp(doc, "room:99:pillar:99:torch_sconce", true)));
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPinPieceOp(doc, "room:88:wallrun:77:skirting_bevel", true)));

        DecorSolution solWithOrphans = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        IReadOnlyList<DecorOrphanedOverride> orphans = DecorWorkspaceModel.GetOrphanedOverrides(solWithOrphans);
        Assert.Equal(2, orphans.Count);

        Assert.True(session.Apply(DecorWorkspaceModel.BuildRemoveStaleOverridesOp(doc, solWithOrphans)));
        DecorSolution solClean = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Empty(DecorWorkspaceModel.GetOrphanedOverrides(solClean));

        // 1-step undo restores both stale overrides cleanly.
        Assert.True(session.Undo());
        DecorSolution solRestored = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);
        Assert.Equal(2, DecorWorkspaceModel.GetOrphanedOverrides(solRestored).Count);
    }

    // =============================================================================================
    //  6. D3 Mask Painting (Wear, Moss, Damage, NoDecoration, Erase) & Undo
    // =============================================================================================

    [Fact]
    public void MaskPaintingD3_AllBrushKindsStampSolveAndUndoCleanly()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        InterpretedRoom room1 = map.Rooms[0];
        DecorSolution baseSol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog, keepEditable: true);

        // Pick a real solved surface run in Room 1 and a real piece in Room 1.
        DecorSolvedSurface? targetSurf = baseSol.Surfaces.FirstOrDefault(s => s.RoomId == room1.Id && s.BlendMaskRgba is { Length: > 0 });
        Assert.NotNull(targetSurf);
        InterpretedSurfaceRun run = map.Surfaces.First(s => s.Id == targetSurf!.SurfaceRunId);
        Vector3 surfCenter = (run.BoundsMin + run.BoundsMax) * 0.5f;

        // 1. Paint Wear
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.Wear, surfCenter, radius: 128f, strength: 0.9f, roomId: room1.Id)));
        Assert.Single(doc.Decor.Recipe.PaintedMasks);
        Assert.Equal("wear", doc.Decor.Recipe.PaintedMasks[0].Channel);
        DecorSolution wearSol = DecorSolver.SolveRoom(doc, map, room1.Id, cathedral, existing: baseSol, themeCatalog: catalog, keepEditable: true);
        Assert.NotEqual(baseSol.SolutionFingerprint, wearSol.SolutionFingerprint);

        // 2. Paint Moss
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.Moss, surfCenter, radius: 128f, strength: 0.85f, roomId: room1.Id)));
        Assert.Equal(2, doc.Decor.Recipe.PaintedMasks.Count);
        Assert.Equal("moss", doc.Decor.Recipe.PaintedMasks[1].Channel);

        // 3. Paint Damage
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.Damage, surfCenter, radius: 96f, strength: 0.75f, roomId: room1.Id)));
        Assert.Equal(3, doc.Decor.Recipe.PaintedMasks.Count);
        Assert.Equal("damage", doc.Decor.Recipe.PaintedMasks[2].Channel);

        // 4. Paint NoDecoration right onto an unpinned piece's center -> piece disappears on SolveRoom!
        DecorSolvedPiece victim = baseSol.Pieces.First(p => p.RoomId == room1.Id && !p.IsPinned);
        Vector3 victimCenter = (victim.BoundsMin + victim.BoundsMax) * 0.5f;
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.NoDecoration, victimCenter, radius: 128f, strength: 1.0f, roomId: room1.Id)));
        Assert.Equal("no_decoration", doc.Decor.Recipe.PaintedMasks[^1].Channel);
        DecorSolution noDecorSol = DecorSolver.SolveRoom(doc, map, room1.Id, cathedral, existing: baseSol, themeCatalog: catalog, keepEditable: true);
        Assert.Null(DecorWorkspaceModel.FindPieceById(noDecorSol, victim.PieceId));

        // 5. Paint Erase right over the NoDecoration stamp -> stamp removed, piece comes back!
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.Erase, victimCenter, radius: 128f, strength: 1.0f, roomId: room1.Id)));
        DecorSolution erasedSol = DecorSolver.SolveRoom(doc, map, room1.Id, cathedral, existing: baseSol, themeCatalog: catalog, keepEditable: true);
        Assert.NotNull(DecorWorkspaceModel.FindPieceById(erasedSol, victim.PieceId));

        // Undo Erase -> piece suppressed again!
        Assert.True(session.Undo());
        DecorSolution afterUndoErase = DecorSolver.SolveRoom(doc, map, room1.Id, cathedral, existing: baseSol, themeCatalog: catalog, keepEditable: true);
        Assert.Null(DecorWorkspaceModel.FindPieceById(afterUndoErase, victim.PieceId));

        // Clear all painted masks in 1 undoable step, then undo!
        Assert.True(session.Apply(DecorWorkspaceModel.BuildClearPaintedMasksOp(doc)));
        Assert.Empty(doc.Decor.Recipe.PaintedMasks);
        Assert.True(session.Undo());
        Assert.Equal(4, doc.Decor.Recipe.PaintedMasks.Count);

        // Erase on an empty area stamps negative wear & moss to clear procedural weathering
        Assert.True(session.Apply(DecorWorkspaceModel.BuildClearPaintedMasksOp(doc)));
        Assert.True(session.Apply(DecorWorkspaceModel.BuildPaintDecorMaskOp(
            doc, DecorMaskBrushKind.Erase, surfCenter, radius: 64f, strength: 0.7f, roomId: room1.Id)));
        Assert.Equal(2, doc.Decor.Recipe.PaintedMasks.Count);
        Assert.All(doc.Decor.Recipe.PaintedMasks, m => Assert.True(m.Strength < 0f));
    }

    // =============================================================================================
    //  7. Step 4 Finish Summary, Bake Materials & Reset Decoration (D15 Step 4)
    // =============================================================================================

    [Fact]
    public void FinishSummary_BakeMaterialsAndResetDecoration_WorkAndUndoCleanly()
    {
        (VmapDocument doc, VmapEditSession session, InterpretedMap map, DecorThemeCatalog catalog, DecorThemePack cathedral) = CreateSolvedFixture();
        DecorSolution sol = DecorSolver.Solve(doc, map, cathedral, themeCatalog: catalog);

        DecorFinishSummary summary = DecorWorkspaceModel.BuildFinishSummary(doc, map, sol, cathedral);
        Assert.Equal(cathedral.Id, summary.ThemeId);
        Assert.Equal(cathedral.DisplayName, summary.ThemeDisplayName);
        Assert.Equal(sol.Pieces.Count, summary.PiecesCount);
        Assert.Equal(sol.Lights.Count, summary.LightsCount);
        Assert.True(summary.RoomsCount >= 2);
        Assert.True(summary.FairnessPassed);
        Assert.Equal(12, summary.ShortFingerprint.Length);
        Assert.Equal(4, summary.Checklist.Count);

        // Bake materials into map faces -> undoable in 1 step
        BakeDecorMaterialsOp bakeOp = DecorWorkspaceModel.BuildBakeMaterialsOp(doc, sol);
        Assert.True(session.Apply(bakeOp));
        Assert.True(bakeOp.BakedFaceCount > 0);
        Assert.True(session.Undo());

        // Reset decoration resets recipe while preserving Step 1 corrections by default
        Assert.True(session.Apply(new SetDecorCorrectionOp("room:1", roomName: "Main Nave")));
        Assert.True(session.Apply(DecorWorkspaceModel.BuildResetDecorationOp(doc, preserveCorrections: true)));
        Assert.True(doc.Decor.Recipe.IsDefault);
        Assert.Single(doc.Decor.Corrections);
        Assert.True(session.Undo());
        Assert.Equal(cathedral.Id, doc.Decor.Recipe.ThemeId);
    }

    // =============================================================================================
    //  8. Command Finder, EditorHudShell Loaded Check & Architectural Gates
    // =============================================================================================

    [Fact]
    public void CommandFinder_RegistersEditorDecorateAndEditorStyleEditor()
    {
        IReadOnlyList<EditorCommandEntry> catalog = EditorCommandFinderModel.DefaultCatalog;
        Assert.Contains(catalog, e => string.Equals(e.Command, "editor_decorate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(catalog, e => string.Equals(e.Command, "editor_style_editor", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<EditorCommandEntry> decorHits = EditorCommandFinderModel.Search("editor_decorate");
        Assert.NotEmpty(decorHits);
        Assert.Equal("editor_decorate", decorHits[0].Command);

        IReadOnlyList<EditorCommandEntry> styleEditorHits = EditorCommandFinderModel.Search("editor_style_editor");
        Assert.NotEmpty(styleEditorHits);
        Assert.Equal("editor_style_editor", styleEditorHits[0].Command);
    }

    [Fact]
    public void EditorHudShell_LoadsDecorateWorkspace_AndNewDecorPanelsHaveZeroProcessOrGodotLeak()
    {
        string shellPath = Path.Combine(TestPaths.RepoRoot, "game", "editor", "hud", "EditorHudShell.cs");
        string shellText = File.ReadAllText(shellPath);

        // Verify EditorWorkspace.Decorate is marked loaded in _loadedWorkspaces and EditorDecorateWorkspace is mounted.
        Assert.Contains("EditorWorkspace.Decorate,", shellText);
        Assert.Contains("EditorDecorateWorkspace", shellText);
        Assert.Contains("editor_decorate", shellText);
        Assert.Contains("editor_style_editor", shellText);

        // Verify zero _Process methods in all new Phase 4 Decorate panel files.
        string[] panelFiles =
        {
            Path.Combine(TestPaths.RepoRoot, "game", "decor", "EditorDecorStylePanel.cs"),
            Path.Combine(TestPaths.RepoRoot, "game", "decor", "EditorDecorRoomPanel.cs"),
            Path.Combine(TestPaths.RepoRoot, "game", "decor", "EditorDecorEditPanel.cs"),
            Path.Combine(TestPaths.RepoRoot, "game", "decor", "EditorDecorFinishPanel.cs"),
            Path.Combine(TestPaths.RepoRoot, "game", "decor", "EditorDecorateWorkspace.cs"),
        };
        foreach (string file in panelFiles)
        {
            Assert.True(File.Exists(file), $"Expected panel file '{file}' to exist.");
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("void _Process(", text);
            Assert.DoesNotContain("void _PhysicsProcess(", text);
        }

        // Verify zero Godot references in src/VortexArena.Decor/DecorWorkspaceModel.cs.
        string modelPath = Path.Combine(TestPaths.RepoRoot, "src", "VortexArena.Decor", "DecorWorkspaceModel.cs");
        string modelText = File.ReadAllText(modelPath);
        Assert.DoesNotContain("using Godot", modelText);
    }

    // =============================================================================================
    //  Internal Assertion Helpers
    // =============================================================================================

    private static void AssertValidRgb(Vector3 c)
    {
        Assert.True(float.IsFinite(c.X) && c.X is >= 0f and <= 1f, $"Invalid R: {c.X}");
        Assert.True(float.IsFinite(c.Y) && c.Y is >= 0f and <= 1f, $"Invalid G: {c.Y}");
        Assert.True(float.IsFinite(c.Z) && c.Z is >= 0f and <= 1f, $"Invalid B: {c.Z}");
    }

    private static DecorSolvedPiece FindMultiRoomRulePiece(DecorSolution sol, bool swappable = false)
    {
        var byRule = sol.Pieces
            .Where(static p => !string.IsNullOrWhiteSpace(p.RuleId))
            .Where(p => !swappable || DecorWorkspaceModel.GetCompatibleSwapIds(p.LayerKind, p.ProfileOrModuleId, p.TargetClass).Count > 1)
            .GroupBy(static p => p.RuleId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Select(static p => p.RoomId).Distinct().Count() >= 2);

        Assert.NotNull(byRule);
        return byRule!.OrderBy(static p => p.RoomId).ThenBy(static p => p.PieceId, StringComparer.Ordinal).First();
    }

    [Fact]
    public void StyleGeneratorsAreRepeatableUndoableAndPreserveHandEdits()
    {
        var (doc, session, _, _, theme) = CreateSolvedFixture();
        doc.Decor.Recipe.KeepCustomTextures = true;
        var original = doc.Decor.Recipe.Clone();
        Assert.True(session.Apply(DecorWorkspaceModel.GenerateStyle(doc, theme, -451, true)));
        var aged = doc.Decor.Recipe.Clone();
        Assert.True(aged.KeepCustomTextures);
        Assert.Equal(-451, aged.Seed);
        Assert.True(aged.Greenery > 0.7f && aged.Wear > 0.6f);
        Assert.Contains(theme.Variants, v => v.Id == aged.VariantId);
        Assert.True(session.Undo());
        Assert.Equal(original.Seed, doc.Decor.Recipe.Seed);
        Assert.Equal(original.Wear, doc.Decor.Recipe.Wear);
        Assert.True(session.Apply(DecorWorkspaceModel.GenerateStyle(doc, theme, -451, false)));
        Assert.True(doc.Decor.Recipe.Greenery < 0.15f && doc.Decor.Recipe.Wear < 0.33f);
        Assert.True(session.Apply(DecorWorkspaceModel.GenerateStyle(doc, theme, -451, true)));
        var r = doc.Decor.Recipe;
        Assert.Equal((aged.VariantId, aged.Greenery, aged.Detail, aged.Clutter, aged.Wear, aged.LightWarmth, aged.Brightness),
            (r.VariantId, r.Greenery, r.Detail, r.Clutter, r.Wear, r.LightWarmth, r.Brightness));
    }

    [Fact]
    public async Task PreviewQueueCoalescesEditsAndNeverReadsTheMutableDocument()
    {
        var (doc, _, map, catalog, theme) = CreateSolvedFixture();
        var queue = new DecorPreviewQueue(doc, map);
        var settings = new DecorFairnessSettings();
        foreach (int seed in new[] { 1, 2, 3 })
        {
            doc.Decor.Recipe.Seed = seed;
            queue.Submit(doc.Decor.Recipe, theme, catalog, settings);
        }
        var expected = DecorSolver.Solve(doc, map, theme, themeCatalog: catalog, fairnessSettings: settings);
        doc.Decor.Recipe.Seed = 4;
        doc.Brushes.Clear();
        DecorPreviewQueue.Result? result;
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((result = queue.TryTake()) == null) await Task.Delay(5, timeout.Token);
        Assert.Null(result.Error);
        Assert.Equal(expected.SolutionFingerprint, result.Solution!.SolutionFingerprint);
        Assert.False(queue.Pending);
    }

    private static async Task<DecorPreviewQueue.Result> Finished(DecorPreviewQueue queue)
    {
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
        DecorPreviewQueue.Result? result;
        while ((result = queue.TryTake()) == null) await Task.Delay(5, timeout.Token);
        return result;
    }

    [Fact]
    public async Task BackgroundInterpretationMatchesADirectOneAndIgnoresLaterEdits()
    {
        var (doc, _, _, catalog, theme) = CreateSolvedFixture();
        var direct = MapInterpreter.Interpret(doc);
        var settings = new DecorFairnessSettings();
        var expected = DecorSolver.Solve(doc, direct, theme, themeCatalog: catalog, fairnessSettings: settings);
        var recipe = doc.Decor.Recipe.Clone();

        var job = new DecorInterpretJob(doc);
        doc.Brushes.Clear();
        doc.Entities.Clear();
        var read = job.Take();

        Assert.Null(read.Error);
        Assert.NotEmpty(read.Map.Surfaces);
        Assert.Equal(direct.ComputeFingerprint(), read.Fingerprint);

        // The queue solves against the copy the job made, not the emptied document.
        var queue = new DecorPreviewQueue(read);
        queue.Submit(recipe, theme, catalog, settings);
        var result = await Finished(queue);
        Assert.Null(result.Error);
        Assert.Equal(expected.SolutionFingerprint, result.Solution!.SolutionFingerprint);
    }

    [Fact]
    public async Task PreviewQueuePreparesOnlyTheRequestThatWillBeShown()
    {
        var (doc, _, map, catalog, theme) = CreateSolvedFixture();
        var queue = new DecorPreviewQueue(doc, map);
        var settings = new DecorFairnessSettings();
        using var started = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        int caller = Environment.CurrentManagedThreadId, worker = caller, skipped = 0;

        queue.Submit(doc.Decor.Recipe, theme, catalog, settings, prepare: (_, _) =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return "outdated";
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal("Building materials", queue.Stage);
        queue.Submit(doc.Decor.Recipe, theme, catalog, settings, prepare: (_, _) => { skipped++; return null; });
        queue.Submit(doc.Decor.Recipe, theme, catalog, settings, prepare: (copy, solution) =>
        {
            worker = Environment.CurrentManagedThreadId;
            Assert.NotSame(doc, copy);
            Assert.Equal(doc.Brushes.Count, copy.Brushes.Count);
            return solution;
        });
        Assert.Equal("Waiting for previous edit", queue.Stage);
        release.Set();

        var result = await Finished(queue);
        Assert.Null(queue.Stage);
        Assert.Null(result.PrepareError);
        Assert.Same(result.Solution, result.Prepared);
        Assert.NotEqual(caller, worker);
        Assert.Equal(0, skipped);
    }

    [Fact]
    public async Task PreviewQueueKeepsTheSolutionWhenPreparationFails()
    {
        var (doc, _, map, catalog, theme) = CreateSolvedFixture();
        var queue = new DecorPreviewQueue(doc, map);
        queue.Submit(doc.Decor.Recipe, theme, catalog, new DecorFairnessSettings(),
            prepare: (_, _) => throw new InvalidOperationException("no"));
        var result = await Finished(queue);
        Assert.NotNull(result.Solution);
        Assert.Null(result.Error);
        Assert.Null(result.Prepared);
        Assert.IsType<InvalidOperationException>(result.PrepareError);
    }
}
