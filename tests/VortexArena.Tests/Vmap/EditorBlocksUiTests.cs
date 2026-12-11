using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Comprehensive xUnit test suite for Phase 3 Blocks Workspace UI &amp; Interaction (K4, K5, K6, K8 &amp; O4-B):
/// <list type="bullet">
///   <item><b>K4:</b> 9-slot hotbar, crosshair raycast, refusal messages (too far, player standing there,
///         open air, brush break refusal, drag cap), Solid/Hollow/Frame fill counts &amp; ops, Hold-LMB box
///         break, MMB eyedropper pick, and formatted readouts.</item>
///   <item><b>K5:</b> Palette search (materials, gameplay pieces, lights, saved builds), slot assignment,
///         4 built-in starter stamps, deterministic <c>.vbuild</c> serialize/parse/capture, and atomic
///         rotated stamping with single-step undo/redo.</item>
///   <item><b>K6:</b> All 16 gameplay pieces on the block grid, single-click <see cref="AddObjectsOp"/>
///         placement, two-click Jump Pad with live <see cref="VmapEntityLinks.ComputeJumpPadArc"/> ballistic
///         arc &amp; block-ceiling detection, and two-click Teleporter pairing.</item>
///   <item><b>K8:</b> Block size 16 / 32 / 64u switching and mixing blocks cleanly with brushes.</item>
///   <item><b>O4-B:</b> Default workspace resolves to <see cref="EditorWorkspace.Blocks"/> when loaded,
///         while honoring <c>cl_editor_workspace_default</c> overrides.</item>
/// </list>
/// </summary>
public class EditorBlocksUiTests
{
    private static VmapBrush MakeBoxBrush(Vector3 mins, Vector3 maxs, int id = 1, string material = "textures/exx/base_wall01")
    {
        var b = new VmapBrush { Id = id, ContentFlags = 1 };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
        });
        Face(new Vector3(1, 0, 0), maxs.X);
        Face(new Vector3(-1, 0, 0), -mins.X);
        Face(new Vector3(0, 1, 0), maxs.Y);
        Face(new Vector3(0, -1, 0), -mins.Y);
        Face(new Vector3(0, 0, 1), maxs.Z);
        Face(new Vector3(0, 0, -1), -mins.Z);
        return b;
    }

    // =========================================================================
    //  K4 & K8 — Aim raycast against BOTH blocks & brushes, refusal solver
    // =========================================================================

    [Fact]
    public void EvaluateAim_HitsBlockAndResolvesPlacementAndBreakCleanly()
    {
        var doc = new VmapDocument();
        doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "stone", BlockShape.Block);

        var state = new BlockBuildToolState();
        // Eye at X=0, Y=16, Z=16 looking +X straight into block (2, 0, 0) spanning X=[64..96]
        BlocksAimResult aim = state.EvaluateAim(
            doc,
            eyeOrigin: new Vector3(0f, 16f, 16f),
            eyeDir: Vector3.UnitX,
            reachUnits: 512f);

        Assert.True(aim.HasHit);
        Assert.Equal(BlocksHitKind.Block, aim.HitKind);
        Assert.Equal(new BlockCoord(2, 0, 0), aim.HitCell);
        Assert.Equal(new BlockCoord(1, 0, 0), aim.PlaceCell);
        Assert.Equal(-Vector3.UnitX, aim.FaceNormal);
        Assert.True(aim.CanPlace);
        Assert.True(aim.CanBreak);
        Assert.Null(aim.PlaceRefusal);
        Assert.Null(aim.BreakRefusal);
        Assert.False(aim.Readout.HasRefusal);
        Assert.Contains("Brick Wall", aim.Readout.Title);
    }

    [Fact]
    public void EvaluateAim_K8MixesBlocksWithBrushes_AllowsPlaceAgainstBrushRefusesBrushBreak()
    {
        var doc = new VmapDocument();
        // Solid brush wall spanning X=[128..160], Y=[0..128], Z=[0..128]
        doc.Brushes.Add(MakeBoxBrush(new Vector3(128f, 0f, 0f), new Vector3(160f, 128f, 128f), id: 10));

        var session = new VmapEditSession(doc);
        var state = new BlockBuildToolState();

        BlocksAimResult aim = state.EvaluateAim(
            doc,
            eyeOrigin: new Vector3(32f, 48f, 48f),
            eyeDir: Vector3.UnitX,
            reachUnits: 512f);

        Assert.True(aim.HasHit);
        Assert.Equal(BlocksHitKind.Brush, aim.HitKind);
        Assert.Equal(10, aim.HitBrushId);
        // Brush -X face sits at X=128 -> snapped outside cell is X=3 ([96..128]), Y=1 ([32..64]), Z=1 ([32..64])
        Assert.Equal(new BlockCoord(3, 1, 1), aim.PlaceCell);
        Assert.True(aim.CanPlace);
        Assert.False(aim.CanBreak);
        Assert.Equal(BlockBuildToolState.RefusalBrushBreak, aim.BreakRefusal);
        Assert.Null(state.BuildBreakOp(aim));

        // Placing a block against the brush commits cleanly without touching brush GeometryVersion!
        uint geomBefore = session.GeometryVersion;
        IVmapOp? placeOp = state.BuildPlaceOp(doc, aim);
        Assert.NotNull(placeOp);
        Assert.True(session.Apply(placeOp!));
        Assert.Equal(geomBefore, session.GeometryVersion);
        Assert.False(doc.Blocks.GetCell(3, 1, 1).IsEmpty);
        Assert.Single(doc.Brushes);
    }

    [Fact]
    public void EvaluateAim_PicksCloserOfBlockAndBrush()
    {
        var doc = new VmapDocument();
        // Brush at X=[128..160]
        doc.Brushes.Add(MakeBoxBrush(new Vector3(128f, 0f, 0f), new Vector3(160f, 64f, 64f), id: 7));
        // Block behind brush at X=6 ([192..224])
        doc.Blocks.SetCell(new BlockCoord(6, 0, 0), "brick");

        var state = new BlockBuildToolState();
        BlocksAimResult brushCloser = state.EvaluateAim(doc, new Vector3(16f, 16f, 16f), Vector3.UnitX, reachUnits: 512f);
        Assert.Equal(BlocksHitKind.Brush, brushCloser.HitKind);

        // Now place a block in front of the brush at X=2 ([64..96]) -> block wins!
        doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "stone");
        BlocksAimResult blockCloser = state.EvaluateAim(doc, new Vector3(16f, 16f, 16f), Vector3.UnitX, reachUnits: 512f);
        Assert.Equal(BlocksHitKind.Block, blockCloser.HitKind);
        Assert.Equal(new BlockCoord(2, 0, 0), blockCloser.HitCell);
    }

    [Fact]
    public void EvaluateAim_RefusesOpenAirTooFarAndPlayerStandingThere()
    {
        var doc = new VmapDocument();
        var state = new BlockBuildToolState();

        // 1) Open air
        BlocksAimResult air = state.EvaluateAim(doc, Vector3.Zero, Vector3.UnitX, reachUnits: 256f);
        Assert.False(air.HasHit);
        Assert.False(air.CanPlace);
        Assert.False(air.CanBreak);
        Assert.Equal(BlockBuildToolState.RefusalNothingToBreak, air.BreakRefusal);
        Assert.True(air.Readout.HasRefusal);

        // 2) Too far (block at X=20 => 640u away, reach = 256u)
        doc.Blocks.SetCell(new BlockCoord(20, 0, 0), "stone");
        BlocksAimResult far = state.EvaluateAim(doc, new Vector3(0f, 16f, 16f), Vector3.UnitX, reachUnits: 256f);
        Assert.True(far.HasHit);
        Assert.False(far.CanPlace);
        Assert.False(far.CanBreak);
        Assert.Equal(BlockBuildToolState.RefusalTooFar, far.PlaceRefusal);
        Assert.Equal(BlockBuildToolState.RefusalTooFar, far.BreakRefusal);
        Assert.Equal(BlockBuildToolState.RefusalTooFar, far.Readout.RefusalText);

        // 3) Player standing inside PlaceCell (1, 0, 0) = [32..64, 0..32, 0..32]
        doc.Blocks.SetCell(new BlockCoord(2, 0, 0), "stone");
        Vector3 pMins = new(40f, 4f, 0f);
        Vector3 pMaxs = new(72f, 36f, 69f);
        BlocksAimResult blocked = state.EvaluateAim(doc, new Vector3(0f, 16f, 16f), Vector3.UnitX, pMins, pMaxs, reachUnits: 512f);
        Assert.True(blocked.HasHit);
        Assert.False(blocked.CanPlace);
        Assert.True(blocked.CanBreak);
        Assert.Equal(BlockBuildToolState.RefusalPlayerStanding, blocked.PlaceRefusal);
        Assert.Null(state.BuildPlaceOp(doc, blocked));

        // 4) Player standing ON TOP of cell (1,0,0) (feet at Z=32) does NOT falsely block placing at Z=0 ([0..32])!
        Vector3 aboveMins = new(34f, 2f, 32f);
        Vector3 aboveMaxs = new(62f, 30f, 101f);
        BlocksAimResult clearAbove = state.EvaluateAim(doc, new Vector3(0f, 16f, 16f), Vector3.UnitX, aboveMins, aboveMaxs, reachUnits: 512f);
        Assert.True(clearAbove.CanPlace);
        Assert.Null(clearAbove.PlaceRefusal);
    }

    // =========================================================================
    //  K4 — Hold-RMB Fill (Solid / Hollow / Frame), Hold-LMB Box Break & Pick
    // =========================================================================

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(4, 1, 1)]
    [InlineData(4, 4, 1)]
    [InlineData(4, 2, 3)]
    [InlineData(3, 3, 3)]
    [InlineData(5, 4, 3)]
    public void ComputeFillCount_MatchesBruteForceFillBlocksOpAcrossAllModes(int w, int d, int h)
    {
        var min = new BlockCoord(0, 0, 0);
        var max = new BlockCoord(w - 1, d - 1, h - 1);

        foreach (BlockFillMode mode in BlockBuildToolState.FillModes)
        {
            long expected = 0;
            for (int z = min.Z; z <= max.Z; z++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int x = min.X; x <= max.X; x++)
            {
                if (FillBlocksOp.IsIncludedInMode(new BlockCoord(x, y, z), min, max, mode))
                    expected++;
            }

            long actual = BlockBuildToolState.ComputeFillCount(min, max, mode);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void HoldRmbFillAndHoldLmbBreak_ComputeExactCountsApplyAtomicallyAndRespectSafetyCap()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);
        var state = new BlockBuildToolState();

        // Floor anchor at (0,0,-1) .. (3,3,-1) so rays hit cells at Z=0
        for (int x = 0; x < 4; x++)
        for (int y = 0; y < 4; y++)
            doc.Blocks.SetCell(new BlockCoord(x, y, -1), "floor");

        // Start Hold-RMB fill at (0, 0, 0), drag to (3, 3, 2) -> 4x4x3
        doc.Blocks.SetCell(new BlockCoord(3, 3, 1), "floor");
        state.BeginPlaceDrag(new BlockCoord(0, 0, 0));

        // Ray straight down onto top face of (3,3,1) so PlaceCell == (3,3,2)
        Vector3 eyeDown = new(3.5f * 32f, 3.5f * 32f, 200f);

        state.SetFillMode(BlockFillMode.Solid);
        BlocksAimResult solidAim = state.EvaluateAim(doc, eyeDown, -Vector3.UnitZ, reachUnits: 512f);
        Assert.True(solidAim.IsDragActive);
        Assert.Equal(48, solidAim.AffectedBlockCount);
        Assert.Equal(new Vector3(128f, 128f, 96f), solidAim.BoxWorldSize);
        Assert.Contains("4×4×3 Solid (48 blocks)", solidAim.Readout.Title);

        // Cycle wheel -> Hollow (48 - 2*2*1 = 44)
        state.CycleFillMode(+1);
        Assert.Equal(BlockFillMode.Hollow, state.ActiveFillMode);
        BlocksAimResult hollowAim = state.EvaluateAim(doc, eyeDown, -Vector3.UnitZ, reachUnits: 512f);
        Assert.Equal(44, hollowAim.AffectedBlockCount);
        Assert.Contains("Hollow (44 blocks)", hollowAim.Readout.Title);

        // Cycle wheel -> Frame (4x4x3: 48 - 4 - (2*2*1 + 2*2*1 + 2*2*2) = 48 - 4 - 16 = 28)
        state.CycleFillMode(+1);
        Assert.Equal(BlockFillMode.Frame, state.ActiveFillMode);
        BlocksAimResult frameAim = state.EvaluateAim(doc, eyeDown, -Vector3.UnitZ, reachUnits: 512f);
        Assert.Equal(28, frameAim.AffectedBlockCount);
        Assert.Contains("Frame (28 blocks)", frameAim.Readout.Title);

        // Commit Hollow room via BuildPlaceOp -> ONE undo step!
        state.SetFillMode(BlockFillMode.Hollow);
        hollowAim = state.EvaluateAim(doc, eyeDown, -Vector3.UnitZ, reachUnits: 512f);
        int countBefore = doc.Blocks.TotalBlockCount;
        IVmapOp? fillOp = state.BuildPlaceOp(doc, hollowAim);
        Assert.IsType<FillBlocksOp>(fillOp);
        Assert.True(session.Apply(fillOp!));
        // (3,3,1) was already occupied; interior (1..2, 1..2, 1) stayed empty -> hollow room verified!
        Assert.True(doc.Blocks.GetCell(1, 1, 1).IsEmpty);
        Assert.False(doc.Blocks.GetCell(0, 0, 0).IsEmpty);
        Assert.False(doc.Blocks.GetCell(3, 3, 2).IsEmpty);

        // Undo reverts the entire hollow fill in one step
        Assert.True(session.Undo());
        Assert.Equal(countBefore, doc.Blocks.TotalBlockCount);
        Assert.True(session.Redo());

        // Hold-LMB Box Break from (0,0,0) to (3,3,2) counts occupied cells and breaks all in one step
        state.CancelDrag();
        state.BeginBreakDrag(new BlockCoord(0, 0, 0));
        BlocksAimResult breakAim = state.EvaluateAim(doc, eyeDown, -Vector3.UnitZ, reachUnits: 512f);
        Assert.Equal(BlocksDragMode.BreakBox, breakAim.DragMode);
        Assert.True(breakAim.CanBreak);
        Assert.Equal(44, breakAim.AffectedBlockCount);
        IVmapBlockOp? breakOp = state.BuildBreakOp(breakAim);
        Assert.NotNull(breakOp);
        Assert.True(session.Apply(breakOp!));
        Assert.True(doc.Blocks.GetCell(0, 0, 0).IsEmpty);
        Assert.True(doc.Blocks.GetCell(3, 3, 2).IsEmpty);

        // Safety cap refusal (> 16384 blocks in one drag)
        state.CancelDrag();
        state.SetFillMode(BlockFillMode.Solid);
        state.BeginPlaceDrag(new BlockCoord(-30, -30, -30));
        doc.Blocks.SetCell(new BlockCoord(0, 0, -1), "floor");
        BlocksAimResult hugeAim = state.EvaluateAim(doc, new Vector3(16f, 16f, 64f), -Vector3.UnitZ, reachUnits: 512f);
        Assert.False(hugeAim.CanPlace);
        Assert.Equal(BlockBuildToolState.RefusalFillTooLarge, hugeAim.PlaceRefusal);
    }

    [Fact]
    public void MiddleClickPickFromBlock_CopiesMaterialShapeRotationAndFlagsIntoActiveSlot()
    {
        var layer = new VmapBlockLayer();
        layer.SetCell(new BlockCoord(0, 0, 0), "window", BlockShape.Slab, rotation: 3, flags: BlockCell.FlagTopHalf);

        var state = new BlockBuildToolState();
        state.SelectSlotOneBased(4);
        Assert.True(state.PickFromBlock(layer, layer.GetCell(0, 0, 0)));

        Assert.Equal(BlocksSlotKind.Material, state.ActiveSlot.Kind);
        Assert.Equal("window", state.ActiveSlot.ItemId);
        Assert.Equal(BlockMeaning.Window, state.ActiveSlot.Meaning);
        Assert.Equal(BlockShape.Slab, state.ActiveShape);
        Assert.Equal((byte)3, state.ActiveRotation);
        Assert.Equal(BlockCell.FlagTopHalf, state.ActiveFlags);
    }

    // =========================================================================
    //  K5 — Palette Search, Hotbar Slot Assignment & Saved Builds (.vbuild)
    // =========================================================================

    [Fact]
    public void PaletteSearchAndHotbarAssignment_FindMaterialsPiecesLightsAndBuilds()
    {
        var state = new BlockBuildToolState();
        Assert.Equal(9, state.Hotbar.Count);
        Assert.Equal("brick", state.Hotbar[0].ItemId);
        Assert.Equal("spawn_dm", state.Hotbar[7].ItemId);
        Assert.Equal("jump_pad", state.Hotbar[8].ItemId);

        // Search materials by meaning & display name
        IReadOnlyList<BlockMaterialDef> winHits = BlockBuildToolState.SearchMaterials("window");
        Assert.Contains(winHits, m => m.Id == "window");

        IReadOnlyList<BlockMaterialDef> lightHits = BlockBuildToolState.SearchMaterials("fixture");
        Assert.Contains(lightHits, m => m.Id == "lamp");

        // Search gameplay pieces & lights
        IReadOnlyList<BlocksGameplayPiece> pads = BlockBuildToolState.SearchGameplayPieces("jump");
        Assert.Contains(pads, p => p.Id == "jump_pad");
        IReadOnlyList<BlocksGameplayPiece> lightsOnly = BlockBuildToolState.SearchGameplayPieces(null, lightsOnly: true);
        Assert.Equal(2, lightsOnly.Count);
        Assert.All(lightsOnly, l => Assert.Equal("light", l.ClassName));

        // 4 built-in starter stamps exist and are searchable by tag/name
        Assert.Equal(4, VmapSavedBuildCatalog.BuiltIns.Count);
        Assert.Contains(state.SearchSavedBuilds("archway"), b => b.Id == "archway_gate");
        Assert.Contains(state.SearchSavedBuilds("stairs"), b => b.Id == "stair_flight");
        Assert.Contains(state.SearchSavedBuilds("cover"), b => b.Id == "cover_bunker");
        Assert.Contains(state.SearchSavedBuilds("alcove"), b => b.Id == "jumppad_alcove");

        // Assign saved build to slot 6 and verify wraparound slot cycling
        Assert.True(state.AssignSavedBuildToSlot("archway_gate", slotIndex: 5));
        Assert.Equal(BlocksSlotKind.SavedBuild, state.Hotbar[5].Kind);
        Assert.Equal("archway_gate", state.Hotbar[5].ItemId);

        state.SelectSlotOneBased(1);
        Assert.Equal(8, state.CycleSlot(-1));
        Assert.Equal(0, state.CycleSlot(+1));
    }

    [Fact]
    public void SavedBuild_CaptureSerializeParseAndStampWithRotationAndAtomicUndo()
    {
        // 1) All 4 built-in starter builds round-trip byte-identically through Serialize -> Parse -> Serialize
        foreach (VmapSavedBuild builtIn in VmapSavedBuildCatalog.BuiltIns)
        {
            string textA = builtIn.Serialize();
            VmapSavedBuild parsed = VmapSavedBuild.Parse(textA);
            Assert.Equal(builtIn.Name, parsed.Name);
            Assert.Equal(builtIn.BlockSize, parsed.BlockSize);
            Assert.Equal(builtIn.Cells.Count, parsed.Cells.Count);
            Assert.Equal(builtIn.Entities.Count, parsed.Entities.Count);
            Assert.Equal(textA, parsed.Serialize());
        }

        // 2) Capture a custom block + entity structure from a document
        var srcDoc = new VmapDocument();
        srcDoc.Blocks.SetCell(new BlockCoord(5, 10, 2), "brick", BlockShape.Block);
        srcDoc.Blocks.SetCell(new BlockCoord(6, 10, 2), "floor", BlockShape.Stairs, rotation: 0);
        srcDoc.Blocks.SetCell(new BlockCoord(5, 11, 3), "lamp", BlockShape.Slab, rotation: 1, flags: BlockCell.FlagTopHalf);
        var torch = new VmapEntity { Id = 1, ClassName = "light" };
        torch.Fields["classname"] = "light";
        torch.Fields["light"] = "220";
        torch.SetOrigin(new Vector3(5.5f * 32f, 10.5f * 32f, 2.5f * 32f));
        srcDoc.Entities.Add(torch);

        VmapSavedBuild captured = VmapSavedBuild.CaptureRegion(
            srcDoc,
            new BlockCoord(5, 10, 2),
            new BlockCoord(6, 11, 3),
            "Mini Torch Steps",
            new[] { "test", "stairs" });

        Assert.Equal(3, captured.Cells.Count);
        Assert.Single(captured.Entities);
        Assert.Equal(new BlockCoord(2, 2, 2), captured.Size);

        string serialized = captured.Serialize();
        Assert.True(VmapSavedBuild.TryParse(serialized, out VmapSavedBuild? reparsed, out string? err), err);
        Assert.NotNull(reparsed);
        Assert.Equal(serialized, reparsed!.Serialize());

        // Malformed .vbuild rejected cleanly
        Assert.False(VmapSavedBuild.TryParse("not_a_vbuild", out _, out string? badErr));
        Assert.NotNull(badErr);

        // 3) Stamp rotated 90° CCW at (10, 20, 0) into a fresh document and verify atomic single-step undo/redo!
        var dstDoc = new VmapDocument();
        var session = new VmapEditSession(dstDoc);
        IVmapBlockOp stampOp = VmapSavedBuild.BuildStampOp(dstDoc, reparsed, new BlockCoord(10, 20, 0), rotation: 1);
        Assert.IsType<CompositeVmapOp>(stampOp);
        Assert.True(session.Apply(stampOp));

        Assert.Equal(3, dstDoc.Blocks.TotalBlockCount);
        Assert.Single(dstDoc.Entities);

        // Original (dx=1, dy=0, dz=0) Stairs rot=0 in 2x2 footprint -> rot 90° CCW: (dx'=2-1-0=1, dy'=1, dz'=0), rot'=1!
        BlockCell rotStair = dstDoc.Blocks.GetCell(11, 21, 0);
        Assert.False(rotStair.IsEmpty);
        Assert.Equal(BlockShape.Stairs, rotStair.Shape);
        Assert.Equal((byte)1, rotStair.NormalizedRotation);

        // ONE undo removes BOTH all 3 blocks AND the light entity!
        Assert.True(session.Undo());
        Assert.Equal(0, dstDoc.Blocks.TotalBlockCount);
        Assert.Empty(dstDoc.Entities);

        // ONE redo restores BOTH all 3 blocks AND the light entity!
        Assert.True(session.Redo());
        Assert.Equal(3, dstDoc.Blocks.TotalBlockCount);
        Assert.Single(dstDoc.Entities);
    }

    // =========================================================================
    //  K6 — Gameplay Pieces on the Block Grid, 2-Click Jump Pad & Teleporter
    // =========================================================================

    [Fact]
    public void GameplayCatalog_ContainsAll16PiecesAndSingleClickPlacesPlayableEntitiesViaAddObjectsOp()
    {
        Assert.Equal(16, EditorBlocksGameplay.Catalog.Count);

        string[] requiredIds =
        {
            "spawn_dm", "spawn_red", "spawn_blue",
            "item_armor", "item_mega", "item_health",
            "weapon_rocket", "weapon_vortex", "weapon_electro", "weapon_shotgun",
            "jump_pad", "teleporter",
            "flag_red", "flag_blue",
            "light_point", "light_torch",
        };
        foreach (string id in requiredIds)
            Assert.True(EditorBlocksGameplay.TryGet(id, out _), $"Missing required gameplay piece '{id}'.");

        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);
        Assert.True(EditorBlocksGameplay.TryGet("spawn_dm", out BlocksGameplayPiece? dmSpawn));

        AddObjectsOp placeOp = EditorBlocksGameplay.BuildSingleClickPlaceOp(doc, dmSpawn, new BlockCoord(4, 2, 1), rotation: 2);
        Assert.True(session.Apply(placeOp));
        Assert.Single(doc.Entities);

        VmapEntity placed = doc.Entities[0];
        Assert.Equal("info_player_deathmatch", placed.ClassName);
        Assert.Equal("180", placed.Fields["angle"]);
        Assert.Equal(new Vector3(4.5f * 32f, 2.5f * 32f, 32f + 24f), placed.Origin());

        Assert.True(session.Undo());
        Assert.Empty(doc.Entities);
        Assert.True(session.Redo());
        Assert.Single(doc.Entities);
    }

    [Fact]
    public void TwoClickJumpPad_PlacesTriggerPushPreviewsBallisticArcDetectsBlockCeilingAndLinksTargetPosition()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        // Step 1: place trigger_push snapped to cell (0, 0, 0) via AddObjectsOp
        AddObjectsOp step1 = EditorBlocksGameplay.BuildJumpPadStep1Op(doc, new BlockCoord(0, 0, 0), out string targetName, out Vector3 padCenter);
        Assert.True(session.Apply(step1));
        Assert.Single(doc.Entities);
        Assert.Single(doc.Brushes); // trigger volume brush owned by trigger_push
        VmapEntity pad = doc.Entities[0];
        Assert.Equal("trigger_push", pad.ClassName);
        Assert.True(pad.IsBrushEntity);
        Assert.Equal(targetName, pad.Fields["target"]);

        var pending = new PendingTwoClickPlacement(
            BlocksPlacementMode.TwoClickJumpPad,
            "jump_pad",
            targetName,
            new BlockCoord(0, 0, 0),
            padCenter,
            pad.Id);

        // Preview ballistic arc to open platform at (256, 0, 128) -> clear flight!
        var landingSpot = new Vector3(256f, 0f, 128f);
        JumpPadArc clearArc = EditorBlocksGameplay.PreviewJumpPadArc(doc, pending, landingSpot);
        Assert.False(clearArc.HitsCeiling);
        Assert.False(clearArc.MissesTarget);
        Assert.True(clearArc.FlightTimeSeconds > 0.2f);
        Assert.True(clearArc.Points.Length >= 10);

        // Place a low block ceiling directly in the flight path -> preview flags HitsCeiling!
        for (int x = 1; x <= 6; x++)
            doc.Blocks.SetCell(new BlockCoord(x, 0, 3), "roof"); // Z = [96..128]
        JumpPadArc blockedArc = EditorBlocksGameplay.PreviewJumpPadArc(doc, pending, landingSpot);
        Assert.True(blockedArc.MissesTarget);
        Assert.True(blockedArc.HitsCeiling);

        // Clear the low ceiling, then Step 2 places target_position at landingSpot via AddObjectsOp
        for (int x = 1; x <= 6; x++)
            doc.Blocks.SetCell(new BlockCoord(x, 0, 3), BlockCell.Empty);

        AddObjectsOp step2 = EditorBlocksGameplay.BuildJumpPadStep2Op(doc, targetName, landingSpot);
        Assert.True(session.Apply(step2));
        Assert.Equal(2, doc.Entities.Count);

        // Full VmapEntityLinks resolution now computes the exact committed jump pad arc!
        JumpPadArc? committedArc = VmapEntityLinks.ComputeJumpPadArc(doc, pad);
        Assert.NotNull(committedArc);
        Assert.False(committedArc!.HitsCeiling);
        Assert.False(committedArc.MissesTarget);
        Assert.Equal(landingSpot, committedArc.TargetPos);

        // Undo removes step 2 cleanly, then undo again removes step 1 + trigger brush
        Assert.True(session.Undo());
        Assert.Single(doc.Entities);
        Assert.True(session.Undo());
        Assert.Empty(doc.Entities);
        Assert.Empty(doc.Brushes);
    }

    [Fact]
    public void TwoClickTeleporterPair_LinksTriggerTeleportToMiscTeleporterDestWithUniqueNames()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        // Pair 1
        AddObjectsOp pad1 = EditorBlocksGameplay.BuildTeleporterStep1Op(doc, new BlockCoord(0, 0, 0), out string name1, out _);
        Assert.True(session.Apply(pad1));
        AddObjectsOp dst1 = EditorBlocksGameplay.BuildTeleporterStep2Op(doc, name1, new BlockCoord(10, 0, 2), rotation: 1);
        Assert.True(session.Apply(dst1));

        // Pair 2 must get a distinct auto-generated targetname
        AddObjectsOp pad2 = EditorBlocksGameplay.BuildTeleporterStep1Op(doc, new BlockCoord(2, 0, 0), out string name2, out _);
        Assert.True(session.Apply(pad2));
        Assert.NotEqual(name1, name2);
        AddObjectsOp dst2 = EditorBlocksGameplay.BuildTeleporterStep2Op(doc, name2, new BlockCoord(12, 0, 2), rotation: 3);
        Assert.True(session.Apply(dst2));

        List<VmapEntityLink> links = VmapEntityLinks.ResolveLinks(doc);
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal(EntityLinkKind.Teleporter, l.LinkKind));

        VmapEntity destEntity1 = doc.Entities[1];
        Assert.Equal("misc_teleporter_dest", destEntity1.ClassName);
        Assert.Equal("90", destEntity1.Fields["angle"]);
        Assert.Equal(name1, destEntity1.Fields["targetname"]);
    }

    // =========================================================================
    //  K8 — Block Size 16 / 32 / 64 Switching
    // =========================================================================

    [Fact]
    public void BlockSize16_32_64_SwitchesUndoablyAndRescalesAimCoordinates()
    {
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);
        var state = new BlockBuildToolState();

        Assert.Equal(32, doc.Blocks.BlockSize);
        Assert.True(session.Apply(SetBlockOp.Place(new BlockCoord(1, 0, 0), "stone")));

        // Switch to 16u: block (1,0,0) now spans X=[16..32], Y=[0..16], Z=[0..16]
        Assert.True(session.Apply(new SetBlockSizeOp(16)));
        Assert.Equal(16, doc.Blocks.BlockSize);
        BlocksAimResult aim16 = state.EvaluateAim(doc, new Vector3(0f, 8f, 8f), Vector3.UnitX, reachUnits: 256f);
        Assert.True(aim16.HasHit);
        Assert.Equal(new BlockCoord(1, 0, 0), aim16.HitCell);
        Assert.Equal(new Vector3(16f, 16f, 16f), aim16.BoxWorldSize);

        // Switch to 64u: block (1,0,0) now spans X=[64..128], Y=[0..64], Z=[0..64]
        Assert.True(session.Apply(new SetBlockSizeOp(64)));
        Assert.Equal(64, doc.Blocks.BlockSize);
        BlocksAimResult aim64 = state.EvaluateAim(doc, new Vector3(0f, 32f, 32f), Vector3.UnitX, reachUnits: 512f);
        Assert.True(aim64.HasHit);
        Assert.Equal(new BlockCoord(1, 0, 0), aim64.HitCell);
        Assert.Equal(new Vector3(64f, 64f, 64f), aim64.BoxWorldSize);

        // Invalid block size is refused
        Assert.False(session.Apply(new SetBlockSizeOp(24)));
        Assert.Equal(64, doc.Blocks.BlockSize);

        // Undo restores 16u -> 32u cleanly
        Assert.True(session.Undo());
        Assert.Equal(16, doc.Blocks.BlockSize);
        Assert.True(session.Undo());
        Assert.Equal(32, doc.Blocks.BlockSize);
    }

    // =========================================================================
    //  O4-B — Default Workspace Resolves to Blocks
    // =========================================================================

    [Fact]
    public void DecisionO4B_DefaultWorkspaceResolvesToBlocksWhileRespectingOverrides()
    {
        Assert.Equal("blocks", EditorWorkspaceInfo.DefaultWorkspaceValue);
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.DefaultWorkspace);

        Assert.True(EditorCvarRegistry.TryGet(EditorWorkspaceInfo.CvarDefaultWorkspace, out EditorCvarSpec spec));
        Assert.Equal("blocks", spec.DefaultValue);

        // Default resolution opens in Blocks once Blocks is loaded
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace("blocks"));
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace(null));
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace(""));
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace("play"));

        // Explicit user overrides still work
        Assert.Equal(EditorWorkspace.Fly, EditorWorkspaceInfo.ResolveInitialWorkspace("fly"));
        Assert.Equal(EditorWorkspace.Radiant, EditorWorkspaceInfo.ResolveInitialWorkspace("radiant"));
        Assert.Equal(EditorWorkspace.Decorate, EditorWorkspaceInfo.ResolveInitialWorkspace("decorate"));
    }
}
