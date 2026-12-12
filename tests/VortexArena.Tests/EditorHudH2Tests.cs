using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for the Godot-free H2 workspace switcher metadata and top/status bar formatting core
/// (<see cref="EditorWorkspaceInfo"/>, <see cref="EditorStatusSnapshot"/>, <see cref="EditorStatusFormatter"/>).
/// </summary>
public class EditorHudH2Tests
{
    // =========================================================================
    //  EditorWorkspaceInfo
    // =========================================================================

    [Fact]
    public void WorkspaceCatalogListsAllFiveWorkspacesInTabOrder()
    {
        Assert.Equal(
            new[]
            {
                EditorWorkspace.Blocks,
                EditorWorkspace.Fly,
                EditorWorkspace.Radiant,
                EditorWorkspace.Decorate,
                EditorWorkspace.Play,
            },
            EditorWorkspaceInfo.All);

        Assert.Equal(5, EditorWorkspaceInfo.Descriptors.Count);
        Assert.Equal("cl_editor_workspace_default", EditorWorkspaceInfo.CvarDefaultWorkspace);
        // Decision O4-B: editor opens in Blocks by default once Blocks (Phase 3 K1-K8) ships.
        Assert.Equal("blocks", EditorWorkspaceInfo.DefaultWorkspaceValue);
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.DefaultWorkspace);
    }

    [Theory]
    [InlineData(EditorWorkspace.Blocks, "Blocks", "f5", EditorIconId.WorkspaceBlocks, false, "editor_workspace blocks")]
    [InlineData(EditorWorkspace.Fly, "Fly", "f6", EditorIconId.WorkspaceFly, false, "editor_workspace fly")]
    [InlineData(EditorWorkspace.Radiant, "Radiant", "f7", EditorIconId.WorkspaceRadiant, true, "editor_workspace radiant")]
    [InlineData(EditorWorkspace.Decorate, "Decorate", "f8", EditorIconId.WorkspaceDecorate, false, "editor_workspace decorate")]
    [InlineData(EditorWorkspace.Play, "Play", "f9", EditorIconId.WorkspacePlay, false, "editor_workspace play")]
    public void WorkspaceDescriptorMetadataMatchesSpec(
        EditorWorkspace ws,
        string expectedLabel,
        string expectedKey,
        EditorIconId expectedIcon,
        bool expectedForcesCursor,
        string expectedCommand)
    {
        EditorWorkspaceDescriptor desc = EditorWorkspaceInfo.Get(ws);

        Assert.Equal(ws, desc.Workspace);
        Assert.Equal(expectedLabel, EditorWorkspaceInfo.Label(ws));
        Assert.Equal(expectedKey, EditorWorkspaceInfo.DefaultKey(ws));
        Assert.Equal(expectedIcon, EditorWorkspaceInfo.Icon(ws));
        Assert.Equal(expectedForcesCursor, EditorWorkspaceInfo.ForcesFreeCursor(ws));
        Assert.Equal(expectedCommand, EditorWorkspaceInfo.Command(ws));
        Assert.False(string.IsNullOrWhiteSpace(EditorWorkspaceInfo.Description(ws)));
        Assert.True(EditorWorkspaceInfo.TryParse(EditorWorkspaceInfo.Token(ws), out EditorWorkspace parsed));
        Assert.Equal(ws, parsed);
    }

    [Theory]
    [InlineData("blocks", EditorWorkspace.Blocks)]
    [InlineData("BLOCKS", EditorWorkspace.Blocks)]
    [InlineData(" block ", EditorWorkspace.Blocks)]
    [InlineData("fly", EditorWorkspace.Fly)]
    [InlineData("Radiant", EditorWorkspace.Radiant)]
    [InlineData("decorate", EditorWorkspace.Decorate)]
    [InlineData("decor", EditorWorkspace.Decorate)]
    [InlineData("play", EditorWorkspace.Play)]
    [InlineData("playtest", EditorWorkspace.Play)]
    public void ParseRecognizesValidTokensCaseInsensitively(string input, EditorWorkspace expected)
    {
        Assert.True(EditorWorkspaceInfo.TryParse(input, out EditorWorkspace parsed));
        Assert.Equal(expected, parsed);
        Assert.Equal(expected, EditorWorkspaceInfo.Parse(input));
        Assert.Equal(expected, EditorWorkspaceInfo.ParseOrDefault(input, EditorWorkspace.Decorate));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sculpt")]
    [InlineData("123")]
    public void ParseRejectsInvalidInputAndHonorsFallback(string? input)
    {
        Assert.False(EditorWorkspaceInfo.TryParse(input, out _));
        Assert.Null(EditorWorkspaceInfo.Parse(input));
        Assert.Equal(EditorWorkspace.Radiant, EditorWorkspaceInfo.ParseOrDefault(input, EditorWorkspace.Radiant));
    }

    [Fact]
    public void ResolveInitialWorkspaceHonorsCvarAndO4BFallback()
    {
        Assert.Equal(EditorWorkspace.Radiant, EditorWorkspaceInfo.ResolveInitialWorkspace("radiant", blocksAvailable: false));
        Assert.Equal(EditorWorkspace.Decorate, EditorWorkspaceInfo.ResolveInitialWorkspace("decorate", blocksAvailable: true));

        // Never boots directly into Play; falls back to Fly until Blocks ships (O4-B), then Blocks.
        Assert.Equal(EditorWorkspace.Fly, EditorWorkspaceInfo.ResolveInitialWorkspace("play", blocksAvailable: false));
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace("play", blocksAvailable: true));
        Assert.Equal(EditorWorkspace.Fly, EditorWorkspaceInfo.ResolveInitialWorkspace(null, blocksAvailable: false));
        Assert.Equal(EditorWorkspace.Blocks, EditorWorkspaceInfo.ResolveInitialWorkspace("", blocksAvailable: true));
    }

    [Fact]
    public void RadiantWorkspaceForcesFreeCursorInCursorStateMachine()
    {
        var cursor = new EditorCursorState();

        cursor.WorkspaceForcesFreeCursor = EditorWorkspaceInfo.ForcesFreeCursor(EditorWorkspace.Fly);
        Assert.False(cursor.PointerVisible);

        cursor.WorkspaceForcesFreeCursor = EditorWorkspaceInfo.ForcesFreeCursor(EditorWorkspace.Radiant);
        Assert.True(cursor.PointerVisible);
        Assert.True(cursor.PanelsClickable);

        // Temporary RMB peek works while in Radiant
        Assert.True(cursor.OnRightMouse(pressed: true, pointerOverUi: false));
        Assert.False(cursor.PointerVisible);
        Assert.True(cursor.OnRightMouse(pressed: false, pointerOverUi: false));
        Assert.True(cursor.PointerVisible);

        // Switching back to Fly restores captured mouse-look
        cursor.WorkspaceForcesFreeCursor = EditorWorkspaceInfo.ForcesFreeCursor(EditorWorkspace.Fly);
        Assert.False(cursor.PointerVisible);
    }

    // =========================================================================
    //  Top-bar formatting
    // =========================================================================

    [Theory]
    [InlineData("stormkeep", false, "stormkeep.vmap")]
    [InlineData("stormkeep", true, "stormkeep.vmap *")]
    [InlineData("stormkeep.vmap", false, "stormkeep.vmap")]
    [InlineData("stormkeep.VMAP", true, "stormkeep.VMAP *")]
    [InlineData("", false, "untitled.vmap")]
    [InlineData(null, true, "untitled.vmap *")]
    public void FormatMapTitleNormalizesExtensionAndDirtyStar(string? mapName, bool dirty, string expected)
        => Assert.Equal(expected, EditorStatusFormatter.FormatMapTitle(mapName, dirty));

    [Fact]
    public void FormatProblemsDistinguishesCleanWarningsAndErrors()
    {
        Assert.Equal(new EditorFormattedChip("No problems", EditorStatusTone.Good),
            EditorStatusFormatter.FormatProblems(0));
        Assert.Equal(new EditorFormattedChip("1 problem", EditorStatusTone.Warn),
            EditorStatusFormatter.FormatProblems(1, errorCount: 0));
        Assert.Equal(new EditorFormattedChip("4 problems", EditorStatusTone.Warn),
            EditorStatusFormatter.FormatProblems(4, errorCount: 0));
        Assert.Equal(new EditorFormattedChip("2 problems", EditorStatusTone.Bad),
            EditorStatusFormatter.FormatProblems(2, errorCount: 1));
    }

    [Fact]
    public void FormatCoEditorsAndHiddenAlertsHandleZeroSingleAndPlural()
    {
        Assert.Equal(string.Empty, EditorStatusFormatter.FormatCoEditors(0));
        Assert.Equal(string.Empty, EditorStatusFormatter.FormatCoEditors(1));
        Assert.Equal("2 editors", EditorStatusFormatter.FormatCoEditors(2));

        Assert.Equal(string.Empty, EditorStatusFormatter.FormatHiddenAlert(0, 0));
        Assert.Equal("5 hidden", EditorStatusFormatter.FormatHiddenAlert(5, 0));
        Assert.Equal("1 group hidden", EditorStatusFormatter.FormatHiddenAlert(0, 1));
        Assert.Equal("3 groups hidden", EditorStatusFormatter.FormatHiddenAlert(0, 3));
        Assert.Equal("4 hidden · 2 grp", EditorStatusFormatter.FormatHiddenAlert(4, 2));
    }

    // =========================================================================
    //  Status-bar formatting
    // =========================================================================

    [Fact]
    public void FormatGridAlignAndSnapReflectOnOffAndSizes()
    {
        Assert.Equal("Grid 64u", EditorStatusFormatter.FormatGridStatus(true, 64f));
        Assert.Equal("Grid 64u off", EditorStatusFormatter.FormatGridStatus(false, 64f));

        Assert.Equal("Align 16u", EditorStatusFormatter.FormatAlignStatus(true, 16f));
        Assert.Equal("Align 8u off", EditorStatusFormatter.FormatAlignStatus(false, 8f));

        Assert.Equal("Snap 16u", EditorStatusFormatter.FormatSnapStatus(true, 16f));
        Assert.Equal("Snap 4.5u off", EditorStatusFormatter.FormatSnapStatus(false, 4.5f));
    }

    [Fact]
    public void FormatSelectionSummaryHandlesEmptySingleMultiAndMixed()
    {
        Assert.Equal("No selection", EditorStatusFormatter.FormatSelectionSummary(0, VmapSelectionKind.None));
        Assert.Equal("Brush #412", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Brush, brushId: 412));
        Assert.Equal("Face 2 · Brush #412", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Face, brushId: 412, faceIndex: 2));
        Assert.Equal("Edge · Brush #10", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Edge, brushId: 10));
        Assert.Equal("Vertex · Brush #10", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Vertex, brushId: 10));
        Assert.Equal("Patch #7", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Patch, patchId: 7));
        Assert.Equal("info_player_deathmatch", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Entity, entityId: 3, entityLabel: "info_player_deathmatch"));
        Assert.Equal("Entity #3", EditorStatusFormatter.FormatSelectionSummary(1, VmapSelectionKind.Entity, entityId: 3));

        Assert.Equal("3 brushes", EditorStatusFormatter.FormatSelectionSummary(3, VmapSelectionKind.Brush));
        Assert.Equal("2 patches", EditorStatusFormatter.FormatSelectionSummary(2, VmapSelectionKind.Patch));
        Assert.Equal("4 vertices", EditorStatusFormatter.FormatSelectionSummary(4, VmapSelectionKind.Vertex));
        Assert.Equal("5 entities", EditorStatusFormatter.FormatSelectionSummary(5, VmapSelectionKind.Entity));
        Assert.Equal("6 items", EditorStatusFormatter.FormatSelectionSummary(6, VmapSelectionKind.Brush, mixed: true));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("caulk", "caulk")]
    [InlineData("common/caulk", "common/caulk")]
    [InlineData("textures/base_wall/concrete01", "base_wall/concrete01")]
    [InlineData("/textures/metal/trim_orange/", "metal/trim_orange")]
    public void FormatShortMaterialKeepsLastTwoSegments(string? material, string expected)
        => Assert.Equal(expected, EditorStatusFormatter.FormatShortMaterial(material));

    [Fact]
    public void FormatCoordsFormatsRestingPositionAndLiveDragsInGreen()
    {
        Assert.Equal("X 128 Y -64 Z 96", EditorStatusFormatter.FormatCoords(new Vector3(128f, -64f, 96f)));
        Assert.Equal("X 0 Y 12.5 Z -0.5", EditorStatusFormatter.FormatCoords(new Vector3(-0.001f, 12.5f, -0.5f)));

        var idle = new EditorStatusSnapshot
        {
            HasPosition = true,
            Position = new Vector3(128f, -64f, 96f),
        };
        Assert.Equal(new EditorFormattedChip("X 128 Y -64 Z 96", EditorStatusTone.Neutral),
            EditorStatusFormatter.FormatCoords(in idle));

        var noPos = new EditorStatusSnapshot { HasPosition = false };
        Assert.Equal(string.Empty, EditorStatusFormatter.FormatCoords(in noPos).Text);

        var moveDrag = new EditorStatusSnapshot
        {
            IsDragging = true,
            DragMode = ToolMode.Move,
            DragDelta = new Vector3(32f, 0f, -16f),
            DragAxis = Vector3.UnitX,
            DragSnapped = true,
            DragSnapTarget = "vertex",
        };
        EditorFormattedChip moveChip = EditorStatusFormatter.FormatCoords(in moveDrag);
        Assert.Equal(EditorStatusTone.Good, moveChip.Tone);
        Assert.Equal("Δ X +32 Y 0 Z -16 +X → vertex", moveChip.Text);

        var rotDrag = new EditorStatusSnapshot
        {
            IsDragging = true,
            DragMode = ToolMode.Rotate,
            DragAngle = 45f,
            DragAxis = Vector3.UnitZ,
        };
        Assert.Equal(new EditorFormattedChip("Rot +45° +Z", EditorStatusTone.Good),
            EditorStatusFormatter.FormatCoords(in rotDrag));

        var scaleDrag = new EditorStatusSnapshot
        {
            IsDragging = true,
            DragMode = ToolMode.Scale,
            DragScale = new Vector3(1.5f, 1.5f, 1.5f),
        };
        Assert.Equal(new EditorFormattedChip("Scale 1.5x", EditorStatusTone.Good),
            EditorStatusFormatter.FormatCoords(in scaleDrag));
    }

    [Fact]
    public void FormatFlySpeedAndLightingAndUndoAndSaveStates()
    {
        Assert.Equal("Fly 1.5x", EditorStatusFormatter.FormatFlySpeed(1.5f));
        Assert.Equal("Fly 1x", EditorStatusFormatter.FormatFlySpeed(1f));
        Assert.Equal("Fly 0.25x", EditorStatusFormatter.FormatFlySpeed(0.25f));
        Assert.Equal(string.Empty, EditorStatusFormatter.FormatFlySpeed(0f));

        Assert.Equal(new EditorFormattedChip("Light: Fullbright", EditorStatusTone.Neutral),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: false, baked: false));
        Assert.Equal(new EditorFormattedChip("Light: Baked 24", EditorStatusTone.Good),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: true, baked: true, lightCount: 24));
        Assert.Equal(new EditorFormattedChip("Baking 42% direct", EditorStatusTone.Info),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: true, baked: true, bakeRunning: true, bakeProgress: 0.42f, bakePhase: "direct"));
        Assert.Equal(new EditorFormattedChip("Applying 80%", EditorStatusTone.Info),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: true, baked: true, applyRemaining: 20, applyTotal: 100));
        Assert.Equal(new EditorFormattedChip("Light: Stale", EditorStatusTone.Warn),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: true, baked: true, shadowsStale: true));
        Assert.Equal(new EditorFormattedChip("Light: Live 12", EditorStatusTone.Info),
            EditorStatusFormatter.FormatLightingStatus(lightingEnabled: true, baked: false, lightCount: 12));

        Assert.Equal(string.Empty, EditorStatusFormatter.FormatUndoLabel(false, "Move Brush #4"));
        Assert.Equal("Undo: Move Brush #4", EditorStatusFormatter.FormatUndoLabel(true, "Move Brush #4"));
        Assert.Equal("Undo", EditorStatusFormatter.FormatUndoLabel(true, "   "));
        string truncated = EditorStatusFormatter.FormatUndoLabel(true, "A very long undo description that exceeds thirty two characters");
        Assert.StartsWith("Undo: ", truncated);
        Assert.EndsWith("…", truncated);

        Assert.Equal(new EditorFormattedChip("Saved", EditorStatusTone.Good),
            EditorStatusFormatter.FormatSaveState(isDirty: false));
        Assert.Equal(new EditorFormattedChip("Unsaved", EditorStatusTone.Warn),
            EditorStatusFormatter.FormatSaveState(isDirty: true));
    }
}
