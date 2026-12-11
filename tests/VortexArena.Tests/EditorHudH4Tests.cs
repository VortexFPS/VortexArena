using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog H4 Godot-free Inspector model:
/// <see cref="EditorInspectorSnapshot"/>, <see cref="EditorInspectorModel"/>, and <see cref="CompositeVmapOp"/>.
/// </summary>
public class EditorHudH4Tests
{
    private const float Tol = 1e-2f;

    // =========================================================================
    //  BuildSnapshot — empty, single, multi, mixed, entities, patches
    // =========================================================================

    [Fact]
    public void BuildSnapshotReturnsEmptyForNullEmptyOrStaleSelection()
    {
        EditorInspectorSnapshot fromNull = EditorInspectorModel.BuildSnapshot(null, null);
        Assert.False(fromNull.HasSelection);
        Assert.Equal("No selection", fromNull.SelectionTitle);
        Assert.Equal(string.Empty, fromNull.SelectionKindLabel);
        Assert.Equal(0, fromNull.BrushCount);
        Assert.Equal(0, fromNull.PatchCount);
        Assert.Equal(0, fromNull.EntityCount);
        Assert.False(fromNull.HasBounds);
        Assert.Null(fromNull.IsDetail);
        Assert.Equal(EditorInspectorModel.NoGroupLabel, fromNull.GroupName);

        var doc = new VmapDocument();
        EditorInspectorSnapshot emptySel = EditorInspectorModel.BuildSnapshot(doc, Array.Empty<VmapSelection>());
        Assert.Equal(EditorInspectorSnapshot.Empty, emptySel);

        EditorInspectorSnapshot staleSel = EditorInspectorModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfBrush(999), VmapSelection.None });
        Assert.False(staleSel.HasSelection);
    }

    [Fact]
    public void BuildSnapshotSummarizesSingleBrushBoundsMaterialDetailAndGroup()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(448, 528, 0), new Vector3(512, 592, 320), "textures/dev/pillar_grey");
        var group = new VmapGroup { Id = doc.NextGroupId(), Name = "colonnade" };
        doc.Groups.Add(group);
        brush.GroupId = group.Id;

        EditorInspectorSnapshot snap = EditorInspectorModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfBrush(brush.Id) });

        Assert.True(snap.HasSelection);
        Assert.Equal($"Brush #{brush.Id}", snap.SelectionTitle);
        Assert.Equal("Brush", snap.SelectionKindLabel);
        Assert.Equal(EditorIconId.ToolBrush, snap.PrimaryIcon);
        Assert.Equal(1, snap.BrushCount);
        Assert.Equal(0, snap.PatchCount);
        Assert.Equal(0, snap.EntityCount);
        Assert.True(snap.HasBounds);
        Assert.True(snap.CanResize);
        AssertVecApprox(new Vector3(480, 560, 160), snap.Center);
        AssertVecApprox(new Vector3(64, 64, 320), snap.Size);
        Assert.Equal("textures/dev/pillar_grey", snap.PrimaryMaterial);
        Assert.Equal("dev/pillar_grey", EditorInspectorModel.FormatDisplayMaterial(snap.PrimaryMaterial));
        Assert.Equal(6, snap.MaterialFaceCount);
        Assert.Equal(false, snap.IsDetail);
        Assert.Equal("colonnade", snap.GroupName);
        Assert.Equal(1, snap.GroupMemberCount);
    }

    [Fact]
    public void BuildSnapshotSummarizesMultiBrushAndDetectsMixedMaterialDetailAndGroup()
    {
        var doc = new VmapDocument();
        VmapBrush b1 = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/exx/wall01");
        VmapBrush b2 = AddBox(doc, new Vector3(128, 0, 0), new Vector3(192, 64, 128), "textures/exx/floor02");
        VmapBrush b3 = AddBox(doc, new Vector3(64, 0, 0), new Vector3(128, 64, 64), "textures/exx/wall01");

        b2.IsDetail = true;
        var grp = new VmapGroup { Id = doc.NextGroupId(), Name = "trim" };
        doc.Groups.Add(grp);
        b1.GroupId = grp.Id;

        VmapSelection[] sel =
        {
            VmapSelection.OfBrush(b1.Id),
            VmapSelection.OfBrush(b2.Id),
            VmapSelection.OfBrush(b3.Id),
        };

        EditorInspectorSnapshot snap = EditorInspectorModel.BuildSnapshot(doc, sel);

        Assert.True(snap.HasSelection);
        Assert.Equal("3 brushes", snap.SelectionTitle);
        Assert.Equal("Brush", snap.SelectionKindLabel);
        Assert.Equal(3, snap.BrushCount);
        Assert.True(snap.HasBounds);
        AssertVecApprox(new Vector3(96, 32, 64), snap.Center);
        AssertVecApprox(new Vector3(192, 64, 128), snap.Size);
        Assert.Equal(EditorInspectorModel.MixedLabel, snap.PrimaryMaterial);
        Assert.Equal(EditorInspectorModel.MixedLabel, EditorInspectorModel.FormatDisplayMaterial(snap.PrimaryMaterial));
        Assert.Null(snap.IsDetail);
        Assert.Equal(EditorInspectorModel.MixedLabel, snap.GroupName);
    }

    [Fact]
    public void BuildSnapshotInspectsSelectedFaceMaterialWithoutOtherFacesPolluting()
    {
        var doc = new VmapDocument();
        VmapBrush b = AddBox(doc, Vector3.Zero, new Vector3(64, 64, 64), "textures/common/caulk");
        b.Faces[0].Material = "textures/exx/trim_orange";

        EditorInspectorSnapshot faceSnap = EditorInspectorModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfFace(b.Id, 0) });

        Assert.Equal($"Face 0 · Brush #{b.Id}", faceSnap.SelectionTitle);
        Assert.Equal("Face", faceSnap.SelectionKindLabel);
        Assert.Equal("textures/exx/trim_orange", faceSnap.PrimaryMaterial);
        Assert.Equal(1, faceSnap.MaterialFaceCount);

        EditorInspectorSnapshot brushSnap = EditorInspectorModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfBrush(b.Id) });
        Assert.Equal(EditorInspectorModel.MixedLabel, brushSnap.PrimaryMaterial);
    }

    [Fact]
    public void BuildSnapshotSummarizesEntitySelectionWithTargetNameAndLightIcon()
    {
        var doc = new VmapDocument();
        var light = new VmapEntity
        {
            Id = doc.NextEntityId(),
            ClassName = "light",
        };
        light.Fields["classname"] = "light";
        light.Fields["targetname"] = "hall_01";
        light.SetOrigin(new Vector3(120, -40, 200));
        doc.Entities.Add(light);

        EditorInspectorSnapshot snap = EditorInspectorModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfEntity(light.Id) });

        Assert.True(snap.HasSelection);
        Assert.Equal("light \"hall_01\"", snap.SelectionTitle);
        Assert.Equal("Entity", snap.SelectionKindLabel);
        Assert.Equal(EditorIconId.ToolLight, snap.PrimaryIcon);
        Assert.Equal(0, snap.BrushCount);
        Assert.Equal(0, snap.PatchCount);
        Assert.Equal(1, snap.EntityCount);
        Assert.True(snap.HasBounds);
        Assert.False(snap.CanResize);
        AssertVecApprox(new Vector3(120, -40, 200), snap.Center);
        Assert.Equal(string.Empty, snap.PrimaryMaterial);
        Assert.Null(snap.IsDetail);
        Assert.Equal(EditorInspectorModel.NoGroupLabel, snap.GroupName);
    }

    [Fact]
    public void BuildSnapshotHandlesMixedBrushPatchAndEntitySelection()
    {
        var doc = new VmapDocument();
        VmapBrush b = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/dev/wall");
        VmapPatch p = AddFlatPatch(doc, new Vector3(128, 0, 0), new Vector3(192, 64, 0), "textures/dev/wall");
        VmapEntity e = AddPointEntity(doc, "info_player_deathmatch", new Vector3(256, 32, 32));

        VmapSelection[] sel =
        {
            VmapSelection.OfBrush(b.Id),
            VmapSelection.OfPatch(p.Id),
            VmapSelection.OfEntity(e.Id),
        };

        EditorInspectorSnapshot snap = EditorInspectorModel.BuildSnapshot(doc, sel);

        Assert.True(snap.HasSelection);
        Assert.Equal("3 items", snap.SelectionTitle);
        Assert.Equal("Mixed", snap.SelectionKindLabel);
        Assert.Equal(1, snap.BrushCount);
        Assert.Equal(1, snap.PatchCount);
        Assert.Equal(1, snap.EntityCount);
        Assert.True(snap.HasBounds);
        Assert.True(snap.CanResize);
        Assert.Equal("textures/dev/wall", snap.PrimaryMaterial);
        Assert.Equal(false, snap.IsDetail);
    }

    // =========================================================================
    //  BuildMoveToCenterOp — apply & undo exactness
    // =========================================================================

    [Fact]
    public void BuildMoveToCenterOpMovesBrushToExactTargetAndUndoRestoresOriginal()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 128, 32), "textures/dev/wall");
        var session = new VmapEditSession(doc);
        session.Select(VmapSelection.OfBrush(brush.Id));

        EditorInspectorSnapshot before = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        var targetCenter = new Vector3(256, -128, 96);

        IVmapOp? op = EditorInspectorModel.BuildMoveToCenterOp(doc, session.Selection, targetCenter, textureLock: true);
        TranslateBrushesOp moveOp = Assert.IsType<TranslateBrushesOp>(op);
        Assert.True(moveOp.TextureLock);

        Assert.True(session.Apply(moveOp));

        EditorInspectorSnapshot after = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(targetCenter, after.Center);
        AssertVecApprox(before.Size, after.Size);

        Assert.True(session.Undo());
        EditorInspectorSnapshot undone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, undone.Center);
        AssertVecApprox(before.Mins, undone.Mins);
        AssertVecApprox(before.Maxs, undone.Maxs);
    }

    [Fact]
    public void BuildMoveToCenterOpReturnsNullForNegligibleDeltaOrNonFiniteTarget()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/dev/wall");
        VmapSelection[] sel = { VmapSelection.OfBrush(brush.Id) };

        Assert.Null(EditorInspectorModel.BuildMoveToCenterOp(doc, sel, new Vector3(32, 32, 32), textureLock: true));
        Assert.Null(EditorInspectorModel.BuildMoveToCenterOp(doc, sel, new Vector3(float.NaN, 0, 0), textureLock: true));
        Assert.Null(EditorInspectorModel.BuildMoveToCenterOp(doc, sel, new Vector3(float.PositiveInfinity, 0, 0), textureLock: true));
    }

    [Fact]
    public void BuildMoveToCenterOpMovesEntitiesAndMixedSelectionsAtomicallyWithUndo()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/dev/wall");
        VmapPatch patch = AddFlatPatch(doc, new Vector3(64, 0, 0), new Vector3(128, 64, 0), "textures/dev/wall");
        VmapEntity entity = AddPointEntity(doc, "light", new Vector3(160, 32, 32));
        var session = new VmapEditSession(doc);

        // Single entity move uses MoveEntitiesOp directly.
        session.Select(VmapSelection.OfEntity(entity.Id));
        IVmapOp? entOp = EditorInspectorModel.BuildMoveToCenterOp(
            doc, session.Selection, new Vector3(200, 100, 50), textureLock: true);
        Assert.IsType<MoveEntitiesOp>(entOp);
        Assert.True(session.Apply(entOp));
        AssertVecApprox(new Vector3(200, 100, 50), doc.FindEntity(entity.Id)!.Origin());
        Assert.True(session.Undo());
        AssertVecApprox(new Vector3(160, 32, 32), doc.FindEntity(entity.Id)!.Origin());

        // Mixed selection uses CompositeVmapOp and undoes in a single step.
        session.Selection.Clear();
        session.Selection.Add(VmapSelection.OfBrush(brush.Id));
        session.Selection.Add(VmapSelection.OfPatch(patch.Id));
        session.Selection.Add(VmapSelection.OfEntity(entity.Id));

        EditorInspectorSnapshot before = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        Vector3 patchOriginBefore = patch.Controls[0];
        var target = before.Center + new Vector3(100, -50, 25);

        IVmapOp? mixedOp = EditorInspectorModel.BuildMoveToCenterOp(doc, session.Selection, target, textureLock: false);
        Assert.IsType<CompositeVmapOp>(mixedOp);
        Assert.True(session.Apply(mixedOp));

        EditorInspectorSnapshot after = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(target, after.Center);
        AssertVecApprox(patchOriginBefore + new Vector3(100, -50, 25), doc.FindPatch(patch.Id)!.Controls[0]);
        AssertVecApprox(new Vector3(260, -18, 57), doc.FindEntity(entity.Id)!.Origin());

        Assert.True(session.Undo());
        EditorInspectorSnapshot undone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, undone.Center);
        AssertVecApprox(patchOriginBefore, doc.FindPatch(patch.Id)!.Controls[0]);
        AssertVecApprox(new Vector3(160, 32, 32), doc.FindEntity(entity.Id)!.Origin());
    }

    // =========================================================================
    //  BuildResizeOp — apply, clamping, flat patches & undo
    // =========================================================================

    [Fact]
    public void BuildResizeOpScalesAroundCenterToExactSizeAndUndoRestoresOriginal()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(100, 200, 0), new Vector3(164, 264, 128), "textures/dev/wall");
        var session = new VmapEditSession(doc);
        session.Select(VmapSelection.OfBrush(brush.Id));

        EditorInspectorSnapshot before = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        var targetSize = new Vector3(128, 32, 256);

        ScaleSelectionOp? op = EditorInspectorModel.BuildResizeOp(doc, session.Selection, targetSize, textureLock: true);
        Assert.NotNull(op);
        Assert.True(op.TextureLock);

        Assert.True(session.Apply(op));

        EditorInspectorSnapshot after = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, after.Center);
        AssertVecApprox(targetSize, after.Size);

        Assert.True(session.Undo());
        EditorInspectorSnapshot undone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, undone.Center);
        AssertVecApprox(before.Size, undone.Size);
        AssertVecApprox(before.Mins, undone.Mins);
        AssertVecApprox(before.Maxs, undone.Maxs);
    }

    [Fact]
    public void BuildResizeOpSafelyClampsZeroAndNegativeSizesAndHandlesFlatPatches()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 64, 64), "textures/dev/wall");
        var session = new VmapEditSession(doc);
        session.Select(VmapSelection.OfBrush(brush.Id));

        // Same size -> null
        Assert.Null(EditorInspectorModel.BuildResizeOp(doc, session.Selection, new Vector3(64, 64, 64), textureLock: true));

        // Zero and negative extents safely clamp to MinTargetExtent without breaking convexity.
        ScaleSelectionOp? clampedOp = EditorInspectorModel.BuildResizeOp(
            doc, session.Selection, new Vector3(0, -16, 128), textureLock: false);
        Assert.NotNull(clampedOp);
        Assert.True(session.Apply(clampedOp));

        VmapBrush live = doc.FindBrush(brush.Id)!;
        Assert.True(VmapWinding.IsClosedConvex(live));
        EditorInspectorSnapshot after = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(new Vector3(EditorInspectorModel.MinTargetExtent, EditorInspectorModel.MinTargetExtent, 128), after.Size);

        Assert.True(session.Undo());
        EditorInspectorSnapshot undone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(new Vector3(64, 64, 64), undone.Size);

        // Flat patch (Z extent == 0) does not divide by zero when resizing X/Y.
        VmapPatch flat = AddFlatPatch(doc, new Vector3(0, 0, 16), new Vector3(64, 32, 16), "textures/dev/floor");
        session.Select(VmapSelection.OfPatch(flat.Id));
        ScaleSelectionOp? patchOp = EditorInspectorModel.BuildResizeOp(
            doc, session.Selection, new Vector3(128, 64, 0), textureLock: false);
        Assert.NotNull(patchOp);
        Assert.True(session.Apply(patchOp));

        EditorInspectorSnapshot patchAfter = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(new Vector3(128, 64, 0), patchAfter.Size);
        Assert.True(session.Undo());
        EditorInspectorSnapshot patchUndone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(new Vector3(64, 32, 0), patchUndone.Size);
    }

    // =========================================================================
    //  BuildRotateOp — 90° turns, typed angle, entities & undo
    // =========================================================================

    [Fact]
    public void BuildRotateOpRotatesBrushAroundCenterAndUndoRestoresOriginal()
    {
        var doc = new VmapDocument();
        VmapBrush brush = AddBox(doc, new Vector3(0, 0, 0), new Vector3(64, 128, 32), "textures/dev/wall");
        var session = new VmapEditSession(doc);
        session.Select(VmapSelection.OfBrush(brush.Id));

        EditorInspectorSnapshot before = EditorInspectorModel.BuildSnapshot(doc, session.Selection);

        IVmapOp? op = EditorInspectorModel.BuildRotateOp(
            doc, session.Selection, Vector3.UnitZ, 90f, textureLock: true);
        RotateSelectionOp rotOp = Assert.IsType<RotateSelectionOp>(op);
        Assert.True(rotOp.TextureLock);
        AssertVecApprox(before.Center, rotOp.Pivot);

        Assert.True(session.Apply(rotOp));

        EditorInspectorSnapshot after = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, after.Center);
        AssertVecApprox(new Vector3(128, 64, 32), after.Size);

        // Typed arbitrary angle (-45°) also applies cleanly and undoes cleanly.
        IVmapOp? arbitraryOp = EditorInspectorModel.BuildRotateOp(
            doc, session.Selection, Vector3.UnitZ, -45f, textureLock: false);
        Assert.IsType<RotateSelectionOp>(arbitraryOp);
        Assert.True(session.Apply(arbitraryOp));
        Assert.True(VmapWinding.IsClosedConvex(doc.FindBrush(brush.Id)!));

        Assert.True(session.Undo());
        Assert.True(session.Undo());
        EditorInspectorSnapshot undone = EditorInspectorModel.BuildSnapshot(doc, session.Selection);
        AssertVecApprox(before.Center, undone.Center);
        AssertVecApprox(before.Size, undone.Size);
        AssertVecApprox(before.Mins, undone.Mins);
        AssertVecApprox(before.Maxs, undone.Maxs);
    }

    [Fact]
    public void BuildRotateOpHandlesPointEntitiesAndRejectsZeroInputs()
    {
        var doc = new VmapDocument();
        VmapEntity spawn = AddPointEntity(doc, "info_player_deathmatch", new Vector3(64, 64, 16));
        spawn.Fields["angle"] = "90";

        var session = new VmapEditSession(doc);
        session.Select(VmapSelection.OfEntity(spawn.Id));

        Assert.Null(EditorInspectorModel.BuildRotateOp(doc, session.Selection, Vector3.UnitZ, 0f, textureLock: true));
        Assert.Null(EditorInspectorModel.BuildRotateOp(doc, session.Selection, Vector3.Zero, 90f, textureLock: true));

        IVmapOp? op = EditorInspectorModel.BuildRotateOp(doc, session.Selection, Vector3.UnitZ, 90f, textureLock: true);
        Assert.IsType<RotateEntitiesOp>(op);
        Assert.True(session.Apply(op));
        Assert.Equal("180", doc.FindEntity(spawn.Id)!.Fields["angle"]);

        Assert.True(session.Undo());
        Assert.Equal("90", doc.FindEntity(spawn.Id)!.Fields["angle"]);
    }

    // =========================================================================
    //  BuildSetDetailOp — toggle, mixed unify, undo, and wire serialization
    // =========================================================================

    [Fact]
    public void BuildSetDetailOpTogglesStructuralAndDetailUndoablyAndSerializesOnWire()
    {
        var doc = new VmapDocument();
        VmapBrush b1 = AddBox(doc, Vector3.Zero, new Vector3(64, 64, 64), "textures/dev/wall");
        VmapBrush b2 = AddBox(doc, new Vector3(128, 0, 0), new Vector3(192, 64, 64), "textures/dev/wall");
        b2.IsDetail = true;
        b2.ContentFlags |= EditorInspectorModel.Q3ContentsDetail;
        foreach (VmapFace f in b2.Faces)
            f.ContentFlags |= EditorInspectorModel.Q3ContentsDetail;

        var session = new VmapEditSession(doc);
        session.Selection.Add(VmapSelection.OfBrush(b1.Id));
        session.Selection.Add(VmapSelection.OfBrush(b2.Id));

        // Starts mixed -> IsDetail is null.
        Assert.Null(EditorInspectorModel.BuildSnapshot(doc, session.Selection).IsDetail);

        // Unify both to detail.
        IVmapOp? toDetail = EditorInspectorModel.BuildSetDetailOp(doc, session.Selection, detail: true);
        Assert.NotNull(toDetail);
        Assert.Single(toDetail.TouchedBrushIds); // Only b1 actually needed updating!
        Assert.Equal(b1.Id, toDetail.TouchedBrushIds[0]);

        // Confirm wire round-trip compatibility for co-editing.
        string? wire = VmapOpWire.Serialize(toDetail);
        Assert.NotNull(wire);
        Assert.NotNull(VmapOpWire.Deserialize(wire!));

        Assert.True(session.Apply(toDetail));
        Assert.True(doc.FindBrush(b1.Id)!.IsDetail);
        Assert.NotEqual(0, doc.FindBrush(b1.Id)!.ContentFlags & EditorInspectorModel.Q3ContentsDetail);
        Assert.All(doc.FindBrush(b1.Id)!.Faces, f => Assert.NotEqual(0, f.ContentFlags & EditorInspectorModel.Q3ContentsDetail));
        Assert.Equal(true, EditorInspectorModel.BuildSnapshot(doc, session.Selection).IsDetail);

        // Calling again with same state returns null (no redundant undo step).
        Assert.Null(EditorInspectorModel.BuildSetDetailOp(doc, session.Selection, detail: true));

        // Toggle both back to structural.
        IVmapOp? toStruct = EditorInspectorModel.BuildSetDetailOp(doc, session.Selection, detail: false);
        Assert.NotNull(toStruct);
        Assert.Equal(2, toStruct.TouchedBrushIds.Count);
        Assert.True(session.Apply(toStruct));
        Assert.Equal(false, EditorInspectorModel.BuildSnapshot(doc, session.Selection).IsDetail);
        Assert.False(doc.FindBrush(b1.Id)!.IsDetail);
        Assert.False(doc.FindBrush(b2.Id)!.IsDetail);

        // Undo back to all-detail, then undo back to original mixed state.
        Assert.True(session.Undo());
        Assert.Equal(true, EditorInspectorModel.BuildSnapshot(doc, session.Selection).IsDetail);

        Assert.True(session.Undo());
        Assert.False(doc.FindBrush(b1.Id)!.IsDetail);
        Assert.Equal(0, doc.FindBrush(b1.Id)!.ContentFlags & EditorInspectorModel.Q3ContentsDetail);
        Assert.True(doc.FindBrush(b2.Id)!.IsDetail);
        Assert.Null(EditorInspectorModel.BuildSnapshot(doc, session.Selection).IsDetail);
    }

    // =========================================================================
    //  TryParseCoord / TryParseAngle / FormatCoord edge cases
    // =========================================================================

    [Theory]
    [InlineData("0", 0f)]
    [InlineData("-0", 0f)]
    [InlineData("480", 480f)]
    [InlineData("-64", -64f)]
    [InlineData("+128", 128f)]
    [InlineData("12.5", 12.5f)]
    [InlineData("-0.25", -0.25f)]
    [InlineData(".5", 0.5f)]
    [InlineData("-.5", -0.5f)]
    [InlineData("64u", 64f)]
    [InlineData("64U", 64f)]
    [InlineData("  -32.75 u  ", -32.75f)]
    public void TryParseCoordAcceptsValidNumbersAndOptionalUnitSuffix(string input, float expected)
    {
        Assert.True(EditorInspectorModel.TryParseCoord(input, out float actual));
        Assert.Equal(expected, actual, 4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("u")]
    [InlineData("64uu")]
    [InlineData("1,024")]
    [InlineData("12.3.4")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("64m")]
    public void TryParseCoordRejectsMalformedOrNonFiniteInputs(string? input)
    {
        Assert.False(EditorInspectorModel.TryParseCoord(input, out _));
    }

    [Theory]
    [InlineData("90", 90f)]
    [InlineData("-45°", -45f)]
    [InlineData(" 180 deg ", 180f)]
    [InlineData("22.5DEG", 22.5f)]
    public void TryParseAngleAcceptsDegreesWithOptionalSuffix(string input, float expected)
    {
        Assert.True(EditorInspectorModel.TryParseAngle(input, out float actual));
        Assert.Equal(expected, actual, 4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("°")]
    [InlineData("deg")]
    [InlineData("NaN")]
    [InlineData("90°°")]
    public void TryParseAngleRejectsInvalidInputs(string? input)
    {
        Assert.False(EditorInspectorModel.TryParseAngle(input, out _));
    }

    [Fact]
    public void FormatCoordNormalizesNegativeZeroAndUsesInvariantCulture()
    {
        Assert.Equal("0", EditorInspectorModel.FormatCoord(-0f));
        Assert.Equal("0", EditorInspectorModel.FormatCoord(0.0001f));
        Assert.Equal("480", EditorInspectorModel.FormatCoord(480f));
        Assert.Equal("-64.5", EditorInspectorModel.FormatCoord(-64.5f));
        Assert.Equal("12.35", EditorInspectorModel.FormatCoord(12.346f));
        Assert.Equal("0", EditorInspectorModel.FormatCoord(float.NaN));
    }

    // ---- Test fixtures ----

    private static VmapBrush AddBox(VmapDocument doc, Vector3 mins, Vector3 maxs, string material)
    {
        var op = new CreateBoxBrushOp(mins, maxs, material);
        Assert.True(op.Apply(doc));
        return doc.FindBrush(op.CreatedBrushId)!;
    }

    private static VmapPatch AddFlatPatch(VmapDocument doc, Vector3 mins, Vector3 maxs, string material)
    {
        var patch = new VmapPatch
        {
            Id = doc.NextPatchId(),
            Width = 3,
            Height = 3,
            Material = material,
        };
        for (int row = 0; row < 3; row++)
        {
            float ty = row / 2f;
            for (int col = 0; col < 3; col++)
            {
                float tx = col / 2f;
                patch.Controls.Add(new Vector3(
                    mins.X + (maxs.X - mins.X) * tx,
                    mins.Y + (maxs.Y - mins.Y) * ty,
                    mins.Z));
                patch.ControlUvs.Add(new Vector2(tx, ty));
            }
        }
        doc.Patches.Add(patch);
        return patch;
    }

    private static VmapEntity AddPointEntity(VmapDocument doc, string className, Vector3 origin)
    {
        var ent = new VmapEntity
        {
            Id = doc.NextEntityId(),
            ClassName = className,
        };
        ent.Fields["classname"] = className;
        ent.SetOrigin(origin);
        doc.Entities.Add(ent);
        return ent;
    }

    private static void AssertVecApprox(Vector3 expected, Vector3 actual)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, Tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, Tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, Tol);
    }
}
