using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog H6/H7/H8 Godot-free models:
/// <see cref="EditorToolWheelModel"/>, <see cref="EditorContextMenuModel"/>, and
/// <see cref="EditorCommandFinderModel"/>.
/// </summary>
public class EditorHudH678Tests
{
    // =========================================================================
    //  H6 — EditorToolWheelModel
    // =========================================================================

    [Fact]
    public void ToolWheel_OuterRing_HasAll14Tools_StartingWithSelectAtTop()
    {
        IReadOnlyList<EditorToolMeta> outer = EditorToolWheelModel.OuterSectors;
        Assert.Equal(14, outer.Count);
        Assert.Equal(EditorTool.Select, outer[0].Tool);

        HashSet<EditorTool> seen = new();
        foreach (EditorToolMeta meta in outer)
            Assert.True(seen.Add(meta.Tool), $"duplicate tool {meta.Tool} in outer wheel");

        foreach (EditorTool tool in EditorTools.All)
            Assert.Contains(tool, seen);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(10f, -15f)]
    [InlineData(-40f, 40f)]
    [InlineData(0f, -65.5f)]
    public void ToolWheel_DeadZone_ReturnsNone(float dx, float dy)
    {
        WheelHit hit = EditorToolWheelModel.HitTest(
            dx, dy,
            innerDeadRadius: 66f,
            innerOuterRadius: 148f,
            outerOuterRadius: 272f,
            activeTool: EditorTool.Brush);

        Assert.True(hit.IsNone);
        Assert.Equal(WheelHitKind.None, hit.Kind);
        Assert.Equal(-1, hit.SectorIndex);
        Assert.Equal(string.Empty, hit.Command);
    }

    [Fact]
    public void ToolWheel_OuterRing_HitsEveryToolAcrossFull360Degrees()
    {
        IReadOnlyList<EditorToolMeta> sectors = EditorToolWheelModel.OuterSectors;
        const float deadR = 66f;
        const float innerOuterR = 148f;
        const float outerOuterR = 272f;
        const float sampleR = 210f;

        for (int i = 0; i < sectors.Count; i++)
        {
            float angle = EditorToolWheelModel.SectorCenterAngle(i, sectors.Count);
            (float dx, float dy) = EditorToolWheelModel.PolarOffset(sampleR, angle);

            WheelHit hit = EditorToolWheelModel.HitTest(dx, dy, deadR, innerOuterR, outerOuterR, EditorTool.Brush);

            Assert.True(hit.IsOuterTool, $"sector {i} ({sectors[i].Tool}) should hit OuterTool");
            Assert.Equal(i, hit.SectorIndex);
            Assert.Equal(sectors[i].Tool, hit.Tool);
            Assert.Equal(sectors[i].DisplayName, hit.Label);
            Assert.Equal(sectors[i].Command, hit.Command);
            Assert.False(string.IsNullOrWhiteSpace(hit.Description));
        }

        // Verify straight up (dx=0, dy=-sampleR) maps directly to Select (index 0).
        WheelHit topHit = EditorToolWheelModel.HitTest(0f, -sampleR, deadR, innerOuterR, outerOuterR, EditorTool.None);
        Assert.True(topHit.IsOuterTool);
        Assert.Equal(0, topHit.SectorIndex);
        Assert.Equal(EditorTool.Select, topHit.Tool);
        Assert.Equal("editor_tool Select", topHit.Command);
    }

    [Fact]
    public void ToolWheel_InnerRing_HitsEveryModeOfActiveTool()
    {
        EditorTool tool = EditorTool.Brush;
        IReadOnlyList<ToolMode> modes = EditorToolWheelModel.InnerModesFor(tool);
        Assert.NotEmpty(modes);

        const float deadR = 66f;
        const float innerOuterR = 148f;
        const float outerOuterR = 272f;
        const float sampleR = 110f;

        for (int i = 0; i < modes.Count; i++)
        {
            float angle = EditorToolWheelModel.SectorCenterAngle(i, modes.Count);
            (float dx, float dy) = EditorToolWheelModel.PolarOffset(sampleR, angle);

            WheelHit hit = EditorToolWheelModel.HitTest(dx, dy, deadR, innerOuterR, outerOuterR, tool);

            Assert.True(hit.IsInnerMode, $"inner sector {i} ({modes[i]}) should hit InnerMode");
            Assert.Equal(i, hit.SectorIndex);
            Assert.Equal(tool, hit.Tool);
            Assert.Equal(modes[i], hit.Mode);
            Assert.Equal(EditorTools.Label(modes[i]), hit.Label);
            Assert.Equal(EditorToolWheelModel.CommandForMode(tool, modes[i]), hit.Command);
            Assert.False(string.IsNullOrWhiteSpace(hit.Description));
        }
    }

    [Fact]
    public void ToolWheel_ToolNone_HasEmptyInnerRing_AndOuterRingStillWorks()
    {
        Assert.Empty(EditorToolWheelModel.InnerModesFor(EditorTool.None));

        // Inside inner ring radius for EditorTool.None -> WheelHit.None
        WheelHit innerHit = EditorToolWheelModel.HitTest(
            0f, -110f,
            innerDeadRadius: 66f,
            innerOuterRadius: 148f,
            outerOuterRadius: 272f,
            activeTool: EditorTool.None);
        Assert.True(innerHit.IsNone);

        // Outer ring still resolves cleanly even when activeTool == EditorTool.None
        WheelHit outerHit = EditorToolWheelModel.HitTest(
            0f, -210f,
            innerDeadRadius: 66f,
            innerOuterRadius: 148f,
            outerOuterRadius: 272f,
            activeTool: EditorTool.None);
        Assert.True(outerHit.IsOuterTool);
        Assert.Equal(EditorTool.Select, outerHit.Tool);
    }

    [Fact]
    public void ToolWheel_OutsideFiniteOuterRadiusReturnsNone_InfiniteAllowsDirectionalFlick()
    {
        WheelHit outsideFinite = EditorToolWheelModel.HitTest(
            0f, -350f,
            innerDeadRadius: 66f,
            innerOuterRadius: 148f,
            outerOuterRadius: 272f,
            activeTool: EditorTool.Select);
        Assert.True(outsideFinite.IsNone);

        WheelHit infiniteFlick = EditorToolWheelModel.HitTest(
            0f, -350f,
            innerDeadRadius: 66f,
            innerOuterRadius: 148f,
            outerOuterRadius: float.PositiveInfinity,
            activeTool: EditorTool.Select);
        Assert.True(infiniteFlick.IsOuterTool);
        Assert.Equal(EditorTool.Select, infiniteFlick.Tool);
    }

    // =========================================================================
    //  H7 — EditorContextMenuModel
    // =========================================================================

    [Fact]
    public void ContextMenu_NoSelection_ShowsCreate_OmitsCsgAndDelete()
    {
        var ctx = new EditorContextMenuContext
        {
            ActiveTool = EditorTool.Select,
            ActiveMode = ToolMode.Object,
            SelectionCount = 0,
            ClipboardHasContent = false,
        };

        EditorContextMenuTree tree = EditorContextMenuModel.Build(in ctx);

        Assert.NotEmpty(tree.Items);
        Assert.Contains(tree.Items, i => i.Label == "Create" && i.HasChildren);
        Assert.DoesNotContain(tree.Items, i => i.Label == "CSG");
        Assert.DoesNotContain(tree.Items, i => i.Label == "Delete");
        Assert.DoesNotContain(tree.Items, i => i.Label == "Duplicate");
        Assert.DoesNotContain(tree.Items, i => i.Label == "Paste");
        Assert.Contains(tree.Items, i => i.Command == "editor_find");

        AssertCleanDigitHintsAndNonEmptySubmenus(tree.Items);
    }

    [Fact]
    public void ContextMenu_ClipboardPresent_ExposesPasteAtRoot()
    {
        var ctx = new EditorContextMenuContext
        {
            ActiveTool = EditorTool.Brush,
            ActiveMode = ToolMode.Move,
            SelectionCount = 0,
            ClipboardHasContent = true,
            ClipboardDescription = "2 brushes",
        };

        EditorContextMenuTree tree = EditorContextMenuModel.Build(in ctx);
        EditorContextMenuItem? paste = tree.Items.FirstOrDefault(i => i.Command == "editor_select paste");

        Assert.NotNull(paste);
        Assert.True(paste!.Enabled);
        Assert.Equal("2 brushes", paste.Detail);
        AssertCleanDigitHintsAndNonEmptySubmenus(tree.Items);
    }

    [Fact]
    public void ContextMenu_SingleBrush_IncludesCsgWithMergeDisabled_MultiBrushEnablesMerge()
    {
        var singleCtx = new EditorContextMenuContext
        {
            ActiveTool = EditorTool.Brush,
            ActiveMode = ToolMode.Move,
            SelectionCount = 1,
            SelectedBrushCount = 1,
            SelectionTitle = "Brush #42",
        };
        EditorContextMenuTree singleTree = EditorContextMenuModel.Build(in singleCtx);
        Assert.Equal("Brush #42", singleTree.Title);

        EditorContextMenuItem? singleCsg = singleTree.Items.FirstOrDefault(i => i.Label == "CSG");
        Assert.NotNull(singleCsg);
        Assert.True(singleCsg!.HasChildren);
        EditorContextMenuItem? singleSubtract = singleCsg.Children!.FirstOrDefault(i => i.Command == "editor_csg subtract");
        EditorContextMenuItem? singleMerge = singleCsg.Children!.FirstOrDefault(i => i.Command == "editor_csg merge");
        Assert.NotNull(singleSubtract);
        Assert.True(singleSubtract!.Enabled);
        Assert.NotNull(singleMerge);
        Assert.False(singleMerge!.Enabled);
        Assert.False(string.IsNullOrWhiteSpace(singleMerge.DisabledReason));

        Assert.Contains(singleTree.Items, i => i.Command == "editor_select duplicate");
        Assert.Contains(singleTree.Items, i => i.Command == "editor_select delete" && i.IsDestructive);
        Assert.Contains(singleTree.Items, i => i.Label == "Surface / Texture" && i.HasChildren);
        AssertCleanDigitHintsAndNonEmptySubmenus(singleTree.Items);

        // Multi-brush selection enables CSG Merge
        var multiCtx = singleCtx with
        {
            SelectionCount = 3,
            SelectedBrushCount = 3,
            SelectionTitle = "3 brushes",
        };
        EditorContextMenuTree multiTree = EditorContextMenuModel.Build(in multiCtx);
        EditorContextMenuItem? multiCsg = multiTree.Items.FirstOrDefault(i => i.Label == "CSG");
        Assert.NotNull(multiCsg);
        EditorContextMenuItem? multiMerge = multiCsg!.Children!.FirstOrDefault(i => i.Command == "editor_csg merge");
        Assert.NotNull(multiMerge);
        Assert.True(multiMerge!.Enabled);
        Assert.Null(multiMerge.DisabledReason);
        AssertCleanDigitHintsAndNonEmptySubmenus(multiTree.Items);
    }

    [Fact]
    public void ContextMenu_EntitySelection_ShowsEntitySubmenuAndOmitsBrushCsg()
    {
        var entityCtx = new EditorContextMenuContext
        {
            ActiveTool = EditorTool.Entity,
            ActiveMode = ToolMode.Move,
            SelectionCount = 1,
            SelectedEntityCount = 1,
            SelectionIsLight = false,
            SelectionTitle = "info_player_deathmatch",
        };
        EditorContextMenuTree entityTree = EditorContextMenuModel.Build(in entityCtx);
        Assert.Contains(entityTree.Items, i => i.Label == "Entity" && i.HasChildren);
        Assert.DoesNotContain(entityTree.Items, i => i.Label == "CSG");
        Assert.Contains(FlattenCommands(entityTree.Items), cmd => cmd == "editor_entity keys");
        AssertCleanDigitHintsAndNonEmptySubmenus(entityTree.Items);

        // Light entity selection adapts label and offers Light Properties + Aim Light
        var lightCtx = entityCtx with
        {
            ActiveTool = EditorTool.Light,
            SelectionIsLight = true,
            SelectionTitle = "light",
        };
        EditorContextMenuTree lightTree = EditorContextMenuModel.Build(in lightCtx);
        Assert.Contains(lightTree.Items, i => i.Label == "Light" && i.HasChildren);
        HashSet<string> lightCmds = FlattenCommands(lightTree.Items);
        Assert.Contains("editor_light dialog", lightCmds);
        Assert.Contains("editor_light aim", lightCmds);
        AssertCleanDigitHintsAndNonEmptySubmenus(lightTree.Items);
    }

    [Fact]
    public void ContextMenu_PreservesLegacyEditorMenuPanelCapabilities()
    {
        var fullCtx = new EditorContextMenuContext
        {
            ActiveTool = EditorTool.Clip,
            ActiveMode = ToolMode.TwoPoint,
            SelectionCount = 2,
            SelectedBrushCount = 2,
            SelectedFaceCount = 1,
            ClipboardHasContent = true,
            ClipboardDescription = "1 brush",
            HasPickedShader = true,
            PickedShader = "textures/common/caulk",
            HiddenCount = 3,
            HasRegion = true,
            CanUndo = true,
            UndoLabel = "Move Brush #1",
            CanRedo = true,
            RedoLabel = "Scale Brush #1",
            IsDirty = true,
            OrthoOpen = true,
        };

        EditorContextMenuTree tree = EditorContextMenuModel.Build(in fullCtx);
        HashSet<string> cmds = FlattenCommands(tree.Items);

        string[] expectedLegacyCommands =
        {
            "editor_tool Select",
            "editor_tool Brush",
            "editor_tool Clip",
            "editor_clip keep",
            "editor_select copy",
            "editor_select paste",
            "editor_select duplicate",
            "editor_select delete",
            "editor_select deselect",
            "editor_csg subtract",
            "editor_csg hollow",
            "editor_csg room",
            "editor_csg merge",
            "editor_hide",
            "editor_hide unselected",
            "editor_hide show",
            "editor_region",
            "editor_region off",
            "editor_group off",
            "editor_group list",
            "editor_shader pick",
            "editor_shader apply",
            "editor_shader browse",
            "editor_shader fit",
            "editor_shader flags",
            "editor_extrude",
            "editor_brush_create",
            "editor_entity palette",
            "editor_light create",
            "editor_patch palette",
            "editor_ortho",
            "editor_ortho_axis",
            "editor_camera here",
            "editor_camera frame",
            "editor_grid",
            "editor_grid_size +",
            "editor_grid_snap",
            "editor_grid_snap_size +",
            "editor_snap",
            "editor_snap_dist +",
            "editor_flyspeed +",
            "editor_wire",
            "editor_rebake",
            "editor_show_bsp",
            "editor_undo",
            "editor_redo",
            "editor_history",
            "editor_mapinfo",
            "editor_prefab save prefab1",
            "editor_prefab place prefab1",
            "editor_bots 2",
            "editor_save",
            "editor_playtest",
            "editor_find",
        };

        foreach (string expected in expectedLegacyCommands)
            Assert.Contains(expected, cmds);
    }

    // =========================================================================
    //  H8 — EditorCommandFinderModel
    // =========================================================================

    [Fact]
    public void CommandFinder_CatalogCoversAll14ToolsAndAll5Workspaces()
    {
        List<EditorCommandEntry> catalog = EditorCommandFinderModel.BuildCatalog();
        Assert.NotEmpty(catalog);

        HashSet<string> commands = new(catalog.Select(e => e.Command), StringComparer.OrdinalIgnoreCase);
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);

        foreach (EditorCommandEntry entry in catalog)
        {
            Assert.True(ids.Add(entry.Id), $"duplicate command id '{entry.Id}'");
            Assert.False(string.IsNullOrWhiteSpace(entry.Title));
            Assert.False(string.IsNullOrWhiteSpace(entry.Category));
            Assert.False(string.IsNullOrWhiteSpace(entry.Description));
            Assert.False(string.IsNullOrWhiteSpace(entry.Command));
        }

        foreach (EditorTool tool in EditorTools.All)
            Assert.Contains(EditorToolRailModel.CommandForTool(tool), commands);

        foreach (EditorWorkspace ws in EditorWorkspaceInfo.All)
            Assert.Contains(EditorWorkspaceInfo.Command(ws), commands);

        // Verify key core commands exist
        Assert.Contains("editor_import", commands);
        Assert.Contains("editor_save", commands);
        Assert.Contains("editor_undo", commands);
        Assert.Contains("editor_redo", commands);
        Assert.Contains("editor_grid", commands);
        Assert.Contains("editor_snap", commands);
        Assert.Contains("editor_csg subtract", commands);
        Assert.Contains("editor_csg merge", commands);
        Assert.Contains("editor_hide", commands);
        Assert.Contains("editor_region", commands);
        Assert.Contains("editor_rebake", commands);
        Assert.Contains("editor_playtest", commands);
        Assert.Contains("editor_cursor", commands);
        Assert.Contains("editor_hints_reset", commands);
    }

    [Fact]
    public void CommandFinder_EmptyQuery_ReturnsTopEntriesBoundedByMaxResults()
    {
        IReadOnlyList<EditorCommandEntry> catalog = EditorCommandFinderModel.DefaultCatalog;

        IReadOnlyList<EditorCommandEntry> top5 = EditorCommandFinderModel.Search(catalog, "", maxResults: 5);
        Assert.Equal(5, top5.Count);
        for (int i = 0; i < 5; i++)
            Assert.Equal(catalog[i].Id, top5[i].Id);

        IReadOnlyList<EditorCommandEntry> whitespace = EditorCommandFinderModel.Search(catalog, "   ", maxResults: 3);
        Assert.Equal(3, whitespace.Count);
        Assert.Equal(catalog[0].Id, whitespace[0].Id);
    }

    [Fact]
    public void CommandFinder_UnknownQuery_ReturnsEmpty()
    {
        IReadOnlyList<EditorCommandEntry> results = EditorCommandFinderModel.Search("zzzxxyy_nonexistent_cmd");
        Assert.Empty(results);
    }

    [Fact]
    public void CommandFinder_RanksExactAndTitlePrefixAheadOfDescriptionMatches()
    {
        var custom = new List<EditorCommandEntry>
        {
            new("desc.only", "Unrelated Action", "Misc", "Mentioning bevel only inside its explanation text.", "editor_misc", EditorIconId.ActionSettings),
            new("word.match", "Apply Smooth Bevel", "Edit", "Smooths corners.", "editor_smooth_bevel", EditorIconId.ToolEdge),
            new("prefix.match", "Bevel Edge", "Edit", "Chamfers an edge.", "editor_bevel", EditorIconId.ToolEdge),
            new("exact.match", "Bevel", "Edit", "Exact title match.", "editor_bevel_now", EditorIconId.ToolEdge),
        };

        IReadOnlyList<EditorCommandEntry> ranked = EditorCommandFinderModel.Search(custom, "bevel", maxResults: 10);

        Assert.Equal(4, ranked.Count);
        Assert.Equal("exact.match", ranked[0].Id);
        Assert.Equal("prefix.match", ranked[1].Id);
        Assert.Equal("word.match", ranked[2].Id);
        Assert.Equal("desc.only", ranked[3].Id);
    }

    [Fact]
    public void CommandFinder_SupportsDynamicExtensionAndMultiTokenQueries()
    {
        List<EditorCommandEntry> extended = EditorCommandFinderModel.BuildCatalog();
        extended.Add(new EditorCommandEntry(
            Id: "shape.stairs",
            Title: "Build Stairs",
            Category: "Shape",
            Description: "Build a straight flight of walkable steps between two heights.",
            Command: "editor_build stairs",
            Icon: EditorIconId.WorkspaceBlocks,
            Keywords: "steps flight staircase"));

        IReadOnlyList<EditorCommandEntry> results = EditorCommandFinderModel.Search(extended, "build stairs", maxResults: 10);
        Assert.NotEmpty(results);
        Assert.Equal("shape.stairs", results[0].Id);

        // Multi-word AND semantics: all tokens must match.
        IReadOnlyList<EditorCommandEntry> csgMerge = EditorCommandFinderModel.Search(extended, "csg merge", maxResults: 10);
        Assert.NotEmpty(csgMerge);
        Assert.Equal("editor_csg merge", csgMerge[0].Command);
    }

    // =========================================================================
    //  Helpers
    // =========================================================================

    private static void AssertCleanDigitHintsAndNonEmptySubmenus(IReadOnlyList<EditorContextMenuItem> items)
    {
        int expectedDigit = 1;
        foreach (EditorContextMenuItem item in items)
        {
            if (item.IsSeparator)
            {
                Assert.Equal(0, item.DigitHint);
                continue;
            }

            if (expectedDigit <= 9)
            {
                Assert.Equal(expectedDigit, item.DigitHint);
                expectedDigit++;
            }
            else
            {
                Assert.Equal(0, item.DigitHint);
            }

            if (item.Children is not null)
            {
                Assert.NotEmpty(item.Children);
                AssertCleanDigitHintsAndNonEmptySubmenus(item.Children);
            }
        }
    }

    private static HashSet<string> FlattenCommands(IReadOnlyList<EditorContextMenuItem> items)
    {
        var cmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(items, cmds);
        return cmds;

        static void Collect(IReadOnlyList<EditorContextMenuItem> list, HashSet<string> target)
        {
            foreach (EditorContextMenuItem item in list)
            {
                if (!string.IsNullOrEmpty(item.Command))
                    target.Add(item.Command);
                if (item.Children is { Count: > 0 } children)
                    Collect(children, target);
            }
        }
    }
}
