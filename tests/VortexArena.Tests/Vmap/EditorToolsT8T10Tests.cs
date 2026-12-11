using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Unit tests covering Phase 1 QoL editor tools:
/// <list type="bullet">
///   <item><b>T8</b> — <see cref="VmapFindReplace"/> (texture find/preview/single-op undoable replace + entity find).</item>
///   <item><b>T9</b> — <see cref="VmapEditSession"/> bounded selection undo/redo and integrated timeline.</item>
///   <item><b>T10</b> — <see cref="VmapMapChecker"/> across all 8 map diagnostics, severity sorting, and clean-room baseline.</item>
/// </list>
/// </summary>
public class EditorToolsT8T10Tests
{
    // =========================================================================
    //  Shared builders
    // =========================================================================

    private static VmapBrush Box(
        Vector3 mins,
        Vector3 maxs,
        int id,
        string material = "textures/test/wall",
        bool isDetail = false,
        int contentFlags = 1)
    {
        var b = new VmapBrush
        {
            Id = id,
            ContentFlags = contentFlags,
            IsDetail = isDetail,
        };
        void Face(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = contentFlags,
        });
        Face(new Vector3(1, 0, 0), maxs.X);    // 0: +X
        Face(new Vector3(-1, 0, 0), -mins.X);  // 1: -X
        Face(new Vector3(0, 1, 0), maxs.Y);    // 2: +Y
        Face(new Vector3(0, -1, 0), -mins.Y);  // 3: -Y
        Face(new Vector3(0, 0, 1), maxs.Z);    // 4: +Z
        Face(new Vector3(0, 0, -1), -mins.Z);  // 5: -Z
        return b;
    }

    private static VmapPatch FlatPatch(int id, string material, Vector3 offset)
    {
        var p = new VmapPatch
        {
            Id = id,
            Width = 3,
            Height = 3,
            Material = material,
        };
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            p.Controls.Add(offset + new Vector3((c - 1) * 32f, (r - 1) * 32f, 0f));
            p.ControlUvs.Add(new Vector2(c * 0.5f, r * 0.5f));
        }
        return p;
    }

    private static VmapEntity PointEntity(int id, string className, Vector3 origin, params (string Key, string Value)[] extra)
    {
        var e = new VmapEntity { Id = id, ClassName = className };
        e.Fields["classname"] = className;
        e.SetOrigin(origin);
        foreach ((string k, string v) in extra)
            e.Fields[k] = v;
        return e;
    }

    /// <summary>
    /// Build a clean, sealed 512x512x256 room with non-overlapping miter-free caulked hidden faces,
    /// one player spawn, one grounded health pickup, and one interior light. Produces zero map-check issues.
    /// </summary>
    private static VmapDocument BuildCleanSealedRoom()
    {
        var doc = new VmapDocument();
        var ws = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        ws.Fields["classname"] = "worldspawn";
        doc.Entities.Add(ws);

        // Floor: X [-256, 256], Y [-256, 256], Z [-16, 0]
        VmapBrush floor = Box(new Vector3(-256, -256, -16), new Vector3(256, 256, 0), id: 1, "textures/base/floor");
        // Ceiling: X [-256, 256], Y [-256, 256], Z [256, 272]
        VmapBrush ceiling = Box(new Vector3(-256, -256, 256), new Vector3(256, 256, 272), id: 2, "textures/base/ceil");
        // 4 outer walls sitting strictly outside the floor/ceiling XY span so no faces touch & bury each other:
        // Wait: to keep the interior sealed AND avoid buried textured faces on touching joints, caulk outer/end faces.
        VmapBrush east = Box(new Vector3(256, -256, -16), new Vector3(272, 256, 272), id: 3, "common/caulk");
        east.Faces[1].Material = "textures/base/wall"; // inward -X face

        VmapBrush west = Box(new Vector3(-272, -256, -16), new Vector3(-256, 256, 272), id: 4, "common/caulk");
        west.Faces[0].Material = "textures/base/wall"; // inward +X face

        VmapBrush north = Box(new Vector3(-256, 256, -16), new Vector3(256, 272, 272), id: 5, "common/caulk");
        north.Faces[3].Material = "textures/base/wall"; // inward -Y face

        VmapBrush south = Box(new Vector3(-256, -272, -16), new Vector3(256, -256, 272), id: 6, "common/caulk");
        south.Faces[2].Material = "textures/base/wall"; // inward +Y face

        // Caulk floor/ceiling side & outer faces that touch the perimeter walls.
        for (int f = 0; f < 6; f++)
        {
            if (f != 4) floor.Faces[f].Material = "common/caulk";
            if (f != 5) ceiling.Faces[f].Material = "common/caulk";
        }

        doc.Brushes.Add(floor);
        doc.Brushes.Add(ceiling);
        doc.Brushes.Add(east);
        doc.Brushes.Add(west);
        doc.Brushes.Add(north);
        doc.Brushes.Add(south);

        // Grounded spawn (feet at 24 - 24 = 0, exact floor top)
        doc.Entities.Add(PointEntity(2, "info_player_deathmatch", new Vector3(0, 0, 24)));
        // Grounded health item (bottom at 16 - 16 = 0)
        doc.Entities.Add(PointEntity(3, "item_health_medium", new Vector3(96, 0, 16)));
        // Open-air interior light
        doc.Entities.Add(PointEntity(4, "light", new Vector3(0, 0, 192), ("light", "300")));

        return doc;
    }

    // =========================================================================
    //  T8 — Find & Replace
    // =========================================================================

    [Fact]
    public void T8_PreviewTextureReplace_WholeMap_CountsFacesBrushesPatchesAndExactMatch()
    {
        var doc = new VmapDocument();
        VmapBrush b1 = Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 1, "textures/exx/wall01");
        b1.Faces[4].Material = "textures/exx/floor01";
        VmapBrush b2 = Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2, "textures/exx/wall02");
        b2.Faces[0].Material = "textures/exx/wall01";
        b2.Faces[1].Material = "textures/exx/wall01";

        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);
        doc.Patches.Add(FlatPatch(1, "textures/exx/wall01", new Vector3(0, 128, 0)));
        doc.Patches.Add(FlatPatch(2, "textures/exx/trim01", new Vector3(128, 128, 0)));

        // Substring match on "wall": b1 has 5 wall01 faces, b2 has 6 wall* faces, patch 1 has wall01 -> 11 faces on 2 brushes, 1 patch.
        TextureReplacePreview sub = VmapFindReplace.PreviewTextureReplace(
            doc, "wall", FindReplaceScope.Map, selection: (IReadOnlyList<VmapSelection>?)null, vis: null, exactMatch: false);
        Assert.Equal(11, sub.FaceCount);
        Assert.Equal(2, sub.BrushCount);
        Assert.Equal(1, sub.PatchCount);
        Assert.Equal(12, sub.TotalCount);
        Assert.Equal("Matches 11 faces on 2 brushes, 1 patch", sub.FormatSummary());

        // Exact match on "textures/exx/wall01" excluding patches -> 7 faces on 2 brushes.
        TextureReplacePreview exact = VmapFindReplace.PreviewTextureReplace(
            doc, "textures/exx/wall01", FindReplaceScope.Map, (IReadOnlyList<VmapSelection>?)null, null,
            exactMatch: true, includePatches: false);
        Assert.Equal(7, exact.FaceCount);
        Assert.Equal(2, exact.BrushCount);
        Assert.Equal(0, exact.PatchCount);
        Assert.Equal("Matches 7 faces on 2 brushes", exact.FormatSummary());
    }

    [Fact]
    public void T8_PreviewTextureReplace_SelectionAndVisibleScopesFilterCorrectly()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 1, "textures/base/brick"));
        doc.Brushes.Add(Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2, "textures/base/brick"));
        doc.Patches.Add(FlatPatch(10, "textures/base/brick", new Vector3(0, 128, 0)));

        // Single-face selection matches only that 1 face.
        TextureReplacePreview faceSel = VmapFindReplace.PreviewTextureReplace(
            doc, "brick", FindReplaceScope.Selection, VmapSelection.OfFace(1, 4));
        Assert.Equal(1, faceSel.FaceCount);
        Assert.Equal(1, faceSel.BrushCount);
        Assert.Equal(0, faceSel.PatchCount);
        Assert.Single(faceSel.Matches);
        Assert.Equal(1, faceSel.Matches[0].BrushId);
        Assert.Equal(4, faceSel.Matches[0].FaceIndex);

        // Multi-selection of brush 2 + patch 10 matches 6 faces + 1 patch.
        var multi = new[] { VmapSelection.OfBrush(2), VmapSelection.OfPatch(10) };
        TextureReplacePreview multiSel = VmapFindReplace.PreviewTextureReplace(
            doc, "brick", FindReplaceScope.Selection, multi);
        Assert.Equal(6, multiSel.FaceCount);
        Assert.Equal(1, multiSel.BrushCount);
        Assert.Equal(1, multiSel.PatchCount);

        // Visible scope skips hidden brush 1 and hidden patch 10.
        var vis = new VmapVisibility();
        vis.HiddenBrushIds.Add(1);
        vis.HiddenPatchIds.Add(10);
        TextureReplacePreview visPreview = VmapFindReplace.PreviewTextureReplace(
            doc, "brick", FindReplaceScope.Visible, (IReadOnlyList<VmapSelection>?)null, vis);
        Assert.Equal(6, visPreview.FaceCount);
        Assert.Equal(1, visPreview.BrushCount);
        Assert.Equal(0, visPreview.PatchCount);

        // Brush-entity selection includes owned brushes.
        var door = new VmapEntity { Id = 99, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.BrushIds.Add(2);
        doc.Entities.Add(door);
        TextureReplacePreview entSel = VmapFindReplace.PreviewTextureReplace(
            doc, "brick", FindReplaceScope.Selection, VmapSelection.OfEntity(99));
        Assert.Equal(6, entSel.FaceCount);
        Assert.Equal(1, entSel.BrushCount);
    }

    [Fact]
    public void T8_BuildTextureReplaceOp_AppliesAndUndoesAllMatchesInOneStep()
    {
        var doc = new VmapDocument();
        VmapBrush b1 = Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 1, "textures/old/metal");
        b1.Faces[4].Material = "textures/keep/floor";
        VmapBrush b2 = Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2, "textures/old/metal");
        doc.Brushes.Add(b1);
        doc.Brushes.Add(b2);
        doc.Patches.Add(FlatPatch(1, "textures/old/metal", new Vector3(0, 128, 0)));

        var session = new VmapEditSession(doc);
        IVmapOp? op = VmapFindReplace.BuildTextureReplaceOp(
            doc, "textures/old/metal", "textures/new/steel", FindReplaceScope.Map);

        Assert.NotNull(op);
        Assert.True(session.Apply(op!));
        Assert.Equal(1, session.HistoryLength);

        // All matching faces and patch updated; untouched face preserved.
        Assert.Equal("textures/keep/floor", b1.Faces[4].Material);
        for (int f = 0; f < 6; f++)
        {
            if (f != 4) Assert.Equal("textures/new/steel", b1.Faces[f].Material);
            Assert.Equal("textures/new/steel", b2.Faces[f].Material);
        }
        Assert.Equal("textures/new/steel", doc.Patches[0].Material);

        // Single Undo restores every face and patch atomically.
        Assert.True(session.Undo());
        for (int f = 0; f < 6; f++)
        {
            if (f != 4) Assert.Equal("textures/old/metal", b1.Faces[f].Material);
            Assert.Equal("textures/old/metal", b2.Faces[f].Material);
        }
        Assert.Equal("textures/old/metal", doc.Patches[0].Material);

        // Single Redo re-applies cleanly.
        Assert.True(session.Redo());
        Assert.Equal("textures/new/steel", b2.Faces[0].Material);
        Assert.Equal("textures/new/steel", doc.Patches[0].Material);

        // Replacing with the same material again produces null (no-op).
        Assert.Null(VmapFindReplace.BuildTextureReplaceOp(
            doc, "textures/new/steel", "textures/new/steel", FindReplaceScope.Map));
    }

    [Fact]
    public void T8_FindEntities_MatchesClassnameKeyValueAndBrushEntityCenters()
    {
        var doc = new VmapDocument();
        var ws = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        ws.Fields["classname"] = "worldspawn";
        ws.Fields["_ambient"] = "8";
        doc.Entities.Add(ws);

        doc.Entities.Add(PointEntity(2, "info_player_deathmatch", new Vector3(100, 0, 24), ("targetname", "spawn_a")));
        doc.Entities.Add(PointEntity(3, "light", new Vector3(0, 64, 128), ("light", "300"), ("_color", "1 0.8 0.6")));
        doc.Entities.Add(PointEntity(4, "trigger_push", new Vector3(-64, 0, 16), ("target", "pad_top")));
        doc.Entities.Add(PointEntity(5, "target_position", new Vector3(-64, 256, 200), ("targetname", "pad_top")));

        // Brush entity door
        doc.Brushes.Add(Box(new Vector3(200, 200, 0), new Vector3(264, 232, 128), id: 10));
        var door = new VmapEntity { Id = 6, ClassName = "func_door" };
        door.Fields["classname"] = "func_door";
        door.Fields["targetname"] = "gate_1";
        door.BrushIds.Add(10);
        doc.Entities.Add(door);

        // Classname filter
        IReadOnlyList<EntityFindResult> lights = VmapFindReplace.FindEntities(doc, "light", null, null);
        Assert.Single(lights);
        Assert.Equal(3, lights[0].EntityId);
        Assert.Equal(new Vector3(0, 64, 128), lights[0].WorldPos);
        Assert.NotEqual(lights[0].WorldPos, lights[0].FocusTargetPos);

        // Combined key + value filter must match the SAME key/value pair
        IReadOnlyList<EntityFindResult> padTargets = VmapFindReplace.FindEntities(doc, null, "targetname", "pad_top");
        Assert.Single(padTargets);
        Assert.Equal(5, padTargets[0].EntityId);

        // Brush entity position resolves to center of its brushes
        IReadOnlyList<EntityFindResult> doors = VmapFindReplace.FindEntities(doc, "func_door", null, null);
        Assert.Single(doors);
        Assert.True(doors[0].IsBrushEntity);
        Assert.Equal(new Vector3(232, 216, 64), doors[0].WorldPos);

        // Empty filters list all non-worldspawn entities (5 entities)
        IReadOnlyList<EntityFindResult> all = VmapFindReplace.FindEntities(doc, null, null, null);
        Assert.Equal(5, all.Count);
        Assert.DoesNotContain(all, r => r.ClassName == "worldspawn");

        // Explicit key filter finds worldspawn too
        IReadOnlyList<EntityFindResult> ambient = VmapFindReplace.FindEntities(doc, null, "_ambient", "8");
        Assert.Single(ambient);
        Assert.Equal("worldspawn", ambient[0].ClassName);
    }

    // =========================================================================
    //  T9 — Selection Undo
    // =========================================================================

    [Fact]
    public void T9_SelectionUndoRedo_RecoversAccidentalDeselect()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        doc.Brushes.Add(Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2));
        var session = new VmapEditSession(doc);

        Assert.False(session.CanUndoSelection);
        Assert.False(session.CanRedoSelection);

        session.Select(VmapSelection.OfBrush(1));
        session.ToggleSelect(VmapSelection.OfBrush(2));
        Assert.Equal(2, session.Selection.Count);

        // Accidental mis-click clears selection
        session.ClearSelection("Mis-click");
        Assert.Empty(session.Selection);
        Assert.True(session.CanUndoSelection);

        // UndoSelection restores [1, 2]
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 1, 2 }, session.SelectedBrushIds());
        Assert.True(session.CanRedoSelection);

        // UndoSelection again restores [1]
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 1 }, session.SelectedBrushIds());

        // RedoSelection restores [1, 2], then empty
        Assert.True(session.RedoSelection());
        Assert.Equal(new[] { 1, 2 }, session.SelectedBrushIds());
        Assert.True(session.RedoSelection());
        Assert.Empty(session.Selection);
        Assert.False(session.CanRedoSelection);

        // Direct Selection mutation after a recorded state is also recoverable on UndoSelection.
        session.Select(VmapSelection.OfBrush(1));
        session.Selection.Clear();
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 1 }, session.SelectedBrushIds());
    }

    [Fact]
    public void T9_SelectionUndo_IsBoundedAndDeduplicatesConsecutiveIdenticalSnapshots()
    {
        var session = new VmapEditSession(new VmapDocument()) { SelectionUndoLimit = 4 };

        session.Select(VmapSelection.OfBrush(1));
        // Duplicate snapshot is ignored
        Assert.False(session.RecordSelectionSnapshot("Duplicate"));
        Assert.Equal(1, session.SelectionUndoCount);

        for (int id = 2; id <= 10; id++)
            session.Select(VmapSelection.OfBrush(id));

        Assert.Equal(4, session.SelectionUndoCount);

        // Can step back exactly 4 times (10 -> 9 -> 8 -> 7 -> 6)
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 9 }, session.SelectedBrushIds());
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 8 }, session.SelectedBrushIds());
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 7 }, session.SelectedBrushIds());
        Assert.True(session.UndoSelection());
        Assert.Equal(new[] { 6 }, session.SelectedBrushIds());
        Assert.False(session.UndoSelection());
    }

    [Fact]
    public void T9_IntegratedTimeline_InterleavesEditsAndSelectionsInExactChronologicalOrder()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 1));
        doc.Brushes.Add(Box(new Vector3(128, 0, 0), new Vector3(192, 64, 64), id: 2));
        var session = new VmapEditSession(doc);

        // Timeline:
        // 1: Select brush 1
        // 2: Move brush 1 by +32 X
        // 3: Select brush 2
        // 4: Move brush 2 by +64 X
        // 5: Clear selection (mis-click)
        session.Select(VmapSelection.OfBrush(1));
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(32, 0, 0))));
        session.Select(VmapSelection.OfBrush(2));
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 2 }, new Vector3(64, 0, 0))));
        session.ClearSelection();

        // Undo 5 (Selection -> restores brush 2, geometry untouched)
        Assert.True(session.UndoWithSelection(out VmapUndoStepKind k1));
        Assert.Equal(VmapUndoStepKind.Selection, k1);
        Assert.Equal(new[] { 2 }, session.SelectedBrushIds());
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out Vector3 b2Lo, out _));
        Assert.Equal(192f, b2Lo.X, 2);

        // Undo 4 (Edit -> moves brush 2 back to 128)
        Assert.True(session.UndoWithSelection(out VmapUndoStepKind k2));
        Assert.Equal(VmapUndoStepKind.Edit, k2);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out b2Lo, out _));
        Assert.Equal(128f, b2Lo.X, 2);

        // Undo 3 (Selection -> restores brush 1)
        Assert.True(session.UndoWithSelection(out VmapUndoStepKind k3));
        Assert.Equal(VmapUndoStepKind.Selection, k3);
        Assert.Equal(new[] { 1 }, session.SelectedBrushIds());

        // Undo 2 (Edit -> moves brush 1 back to 0)
        Assert.True(session.UndoWithSelection(out VmapUndoStepKind k4));
        Assert.Equal(VmapUndoStepKind.Edit, k4);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 b1Lo, out _));
        Assert.Equal(0f, b1Lo.X, 2);

        // Undo 1 (Selection -> restores empty)
        Assert.True(session.UndoWithSelection(out VmapUndoStepKind k5));
        Assert.Equal(VmapUndoStepKind.Selection, k5);
        Assert.Empty(session.Selection);
        Assert.False(session.CanUndoWithSelection);

        // Redo all 5 in chronological order: Selection, Edit, Selection, Edit, Selection
        Assert.True(session.RedoWithSelection(out VmapUndoStepKind r1));
        Assert.Equal(VmapUndoStepKind.Selection, r1);
        Assert.Equal(new[] { 1 }, session.SelectedBrushIds());

        Assert.True(session.RedoWithSelection(out VmapUndoStepKind r2));
        Assert.Equal(VmapUndoStepKind.Edit, r2);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out b1Lo, out _));
        Assert.Equal(32f, b1Lo.X, 2);

        Assert.True(session.RedoWithSelection(out VmapUndoStepKind r3));
        Assert.Equal(VmapUndoStepKind.Selection, r3);
        Assert.Equal(new[] { 2 }, session.SelectedBrushIds());

        Assert.True(session.RedoWithSelection(out VmapUndoStepKind r4));
        Assert.Equal(VmapUndoStepKind.Edit, r4);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(2)!, out b2Lo, out _));
        Assert.Equal(192f, b2Lo.X, 2);

        Assert.True(session.RedoWithSelection(out VmapUndoStepKind r5));
        Assert.Equal(VmapUndoStepKind.Selection, r5);
        Assert.Empty(session.Selection);
    }

    [Fact]
    public void T9_PureOpUndo_RemainsIdenticalEvenWhenSelectionsWereRecorded()
    {
        var doc = new VmapDocument();
        doc.Brushes.Add(Box(Vector3.Zero, new Vector3(64, 64, 64), id: 1));
        var session = new VmapEditSession(doc);

        session.Select(VmapSelection.OfBrush(1));
        Assert.True(session.Apply(new TranslateBrushesOp(new[] { 1 }, new Vector3(64, 0, 0))));
        session.ClearSelection();

        // Direct Undo() still undoes ONLY the document op, leaving selection history intact.
        Assert.True(session.Undo());
        Assert.Equal(0, session.HistoryPosition);
        Assert.True(VmapWinding.TryGetBounds(doc.FindBrush(1)!, out Vector3 lo, out _));
        Assert.Equal(0f, lo.X, 2);
        Assert.False(session.Undo());
    }

    // =========================================================================
    //  T10 — Live Map Checker (all 8 categories)
    // =========================================================================

    [Fact]
    public void T10_CleanSealedRoom_ReportsZeroProblems()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.Check(doc);
        Assert.Empty(issues);
    }

    [Fact]
    public void T10_Check1_MissingSpawns_FlagsWhenAbsentAndClearsWithTeamSpawn()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        doc.Entities.RemoveAll(e => e.ClassName == "info_player_deathmatch");

        // Adding only an intermission camera does NOT count as a player spawn.
        doc.Entities.Add(PointEntity(50, "info_player_intermission", new Vector3(0, 0, 96)));

        IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.Check(doc);
        MapCheckIssue spawnIssue = Assert.Single(issues, i => i.Category == MapCheckCategory.MissingSpawns);
        Assert.Equal(MapCheckSeverity.Error, spawnIssue.Severity);

        // Adding a team spawn resolves Check 1.
        doc.Entities.Add(PointEntity(51, "info_player_team1", new Vector3(0, 0, 24)));
        issues = VmapMapChecker.Check(doc);
        Assert.DoesNotContain(issues, i => i.Category == MapCheckCategory.MissingSpawns);
    }

    [Fact]
    public void T10_Check2_VoidLeak_DetectsOutOfBoundsEntityAndMissingWallOrFloor()
    {
        // Case A: entity outside world brush envelope.
        VmapDocument docA = BuildCleanSealedRoom();
        docA.Entities.Add(PointEntity(20, "light", new Vector3(1024, 0, 64)));
        IReadOnlyList<MapCheckIssue> issuesA = VmapMapChecker.Check(docA);
        MapCheckIssue oob = Assert.Single(issuesA, i => i.Category == MapCheckCategory.VoidLeak);
        Assert.Equal(MapCheckSeverity.Error, oob.Severity);
        Assert.Equal(20, oob.RelatedEntityId);

        // Case B: missing perimeter wall leaks directly to void from spawn.
        VmapDocument docB = BuildCleanSealedRoom();
        docB.Brushes.RemoveAll(b => b.Id == 3); // remove east wall
        IReadOnlyList<MapCheckIssue> issuesB = VmapMapChecker.Check(docB);
        Assert.Contains(issuesB, i => i.Category == MapCheckCategory.VoidLeak && i.Severity == MapCheckSeverity.Error);

        // Case C: missing floor beneath spawn leaks directly to void.
        VmapDocument docC = BuildCleanSealedRoom();
        docC.Brushes.RemoveAll(b => b.Id == 1); // remove floor
        IReadOnlyList<MapCheckIssue> issuesC = VmapMapChecker.Check(docC);
        Assert.Contains(issuesC, i => i.Category == MapCheckCategory.VoidLeak && i.Severity == MapCheckSeverity.Error);
    }

    [Fact]
    public void T10_Check3_TallStep_Detects48uStepAndClearsWithIntermediateStepOrRamp()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        // Add a 48u tall platform sitting on the floor (Z: 0..48, X: 64..192, Y: -64..64)
        VmapBrush tallPlatform = Box(new Vector3(64, -64, 0), new Vector3(192, 64, 48), id: 20, "textures/base/step");
        tallPlatform.Faces[5].Material = "common/caulk"; // underside touching floor
        doc.Brushes.Add(tallPlatform);

        IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.Check(doc);
        MapCheckIssue stepIssue = Assert.Single(issues, i => i.Category == MapCheckCategory.TallStep);
        Assert.Equal(MapCheckSeverity.Warning, stepIssue.Severity);

        // Add an intermediate 24u step right beside it (X: 32..64, Y: -64..64, Z: 0..24) -> bridges 0->24->48 (both <= 31u).
        VmapBrush midStep = Box(new Vector3(32, -64, 0), new Vector3(64, 64, 24), id: 21, "textures/base/step");
        midStep.Faces[5].Material = "common/caulk";
        midStep.Faces[0].Material = "common/caulk";
        doc.Brushes.Add(midStep);

        issues = VmapMapChecker.Check(doc);
        Assert.DoesNotContain(issues, i => i.Category == MapCheckCategory.TallStep);

        // Now verify a sloped walkable ramp brush bridging 0 -> 48 also resolves TallStep.
        VmapDocument rampDoc = BuildCleanSealedRoom();
        VmapBrush platform = Box(new Vector3(64, -64, 0), new Vector3(192, 64, 48), id: 23, "textures/base/step");
        platform.Faces[5].Material = "common/caulk";
        rampDoc.Brushes.Add(platform);
        Assert.Contains(VmapMapChecker.Check(rampDoc), i => i.Category == MapCheckCategory.TallStep);

        // Wedge ramp from X=-32 (Z=0) up to X=64 (Z=48), slope normal ~ (-0.447, 0, 0.894) >= 0.7 walkable.
        VmapBrush ramp = Box(new Vector3(-32, -64, 0), new Vector3(64, 64, 48), id: 24, "textures/base/ramp");
        ramp.Faces[5].Material = "common/caulk";
        ramp.Faces[0].Material = "common/caulk";
        Vector3 slopeNormal = Vector3.Normalize(new Vector3(-48f, 0f, 96f));
        float slopeDist = Vector3.Dot(slopeNormal, new Vector3(64f, 0f, 48f));
        ramp.Faces[4].Plane = new VmapPlane(slopeNormal, slopeDist);
        rampDoc.Brushes.Add(ramp);
        Assert.DoesNotContain(VmapMapChecker.Check(rampDoc), i => i.Category == MapCheckCategory.TallStep);

        // Now verify a 28u step (<= 31u) alone never triggers TallStep.
        VmapDocument lowDoc = BuildCleanSealedRoom();
        VmapBrush lowPlatform = Box(new Vector3(64, -64, 0), new Vector3(192, 64, 28), id: 22, "textures/base/step");
        lowPlatform.Faces[5].Material = "common/caulk";
        lowDoc.Brushes.Add(lowPlatform);
        Assert.DoesNotContain(VmapMapChecker.Check(lowDoc), i => i.Category == MapCheckCategory.TallStep);
    }

    [Fact]
    public void T10_Check4_NarrowDoorway_Detects20uGapAndIgnores48uAnd2uGaps()
    {
        VmapDocument MakeGapDoc(float gapWidth)
        {
            VmapDocument doc = BuildCleanSealedRoom();
            float half = gapWidth * 0.5f;
            VmapBrush leftJamb = Box(new Vector3(-128, -16, 0), new Vector3(-half, 16, 128), id: 30, "textures/base/wall");
            leftJamb.Faces[5].Material = "common/caulk";
            VmapBrush rightJamb = Box(new Vector3(half, -16, 0), new Vector3(128, 16, 128), id: 31, "textures/base/wall");
            rightJamb.Faces[5].Material = "common/caulk";
            doc.Brushes.Add(leftJamb);
            doc.Brushes.Add(rightJamb);
            return doc;
        }

        // 20u gap (4 < 20 < 32): flagged as NarrowDoorway Warning.
        IReadOnlyList<MapCheckIssue> narrow = VmapMapChecker.Check(MakeGapDoc(20f));
        MapCheckIssue issue = Assert.Single(narrow, i => i.Category == MapCheckCategory.NarrowDoorway);
        Assert.Equal(MapCheckSeverity.Warning, issue.Severity);

        // 48u doorway (>= 32): valid walkable doorway, no warning.
        Assert.DoesNotContain(VmapMapChecker.Check(MakeGapDoc(48f)), i => i.Category == MapCheckCategory.NarrowDoorway);

        // 2u trim seam (<= 4): ignored, no warning.
        Assert.DoesNotContain(VmapMapChecker.Check(MakeGapDoc(2f)), i => i.Category == MapCheckCategory.NarrowDoorway);
    }

    [Fact]
    public void T10_Check5_FloatingOrBuriedEntity_DetectsBuriedSpawnBuriedItemAndFloatingItem()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        // Bury the spawn into the floor (origin Z=8 -> feet at -16, overlapping floor -16..0).
        doc.FindEntity(2)!.SetOrigin(new Vector3(0, 0, 8));
        // Add a floating weapon 48u above floor (bottom at 64 - 16 = 48u > 24u).
        doc.Entities.Add(PointEntity(30, "weapon_rocketlauncher", new Vector3(-96, 0, 64)));
        // Add an item buried inside the east wall (X=264 is inside 256..272).
        doc.Entities.Add(PointEntity(31, "item_armor_big", new Vector3(264, 0, 32)));

        IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.Check(doc);
        List<MapCheckIssue> placement = issues.Where(i => i.Category == MapCheckCategory.FloatingOrBuriedEntity).ToList();

        Assert.Contains(placement, i => i.RelatedEntityId == 2 && i.Severity == MapCheckSeverity.Error && i.Title.Contains("Buried"));
        Assert.Contains(placement, i => i.RelatedEntityId == 30 && i.Severity == MapCheckSeverity.Warning && i.Title.Contains("Floating"));
        Assert.Contains(placement, i => i.RelatedEntityId == 31 && i.Severity == MapCheckSeverity.Warning && i.Title.Contains("Buried"));
    }

    [Fact]
    public void T10_Check6_LightInSolid_FlagsStructuralSolidAndIgnoresDetailOrOpenAir()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        // Solid structural pillar at X [-160, -96], Y [-32, 32], Z [0, 128]
        VmapBrush pillar = Box(new Vector3(-160, -32, 0), new Vector3(-96, 32, 128), id: 40, "textures/base/wall");
        pillar.Faces[5].Material = "common/caulk";
        doc.Brushes.Add(pillar);

        // Detail brush at X [96, 160], Y [96, 160], Z [0, 128]
        VmapBrush detailCrate = Box(new Vector3(96, 96, 0), new Vector3(160, 160, 128), id: 41, "textures/base/wall", isDetail: true);
        detailCrate.Faces[5].Material = "common/caulk";
        doc.Brushes.Add(detailCrate);

        // Light buried inside structural pillar -> flagged!
        doc.Entities.Add(PointEntity(42, "light", new Vector3(-128, 0, 64)));
        // Light inside detail brush -> NOT flagged as structural solid!
        doc.Entities.Add(PointEntity(43, "light", new Vector3(128, 128, 64)));

        IReadOnlyList<MapCheckIssue> lightIssues = VmapMapChecker.Check(doc)
            .Where(i => i.Category == MapCheckCategory.LightInSolid)
            .ToList();

        MapCheckIssue found = Assert.Single(lightIssues);
        Assert.Equal(MapCheckSeverity.Warning, found.Severity);
        Assert.Equal(42, found.RelatedEntityId);
        Assert.Equal(40, found.RelatedBrushId);
    }

    [Fact]
    public void T10_Check7_JumpPadMiss_DetectsMissingBrokenBuriedAndBlockedArcs()
    {
        VmapDocument doc = BuildCleanSealedRoom();

        // 1) Missing target key
        doc.Entities.Add(PointEntity(60, "trigger_push", new Vector3(-160, -160, 16)));

        // 2) Target does not exist
        doc.Entities.Add(PointEntity(61, "trigger_push", new Vector3(-80, -160, 16), ("target", "nowhere")));

        // 3) Target inside solid pillar
        VmapBrush blocker = Box(new Vector3(80, -192, 0), new Vector3(144, -128, 192), id: 62, "textures/base/wall");
        blocker.Faces[5].Material = "common/caulk";
        doc.Brushes.Add(blocker);
        doc.Entities.Add(PointEntity(63, "trigger_push", new Vector3(0, -160, 16), ("target", "buried_dst")));
        doc.Entities.Add(PointEntity(64, "target_position", new Vector3(112, -160, 96), ("targetname", "buried_dst")));

        // 4) Clear target position, but arc passes right through a mid-air solid wall
        VmapBrush midWall = Box(new Vector3(-16, 48, 0), new Vector3(16, 176, 224), id: 65, "textures/base/wall");
        midWall.Faces[5].Material = "common/caulk";
        doc.Brushes.Add(midWall);
        doc.Entities.Add(PointEntity(66, "trigger_push", new Vector3(-128, 112, 16), ("target", "blocked_dst")));
        doc.Entities.Add(PointEntity(67, "target_position", new Vector3(128, 112, 64), ("targetname", "blocked_dst")));

        // 5) Valid jump pad with unobstructed arc -> must NOT be flagged
        doc.Entities.Add(PointEntity(68, "trigger_push", new Vector3(-160, 192, 16), ("target", "good_dst")));
        doc.Entities.Add(PointEntity(69, "target_position", new Vector3(0, 192, 128), ("targetname", "good_dst")));

        List<MapCheckIssue> padIssues = VmapMapChecker.Check(doc)
            .Where(i => i.Category == MapCheckCategory.JumpPadMiss)
            .ToList();

        Assert.Contains(padIssues, i => i.RelatedEntityId == 60 && i.Severity == MapCheckSeverity.Error);
        Assert.Contains(padIssues, i => i.RelatedEntityId == 61 && i.Severity == MapCheckSeverity.Error);
        Assert.Contains(padIssues, i => i.RelatedEntityId == 63 && i.Severity == MapCheckSeverity.Error);
        Assert.Contains(padIssues, i => i.RelatedEntityId == 66 && i.Severity == MapCheckSeverity.Warning);
        Assert.DoesNotContain(padIssues, i => i.RelatedEntityId == 68);
    }

    [Fact]
    public void T10_Check8_BuriedTexturedFace_DetectsCoveredFacesAndSkipsCaulkOrNodraw()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        // Two flush adjacent brushes sharing plane X=0, both textured on their touching faces (+X on A, -X on B).
        VmapBrush a = Box(new Vector3(-64, 64, 0), new Vector3(0, 128, 64), id: 70, "textures/base/crate");
        a.Faces[5].Material = "common/caulk";
        VmapBrush b = Box(new Vector3(0, 64, 0), new Vector3(64, 128, 64), id: 71, "textures/base/crate");
        b.Faces[5].Material = "common/caulk";
        doc.Brushes.Add(a);
        doc.Brushes.Add(b);

        List<MapCheckIssue> buried = VmapMapChecker.Check(doc)
            .Where(i => i.Category == MapCheckCategory.BuriedTexturedFace)
            .ToList();

        Assert.Equal(2, buried.Count);
        Assert.All(buried, i => Assert.Equal(MapCheckSeverity.Info, i.Severity));
        Assert.Contains(buried, i => i.RelatedBrushId == 70 && i.RelatedFaceIndex == 0);
        Assert.Contains(buried, i => i.RelatedBrushId == 71 && i.RelatedFaceIndex == 1);

        // Mark one common/caulk and one SurfaceNoDraw -> both warnings vanish.
        a.Faces[0].Material = "common/caulk";
        b.Faces[1].SurfaceFlags |= VmapGeometryBuilder.SurfaceNoDraw;

        Assert.DoesNotContain(VmapMapChecker.Check(doc), i => i.Category == MapCheckCategory.BuriedTexturedFace);
    }

    [Fact]
    public void T10_SeveritySortingAndCommandRegistryCoverage()
    {
        VmapDocument doc = BuildCleanSealedRoom();
        doc.Entities.RemoveAll(e => e.ClassName == "info_player_deathmatch"); // Error: MissingSpawns
        doc.Entities.Add(PointEntity(80, "item_health_medium", new Vector3(0, 0, 64))); // Warning: Floating
        VmapBrush boxA = Box(new Vector3(-64, 64, 0), new Vector3(0, 128, 64), id: 81, "textures/base/crate");
        VmapBrush boxB = Box(new Vector3(0, 64, 0), new Vector3(64, 128, 64), id: 82, "textures/base/crate");
        doc.Brushes.Add(boxA);
        doc.Brushes.Add(boxB);

        IReadOnlyList<MapCheckIssue> issues = VmapMapChecker.Check(doc);
        VmapMapChecker.CountBySeverity(issues, out int errors, out int warnings, out int infos);

        Assert.True(errors >= 1);
        Assert.True(warnings >= 1);
        Assert.True(infos >= 1);

        // Verify monotonic severity sorting: Error (0) <= Warning (1) <= Info (2)
        for (int i = 1; i < issues.Count; i++)
            Assert.True(issues[i - 1].Severity <= issues[i].Severity);

        // Verify Command Finder includes T8/T9/T10 commands and S2 cvar registry includes cl_editor_selection_undo.
        IReadOnlyList<EditorCommandEntry> catalog = EditorCommandFinderModel.DefaultCatalog;
        Assert.Contains(catalog, c => c.Command == "editor_find_replace");
        Assert.Contains(catalog, c => c.Command == "editor_undo_sel");
        Assert.Contains(catalog, c => c.Command == "editor_redo_sel");
        Assert.Contains(catalog, c => c.Command == "editor_check_map");
        Assert.Contains(catalog, c => c.Command.StartsWith("editor_goto_pos", StringComparison.Ordinal));
        Assert.True(EditorCvarRegistry.TryGet(EditorCvarRegistry.CvarSelectionUndo, out _));
    }
}
