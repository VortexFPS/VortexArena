using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorUnderstandTests
{
    private const int Q3ContentsSolid = 0x00000001;

    // =============================================================================================
    //  Geometry Helpers
    // =============================================================================================

    private static VmapBrush MakeBox(
        int id,
        Vector3 min,
        Vector3 max,
        string material = "textures/exx/base_wall01",
        int contentFlags = Q3ContentsSolid,
        int surfaceFlags = 0)
    {
        var b = new VmapBrush { Id = id, ContentFlags = contentFlags };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            SurfaceFlags = surfaceFlags,
            ContentFlags = contentFlags,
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
        // Floor
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z - wall),
            new Vector3(max.X + wall, max.Y + wall, min.Z),
            "textures/trak5x/base/base_base1b"));

        // Ceiling
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, max.Z),
            new Vector3(max.X + wall, max.Y + wall, max.Z + wall),
            "textures/trak5x/base/base_base1c"));

        // North (+Y) & South (-Y) walls
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, max.Y, min.Z),
            new Vector3(max.X + wall, max.Y + wall, max.Z)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(),
            new Vector3(min.X - wall, min.Y - wall, min.Z),
            new Vector3(max.X + wall, min.Y, max.Z)));

        // East (+X) & West (-X) walls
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

    /// <summary>Build a two-room arena with a doorway, tall pillar, ambiguous low pillar/crate, and spawns/items.</summary>
    private static VmapDocument BuildSampleTwoRoomMap(out int tallPillarBrushId)
    {
        var doc = new VmapDocument();
        AddRoomShell(doc, new Vector3(0, 0, 0), new Vector3(512, 512, 192), omitEastWall: true);
        AddWallWithOpeningX(doc, 512, 544, 0, 512, 0, 192, 192, 320, 0, 128);
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, -32), new Vector3(544, 512, 0)));
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(512, 0, 192), new Vector3(544, 512, 224)));
        AddRoomShell(doc, new Vector3(544, 0, 0), new Vector3(1056, 512, 192), omitWestWall: true);

        // Tall clear pillar in Room 1
        tallPillarBrushId = doc.NextBrushId();
        doc.Brushes.Add(MakeBox(tallPillarBrushId, new Vector3(240, 240, 0), new Vector3(288, 288, 192)));

        // Ambiguous short pillar / cover crate in Room 2 (triggers a MapInterpretationQuestion)
        doc.Brushes.Add(MakeBox(doc.NextBrushId(), new Vector3(768, 240, 0), new Vector3(816, 288, 56)));

        doc.Entities.Add(MakePointEntity(1, "info_player_deathmatch", new Vector3(128, 128, 32)));
        doc.Entities.Add(MakePointEntity(2, "weapon_rocketlauncher", new Vector3(800, 128, 24)));
        return doc;
    }

    // =============================================================================================
    //  1. Colour Legend (Normal & Colorblind)
    // =============================================================================================

    [Fact]
    public void ColorLegend_CoversAllSurfaceClassesAndFeatureKinds_WithDistinctHighContrastColors()
    {
        foreach (bool colorblind in new[] { false, true })
        {
            var surfaceEntries = new List<UnderstandClassColor>();
            foreach (SurfaceClass sc in Enum.GetValues<SurfaceClass>())
            {
                UnderstandClassColor c = DecorUnderstandModel.GetSurfaceColor(sc, colorblind);
                Assert.True(c.IsSurfaceClass);
                Assert.Equal(sc, c.SurfaceClass);
                Assert.False(string.IsNullOrWhiteSpace(c.Label));
                Assert.False(string.IsNullOrWhiteSpace(c.Description));
                Assert.Matches("^#[0-9A-F]{6}$", c.Color.ToHex());
                surfaceEntries.Add(c);
            }

            // Every pair of SurfaceClass colours must be clearly distinct.
            for (int i = 0; i < surfaceEntries.Count; i++)
            for (int j = i + 1; j < surfaceEntries.Count; j++)
            {
                float dist = surfaceEntries[i].Color.RgbDistanceTo(surfaceEntries[j].Color);
                Assert.True(dist > 0.14f,
                    $"Surface colours too close ({surfaceEntries[i].Label} vs {surfaceEntries[j].Label}, colorblind={colorblind}, dist={dist:F3})");
            }

            var featureEntries = new List<UnderstandClassColor>();
            foreach (InterpretedFeatureKind kind in Enum.GetValues<InterpretedFeatureKind>())
            {
                UnderstandClassColor c = DecorUnderstandModel.GetFeatureColor(kind, colorblind);
                Assert.False(c.IsSurfaceClass);
                Assert.Equal(kind, c.FeatureKind);
                Assert.False(string.IsNullOrWhiteSpace(c.Label));
                Assert.False(string.IsNullOrWhiteSpace(c.PatternHint));
                Assert.Matches("^#[0-9A-F]{6}$", c.Color.ToHex());
                featureEntries.Add(c);
            }

            // Every pair of InterpretedFeatureKind colours must be clearly distinct.
            for (int i = 0; i < featureEntries.Count; i++)
            for (int j = i + 1; j < featureEntries.Count; j++)
            {
                float dist = featureEntries[i].Color.RgbDistanceTo(featureEntries[j].Color);
                Assert.True(dist > 0.14f,
                    $"Feature colours too close ({featureEntries[i].Label} vs {featureEntries[j].Label}, colorblind={colorblind}, dist={dist:F3})");
            }

            // Primary legend matches the 8 core architectural categories shown in Mockup 8.
            IReadOnlyList<UnderstandClassColor> primary = DecorUnderstandModel.GetPrimaryLegendEntries(colorblind);
            Assert.Equal(8, primary.Count);
            Assert.Equal(
                new[] { "Floor", "Wall", "Ceiling", "Pillar", "Stairs", "Ramp", "Doorway", "Window" },
                primary.Select(static e => e.Label).ToArray());
        }
    }

    [Fact]
    public void ColorLegend_ColorblindPalette_ProvidesDistinctAlternativeFromStandard()
    {
        Assert.NotEqual(
            DecorUnderstandModel.GetSurfaceColor(SurfaceClass.Floor, colorblind: false).Color,
            DecorUnderstandModel.GetSurfaceColor(SurfaceClass.Floor, colorblind: true).Color);
        Assert.NotEqual(
            DecorUnderstandModel.GetFeatureColor(InterpretedFeatureKind.Doorway, colorblind: false).Color,
            DecorUnderstandModel.GetFeatureColor(InterpretedFeatureKind.Doorway, colorblind: true).Color);
        Assert.NotEqual(
            DecorUnderstandModel.GetFeatureColor(InterpretedFeatureKind.Ramp, colorblind: false).Color,
            DecorUnderstandModel.GetFeatureColor(InterpretedFeatureKind.Ramp, colorblind: true).Color);
        Assert.NotEqual(
            DecorUnderstandModel.GetRoomTintColor(1, colorblind: false),
            DecorUnderstandModel.GetRoomTintColor(1, colorblind: true));
    }

    // =============================================================================================
    //  2. Room Row Generation & Summary Stats
    // =============================================================================================

    [Fact]
    public void BuildRoomRowsAndSummary_SummarizesInterpretedTwoRoomMapAccurately()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out _);
        InterpretedMap map = MapInterpreter.Interpret(doc);

        UnderstandViewSnapshot snap = DecorUnderstandModel.BuildSnapshot(map, doc, colorblind: false);

        Assert.Equal(map.ComputeFingerprint(), snap.Fingerprint);
        Assert.Equal(2, snap.Rooms.Count);
        Assert.Equal(2, snap.Summary.TotalRooms);
        Assert.True(snap.Summary.TotalSurfaces > 0);
        Assert.True(snap.Summary.GetSurfaceCount(SurfaceClass.Floor) >= 2);
        Assert.True(snap.Summary.GetSurfaceCount(SurfaceClass.Wall) >= 4);
        Assert.True(snap.Summary.GetFeatureCount(InterpretedFeatureKind.Doorway) >= 1);
        Assert.True(snap.Summary.GetFeatureCount(InterpretedFeatureKind.Pillar) >= 1);
        Assert.Equal(1, snap.Summary.UnresolvedQuestionCount);

        // Readiness message matches plain-English summary format.
        Assert.StartsWith("Map understood: 2 rooms", snap.Summary.ReadinessMessage, StringComparison.Ordinal);
        Assert.Contains("doorway", snap.Summary.ReadinessMessage, StringComparison.Ordinal);
        Assert.Contains("pillar", snap.Summary.ReadinessMessage, StringComparison.Ordinal);
        Assert.EndsWith("· 1 quick question", snap.Summary.ReadinessMessage, StringComparison.Ordinal);

        // Each room row carries valid counts, camera focus target, and default HasCustomNameOrRole = false.
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            UnderstandRoomRow row = snap.Rooms[i];
            Assert.True(row.RoomId > 0);
            Assert.Equal($"room:{row.RoomId}", row.RoomKey);
            Assert.False(string.IsNullOrWhiteSpace(row.DisplayName));
            Assert.True(row.SurfaceCount > 0);
            Assert.True(Vector3.Distance(row.FocusTargetPos, row.BoundsCenter) >= 64f);
            Assert.False(row.HasCustomNameOrRole);
            Assert.Contains("surfaces", row.SummaryDetail, StringComparison.Ordinal);
        }

        Assert.Equal(2, snap.Rooms.Sum(static r => r.EntityCount));

        // Cutaway range sits cleanly within vertical geometry bounds.
        Assert.True(snap.MaxZ > snap.MinZ);
        Assert.InRange(snap.DefaultCutawayZ, snap.MinZ + 16f, snap.MaxZ);
    }

    [Fact]
    public void BuildSummaryStats_NullMap_ReturnsEmptyReadinessPrompt()
    {
        UnderstandSummaryStats stats = DecorUnderstandModel.BuildSummaryStats(null);
        Assert.Equal(0, stats.TotalRooms);
        Assert.Equal(0, stats.TotalSurfaces);
        Assert.Equal(0, stats.UnresolvedQuestionCount);
        Assert.Contains("Re-read Map", stats.ReadinessMessage, StringComparison.Ordinal);
    }

    // =============================================================================================
    //  3. Question Cards & One-Click Answer Ops
    // =============================================================================================

    [Fact]
    public void QuestionCards_ExposeShowMeTarget_AndClickableAnswerChipCommitsAndUndoesCleanly()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out _);
        InterpretedMap before = MapInterpreter.Interpret(doc);

        IReadOnlyList<UnderstandQuestionCard> cards = DecorUnderstandModel.BuildQuestionCards(before);
        UnderstandQuestionCard card = Assert.Single(cards);

        Assert.False(string.IsNullOrWhiteSpace(card.QuestionId));
        Assert.False(string.IsNullOrWhiteSpace(card.TargetKey));
        Assert.False(string.IsNullOrWhiteSpace(card.Prompt));
        Assert.True(Vector3.Distance(card.FocusTargetPos, card.WorldPos) > 16f);
        Assert.NotEmpty(card.AnswerChips);

        // Pick the "Cover" / loose block chip (or any chip with OverrideClass == "Cover").
        UnderstandQuestionAnswerChip coverChip = Assert.Single(
            card.AnswerChips,
            static c => string.Equals(c.OverrideClass, nameof(InterpretedFeatureKind.Cover), StringComparison.OrdinalIgnoreCase));

        var session = new VmapEditSession(doc);
        uint geomBefore = session.GeometryVersion;

        SetDecorCorrectionOp op = coverChip.BuildOp(doc);
        Assert.True(session.Apply(op));
        Assert.Equal(geomBefore, session.GeometryVersion);
        Assert.True(session.LastTransitionTouchedDecor);
        Assert.False(session.LastTransitionTouchedBrushes);

        // Re-interpreting reflects the answer and resolves the question!
        InterpretedMap after = MapInterpreter.Interpret(doc);
        Assert.Empty(after.Questions);
        Assert.Contains(after.Features, f => f.TargetKey == card.TargetKey && f.Kind == InterpretedFeatureKind.Cover);

        UnderstandSummaryStats afterStats = DecorUnderstandModel.BuildSummaryStats(after);
        Assert.Equal(0, afterStats.UnresolvedQuestionCount);
        Assert.EndsWith("· ready to style", afterStats.ReadinessMessage, StringComparison.Ordinal);

        // Single Undo restores the question and original classification cleanly.
        Assert.True(session.Undo());
        InterpretedMap afterUndo = MapInterpreter.Interpret(doc);
        Assert.Single(afterUndo.Questions);
        Assert.Contains(afterUndo.Features, f => f.TargetKey == card.TargetKey && f.Kind == InterpretedFeatureKind.Pillar);

        // Redo re-applies cleanly.
        Assert.True(session.Redo());
        InterpretedMap afterRedo = MapInterpreter.Interpret(doc);
        Assert.Empty(afterRedo.Questions);
    }

    // =============================================================================================
    //  4. Correction Op Builders (Rename, Role, Reclassify, Ignore) + Persistence & Undo
    // =============================================================================================

    [Fact]
    public void RenameAndSetRoomRoleOps_PreserveEachOther_PersistThroughInterpretAndVmapText_AndUndoCleanly()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out _);
        InterpretedMap initial = MapInterpreter.Interpret(doc);
        int roomId = initial.Rooms[0].Id;
        string originalName = initial.Rooms[0].Name;
        RoomRole originalRole = initial.Rooms[0].Role;
        RoomRole newRole = originalRole == RoomRole.Arena ? RoomRole.Tower : RoomRole.Arena;

        var session = new VmapEditSession(doc);
        uint geomBefore = session.GeometryVersion;

        // Step 1: Rename room.
        SetDecorCorrectionOp renameOp = DecorUnderstandModel.BuildRenameRoomOp(doc, roomId, "Grand Sanctuary");
        Assert.True(session.Apply(renameOp));
        Assert.Equal(geomBefore, session.GeometryVersion);

        InterpretedMap afterRename = MapInterpreter.Interpret(doc);
        UnderstandRoomRow rowAfterRename = Assert.Single(
            DecorUnderstandModel.BuildRoomRows(afterRename, doc),
            r => r.RoomId == roomId);
        Assert.Equal("Grand Sanctuary", rowAfterRename.DisplayName);
        Assert.True(rowAfterRename.HasCustomNameOrRole);

        // Step 2: Set room role — must preserve "Grand Sanctuary"!
        SetDecorCorrectionOp roleOp = DecorUnderstandModel.BuildSetRoomRoleOp(doc, roomId, newRole);
        Assert.True(session.Apply(roleOp));

        InterpretedMap afterRole = MapInterpreter.Interpret(doc);
        UnderstandRoomRow rowAfterRole = Assert.Single(
            DecorUnderstandModel.BuildRoomRows(afterRole, doc),
            r => r.RoomId == roomId);
        Assert.Equal("Grand Sanctuary", rowAfterRole.DisplayName);
        Assert.Equal(newRole, rowAfterRole.Role);
        Assert.True(rowAfterRole.HasCustomNameOrRole);

        // Verify .vmap text serialization round-trip preserves both corrections.
        VmapDocument reloaded = VmapText.Read(VmapText.Write(doc));
        InterpretedMap afterReload = MapInterpreter.Interpret(reloaded);
        InterpretedRoom reloadedRoom = Assert.Single(afterReload.Rooms, r => r.Id == roomId);
        Assert.Equal("Grand Sanctuary", reloadedRoom.Name);
        Assert.Equal(newRole, reloadedRoom.Role);

        // Undo Step 2 (role): restores originalRole while keeping "Grand Sanctuary"!
        Assert.True(session.Undo());
        InterpretedMap afterUndoRole = MapInterpreter.Interpret(doc);
        InterpretedRoom undoRoleRoom = Assert.Single(afterUndoRole.Rooms, r => r.Id == roomId);
        Assert.Equal("Grand Sanctuary", undoRoleRoom.Name);
        Assert.Equal(originalRole, undoRoleRoom.Role);

        // Undo Step 1 (rename): restores originalName and clears HasCustomNameOrRole!
        Assert.True(session.Undo());
        InterpretedMap afterUndoRename = MapInterpreter.Interpret(doc);
        UnderstandRoomRow undoRenameRow = Assert.Single(
            DecorUnderstandModel.BuildRoomRows(afterUndoRename, doc),
            r => r.RoomId == roomId);
        Assert.Equal(originalName, undoRenameRow.DisplayName);
        Assert.Equal(originalRole, undoRenameRow.Role);
        Assert.False(undoRenameRow.HasCustomNameOrRole);
    }

    [Fact]
    public void ReclassifyFeatureAndSurfaceOps_ApplyPersistAndUndoCleanly()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out int tallPillarBrushId);
        InterpretedMap initial = MapInterpreter.Interpret(doc);

        InterpretedFeature pillar = Assert.Single(
            initial.Features,
            f => f.Kind == InterpretedFeatureKind.Pillar && f.SourceBrushIds.Contains(tallPillarBrushId));
        InterpretedSurfaceRun wall = initial.Surfaces.First(s => s.Class == SurfaceClass.Wall);

        var session = new VmapEditSession(doc);

        // Reclassify tall pillar -> Cover
        SetDecorCorrectionOp reclassFeature = DecorUnderstandModel.BuildReclassifyFeatureOp(
            doc, pillar.TargetKey, nameof(InterpretedFeatureKind.Cover));
        Assert.True(session.Apply(reclassFeature));

        // Reclassify a wall surface run -> Slope
        SetDecorCorrectionOp reclassSurface = DecorUnderstandModel.BuildReclassifyFeatureOp(
            doc, wall.TargetKey, nameof(SurfaceClass.Slope));
        Assert.True(session.Apply(reclassSurface));

        InterpretedMap after = MapInterpreter.Interpret(doc);
        Assert.Contains(after.Features, f => f.TargetKey == pillar.TargetKey && f.Kind == InterpretedFeatureKind.Cover && !f.Ignored);
        Assert.Contains(after.Surfaces, s => s.TargetKey == wall.TargetKey && s.Class == SurfaceClass.Slope && !s.Ignored);

        // Undo both ops cleanly
        Assert.True(session.Undo());
        Assert.True(session.Undo());

        InterpretedMap afterUndo = MapInterpreter.Interpret(doc);
        Assert.Contains(afterUndo.Features, f => f.TargetKey == pillar.TargetKey && f.Kind == InterpretedFeatureKind.Pillar);
        Assert.Contains(afterUndo.Surfaces, s => s.TargetKey == wall.TargetKey && s.Class == SurfaceClass.Wall);
    }

    [Fact]
    public void IgnoreTargetOp_HidesFromSummaryCounts_RestoresCleanly_AndUndoesCleanly()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out int tallPillarBrushId);
        InterpretedMap initial = MapInterpreter.Interpret(doc);
        InterpretedFeature pillar = Assert.Single(
            initial.Features,
            f => f.Kind == InterpretedFeatureKind.Pillar && f.SourceBrushIds.Contains(tallPillarBrushId));
        int initialPillars = DecorUnderstandModel.BuildSummaryStats(initial).GetFeatureCount(InterpretedFeatureKind.Pillar);

        var session = new VmapEditSession(doc);

        // Ignore the pillar
        SetDecorCorrectionOp ignoreOp = DecorUnderstandModel.BuildIgnoreTargetOp(doc, pillar.TargetKey, ignore: true);
        Assert.True(session.Apply(ignoreOp));

        InterpretedMap afterIgnore = MapInterpreter.Interpret(doc);
        Assert.Contains(afterIgnore.Features, f => f.TargetKey == pillar.TargetKey && f.Ignored);
        Assert.Equal(initialPillars - 1, DecorUnderstandModel.BuildSummaryStats(afterIgnore).GetFeatureCount(InterpretedFeatureKind.Pillar));

        // Un-ignore via BuildIgnoreTargetOp(ignore: false) — removes empty correction entry cleanly.
        SetDecorCorrectionOp unignoreOp = DecorUnderstandModel.BuildIgnoreTargetOp(doc, pillar.TargetKey, ignore: false);
        Assert.True(session.Apply(unignoreOp));
        Assert.Null(doc.Decor.FindCorrection(pillar.TargetKey));

        InterpretedMap afterRestore = MapInterpreter.Interpret(doc);
        Assert.Contains(afterRestore.Features, f => f.TargetKey == pillar.TargetKey && !f.Ignored);
        Assert.Equal(initialPillars, DecorUnderstandModel.BuildSummaryStats(afterRestore).GetFeatureCount(InterpretedFeatureKind.Pillar));

        // Undo restore -> ignored again; undo ignore -> back to original.
        Assert.True(session.Undo());
        Assert.Contains(MapInterpreter.Interpret(doc).Features, f => f.TargetKey == pillar.TargetKey && f.Ignored);

        Assert.True(session.Undo());
        Assert.Contains(MapInterpreter.Interpret(doc).Features, f => f.TargetKey == pillar.TargetKey && !f.Ignored);
    }

    [Fact]
    public void QuickCorrectionBarHelpers_ResolveTargetByKeyBrushAndWorldPos_AndOfferValidChoices()
    {
        VmapDocument doc = BuildSampleTwoRoomMap(out int tallPillarBrushId);
        InterpretedMap map = MapInterpreter.Interpret(doc);

        QuickCorrectionTarget? byBrush = DecorUnderstandModel.FindTargetByBrushId(map, tallPillarBrushId);
        Assert.NotNull(byBrush);
        Assert.False(byBrush!.IsSurface);
        Assert.Equal(nameof(InterpretedFeatureKind.Pillar), byBrush.CurrentClass);

        QuickCorrectionTarget? byKey = DecorUnderstandModel.FindTargetByKey(map, byBrush.TargetKey);
        Assert.NotNull(byKey);
        Assert.Equal(byBrush.TargetKey, byKey!.TargetKey);

        QuickCorrectionTarget? byPos = DecorUnderstandModel.FindTargetAt(map, byBrush.WorldPos);
        Assert.NotNull(byPos);
        Assert.Equal(byBrush.TargetKey, byPos!.TargetKey);

        IReadOnlyList<QuickCorrectionChoice> featureChoices =
            DecorUnderstandModel.GetQuickCorrectionChoices(isSurface: false, currentlyIgnored: false);
        Assert.Contains(featureChoices, c => c.OverrideClass == nameof(InterpretedFeatureKind.Doorway));
        Assert.Contains(featureChoices, c => c.OverrideClass == nameof(InterpretedFeatureKind.Window));
        Assert.Contains(featureChoices, c => c.OverrideClass == nameof(InterpretedFeatureKind.Pillar));
        Assert.Contains(featureChoices, c => c.Ignore);

        IReadOnlyList<QuickCorrectionChoice> surfaceChoices =
            DecorUnderstandModel.GetQuickCorrectionChoices(isSurface: true, currentlyIgnored: true);
        Assert.Contains(surfaceChoices, c => c.OverrideClass == nameof(SurfaceClass.Floor));
        Assert.Contains(surfaceChoices, c => c.OverrideClass == nameof(SurfaceClass.Wall));
        Assert.Contains(surfaceChoices, c => c.Label == "Restore" && !c.Ignore);
    }
}
