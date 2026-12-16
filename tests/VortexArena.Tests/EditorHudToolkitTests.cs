using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for the Godot-free H1 editor HUD toolkit core:
/// <see cref="EditorIconCatalog"/>, <see cref="EditorGlyphParser"/>, and <see cref="EditorCursorState"/>.
/// </summary>
public class EditorHudToolkitTests
{
    // =========================================================================
    //  EditorIconCatalog
    // =========================================================================

    [Fact]
    public void EveryEditorToolMapsToADistinctIcon()
    {
        var seen = new HashSet<EditorIconId>();
        foreach (EditorTool tool in Enum.GetValues<EditorTool>())
        {
            EditorIconId icon = EditorIconCatalog.ForTool(tool);
            Assert.True(Enum.IsDefined(icon), $"{tool} mapped to undefined icon {icon}");
            Assert.True(seen.Add(icon), $"{tool} collides on icon {icon}");
        }
        Assert.Equal(Enum.GetValues<EditorTool>().Length, seen.Count);
    }

    [Fact]
    public void EveryOfferedToolModeMapsToAMeaningfulIcon()
    {
        Assert.Equal(EditorIconId.ToolNone, EditorIconCatalog.ForMode(ToolMode.None));
        Assert.Equal(EditorIconId.ModeMove, EditorIconCatalog.ForMode(ToolMode.Move));
        Assert.Equal(EditorIconId.ModeRotate, EditorIconCatalog.ForMode(ToolMode.Rotate));
        Assert.Equal(EditorIconId.ModeScale, EditorIconCatalog.ForMode(ToolMode.Scale));
        Assert.Equal(EditorIconId.ModeCreate, EditorIconCatalog.ForMode(ToolMode.Create));
        Assert.Equal(EditorIconId.ModePaste, EditorIconCatalog.ForMode(ToolMode.Paste));
        Assert.Equal(EditorIconId.ActionSnap, EditorIconCatalog.ForMode(ToolMode.SnapToGrid));
        Assert.Equal(EditorIconId.ActionDelete, EditorIconCatalog.ForMode(ToolMode.Remove));

        foreach (EditorTool tool in EditorTools.All)
        {
            foreach (ToolMode mode in EditorTools.ModesFor(tool))
            {
                EditorIconId icon = EditorIconCatalog.ForMode(mode);
                Assert.True(Enum.IsDefined(icon), $"{tool}/{mode} mapped to undefined icon {icon}");
                Assert.NotEqual(EditorIconId.ToolNone, icon);
            }
        }
    }

    [Fact]
    public void EveryIconInCatalogHasAnAccessibleName()
    {
        Assert.Equal(Enum.GetValues<EditorIconId>().Length, EditorIconCatalog.All.Count);
        foreach (EditorIconId icon in EditorIconCatalog.All)
            Assert.False(string.IsNullOrWhiteSpace(EditorIconCatalog.AccessibleName(icon)));
    }

    // =========================================================================
    //  EditorGlyphParser
    // =========================================================================

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseEmptyOrWhitespaceReturnsEmpty(string? spec)
        => Assert.Empty(EditorGlyphParser.Parse(spec));

    [Theory]
    [InlineData("1", "1")]
    [InlineData("g", "G")]
    [InlineData("[g]", "G")]
    [InlineData("Tab", "Tab")]
    [InlineData("[tab]", "Tab")]
    [InlineData("Escape", "Esc")]
    [InlineData("Delete", "Del")]
    [InlineData("Space", "Space")]
    [InlineData("f5", "F5")]
    [InlineData("+", "+")]
    [InlineData("[+]", "+")]
    public void ParseSingleKeyNormalizesLabel(string spec, string expected)
    {
        IReadOnlyList<EditorInputGlyph> tokens = EditorGlyphParser.Parse(spec);
        EditorInputGlyph glyph = Assert.Single(tokens);
        Assert.Equal(GlyphKind.KeyCap, glyph.Kind);
        Assert.Equal(expected, glyph.Label);
        Assert.Equal(MouseGlyphKind.None, glyph.Mouse);
        Assert.False(glyph.IsUnbound);
    }

    [Theory]
    [InlineData("--")]
    [InlineData("[--]")]
    [InlineData("unbound")]
    public void ParseUnboundSetsIsUnboundFlag(string spec)
    {
        IReadOnlyList<EditorInputGlyph> tokens = EditorGlyphParser.Parse(spec);
        EditorInputGlyph glyph = Assert.Single(tokens);
        Assert.Equal(GlyphKind.KeyCap, glyph.Kind);
        Assert.Equal("--", glyph.Label);
        Assert.True(glyph.IsUnbound);
        Assert.True(EditorGlyphParser.IsUnbound(spec));
        Assert.Equal("--", EditorGlyphParser.FormatKeyLabel(spec));
    }

    [Fact]
    public void ParseModifierKeyCombosPreservesOrderAndSeparators()
    {
        IReadOnlyList<EditorInputGlyph> ctrlZ = EditorGlyphParser.Parse("Ctrl+Z");
        Assert.Equal(3, ctrlZ.Count);
        Assert.Equal(EditorInputGlyph.Key("Ctrl"), ctrlZ[0]);
        Assert.Equal(EditorInputGlyph.Sep("+"), ctrlZ[1]);
        Assert.Equal(EditorInputGlyph.Key("Z"), ctrlZ[2]);

        IReadOnlyList<EditorInputGlyph> shiftLmb = EditorGlyphParser.Parse("Shift+LMB");
        Assert.Equal(3, shiftLmb.Count);
        Assert.Equal(EditorInputGlyph.Key("Shift"), shiftLmb[0]);
        Assert.Equal(EditorInputGlyph.Sep("+"), shiftLmb[1]);
        Assert.Equal(EditorInputGlyph.MouseGlyph(MouseGlyphKind.Left, "LMB"), shiftLmb[2]);

        IReadOnlyList<EditorInputGlyph> ctrlPlus = EditorGlyphParser.Parse("Ctrl++");
        Assert.Equal(3, ctrlPlus.Count);
        Assert.Equal(EditorInputGlyph.Key("Ctrl"), ctrlPlus[0]);
        Assert.Equal(EditorInputGlyph.Sep("+"), ctrlPlus[1]);
        Assert.Equal(EditorInputGlyph.Key("+"), ctrlPlus[2]);
    }

    [Fact]
    public void ParseGesturePrefixesEmitSeparatorThenGlyph()
    {
        IReadOnlyList<EditorInputGlyph> holdQ = EditorGlyphParser.Parse("Hold Q");
        Assert.Equal(2, holdQ.Count);
        Assert.Equal(EditorInputGlyph.Sep("Hold"), holdQ[0]);
        Assert.Equal(EditorInputGlyph.Key("Q"), holdQ[1]);

        IReadOnlyList<EditorInputGlyph> holdGWheel = EditorGlyphParser.Parse("Hold [g]+Wheel");
        Assert.Equal(4, holdGWheel.Count);
        Assert.Equal(EditorInputGlyph.Sep("Hold"), holdGWheel[0]);
        Assert.Equal(EditorInputGlyph.Key("G"), holdGWheel[1]);
        Assert.Equal(EditorInputGlyph.Sep("+"), holdGWheel[2]);
        Assert.Equal(EditorInputGlyph.MouseGlyph(MouseGlyphKind.Wheel, "Wheel"), holdGWheel[3]);
    }

    [Theory]
    [InlineData("LMB", MouseGlyphKind.Left, "LMB")]
    [InlineData("MOUSE1", MouseGlyphKind.Left, "LMB")]
    [InlineData("RMB", MouseGlyphKind.Right, "RMB")]
    [InlineData("MOUSE2", MouseGlyphKind.Right, "RMB")]
    [InlineData("MMB", MouseGlyphKind.Middle, "MMB")]
    [InlineData("MOUSE3", MouseGlyphKind.Middle, "MMB")]
    [InlineData("Wheel", MouseGlyphKind.Wheel, "Wheel")]
    [InlineData("MWHEEL", MouseGlyphKind.Wheel, "Wheel")]
    [InlineData("MWHEELUP", MouseGlyphKind.WheelUp, "Wheel\u2191")]
    [InlineData("MWHEELDOWN", MouseGlyphKind.WheelDown, "Wheel\u2193")]
    [InlineData("MouseMove", MouseGlyphKind.Move, "Move")]
    public void ParseMouseTokensNormalizesToMouseGlyphs(string spec, MouseGlyphKind expectedKind, string expectedLabel)
    {
        IReadOnlyList<EditorInputGlyph> tokens = EditorGlyphParser.Parse(spec);
        EditorInputGlyph glyph = Assert.Single(tokens);
        Assert.Equal(GlyphKind.MouseButton, glyph.Kind);
        Assert.Equal(expectedKind, glyph.Mouse);
        Assert.Equal(expectedLabel, glyph.Label);
        Assert.False(glyph.IsUnbound);
    }

    [Fact]
    public void FormatKeyLabelHandlesLiveEditorBindsOutput()
    {
        Assert.Equal("G", EditorGlyphParser.FormatKeyLabel("[g]"));
        Assert.Equal("Tab", EditorGlyphParser.FormatKeyLabel("[tab]"));
        Assert.Equal("1", EditorGlyphParser.FormatKeyLabel("[1]"));
        Assert.Equal("--", EditorGlyphParser.FormatKeyLabel("[--]"));
        Assert.Equal("--", EditorGlyphParser.FormatKeyLabel(""));
        Assert.Equal("Esc", EditorGlyphParser.FormatKeyLabel("escape"));
        Assert.Equal("LMB", EditorGlyphParser.FormatKeyLabel("MOUSE1"));
    }

    // =========================================================================
    //  EditorCursorState
    // =========================================================================

    [Fact]
    public void CursorStateStartsInMouseLookMode()
    {
        var state = new EditorCursorState();

        Assert.False(state.CursorFree);
        Assert.False(state.HoldToFree);
        Assert.False(state.TemporaryLookHeld);
        Assert.False(state.WorkspaceForcesFreeCursor);
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);
        Assert.False(state.PanelsClickable);
        Assert.False(state.IsCursorSessionActive);
    }

    [Fact]
    public void ToggleModeFreesOnFirstTabPressAndRecapturesOnSecond()
    {
        var state = new EditorCursorState();
        int changes = 0;
        state.StateChanged += () => changes++;

        Assert.True(state.OnTabKey(pressed: true));
        Assert.True(state.CursorFree);
        Assert.True(state.PointerVisible);
        Assert.False(state.MouseLookActive);
        Assert.True(state.PanelsClickable);
        Assert.Equal(1, changes);

        // Key release in toggle mode keeps cursor free and does not re-fire
        Assert.False(state.OnTabKey(pressed: false));
        Assert.True(state.PointerVisible);
        Assert.Equal(1, changes);

        // Second press returns to mouse-look
        Assert.True(state.OnTabKey(pressed: true));
        Assert.False(state.CursorFree);
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);
        Assert.False(state.PanelsClickable);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void HoldModeFreesWhileTabHeldAndRecapturesOnRelease()
    {
        var state = new EditorCursorState { HoldToFree = true };

        Assert.True(state.OnTabKey(pressed: true));
        Assert.True(state.PointerVisible);
        Assert.True(state.PanelsClickable);

        // Repeated press while already held produces no change
        Assert.False(state.OnTabKey(pressed: true));
        Assert.True(state.PointerVisible);

        Assert.True(state.OnTabKey(pressed: false));
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);
        Assert.False(state.PanelsClickable);
    }

    [Fact]
    public void RightMouseOverEmptyViewportEntersTemporaryLookAndRestoresOnRelease()
    {
        var state = new EditorCursorState();
        state.OnTabKey(pressed: true);
        Assert.True(state.PointerVisible);

        // Press RMB over empty viewport -> temporary look
        Assert.True(state.OnRightMouse(pressed: true, pointerOverUi: false));
        Assert.True(state.TemporaryLookHeld);
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);
        Assert.False(state.PanelsClickable);
        Assert.True(state.IsCursorSessionActive);

        // Release RMB -> returns cleanly to free cursor
        Assert.True(state.OnRightMouse(pressed: false, pointerOverUi: false));
        Assert.False(state.TemporaryLookHeld);
        Assert.True(state.PointerVisible);
        Assert.True(state.PanelsClickable);
    }

    [Fact]
    public void RightMouseOverPanelDoesNotStartTemporaryLook()
    {
        var state = new EditorCursorState();
        state.OnTabKey(pressed: true);

        Assert.False(state.OnRightMouse(pressed: true, pointerOverUi: true));
        Assert.False(state.TemporaryLookHeld);
        Assert.True(state.PointerVisible);
        Assert.True(state.PanelsClickable);

        Assert.False(state.OnRightMouse(pressed: false, pointerOverUi: true));
        Assert.True(state.PointerVisible);
    }

    [Fact]
    public void RightMouseOutsideCursorModeDoesNotInterfere()
    {
        var state = new EditorCursorState();

        Assert.False(state.OnRightMouse(pressed: true, pointerOverUi: false));
        Assert.False(state.TemporaryLookHeld);
        Assert.False(state.PointerVisible);
        Assert.False(state.OnRightMouse(pressed: false, pointerOverUi: false));
    }

    [Fact]
    public void WorkspaceForcedFreeCursorSupportsTemporaryRightMouseLook()
    {
        var state = new EditorCursorState();
        state.WorkspaceForcesFreeCursor = true;

        Assert.False(state.CursorFree);
        Assert.True(state.PointerVisible);
        Assert.True(state.PanelsClickable);

        Assert.True(state.OnRightMouse(pressed: true, pointerOverUi: false));
        Assert.True(state.TemporaryLookHeld);
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);

        Assert.True(state.OnRightMouse(pressed: false, pointerOverUi: false));
        Assert.False(state.TemporaryLookHeld);
        Assert.True(state.PointerVisible);

        // Clearing WorkspaceForcesFreeCursor while CursorFree is false also clears any temporary look
        state.OnRightMouse(pressed: true, pointerOverUi: false);
        state.WorkspaceForcesFreeCursor = false;
        Assert.False(state.TemporaryLookHeld);
        Assert.False(state.PointerVisible);
        Assert.False(state.IsCursorSessionActive);
    }

    [Fact]
    public void SetCursorFreeAndEndTemporaryLookAndResetBehaveCleanly()
    {
        var state = new EditorCursorState();
        int changes = 0;
        state.StateChanged += () => changes++;

        Assert.True(state.SetCursorFree(true));
        Assert.True(state.PointerVisible);
        Assert.Equal(1, changes);

        // Setting same state is a no-op
        Assert.False(state.SetCursorFree(true));
        Assert.Equal(1, changes);

        // EndTemporaryLook restores pointer when focus is lost mid-peek
        Assert.True(state.OnRightMouse(pressed: true, pointerOverUi: false));
        Assert.False(state.PointerVisible);
        Assert.True(state.EndTemporaryLook());
        Assert.True(state.PointerVisible);
        Assert.False(state.EndTemporaryLook());

        // SetCursorFree(false) clears temporary look and recaptures
        state.OnRightMouse(pressed: true, pointerOverUi: false);
        Assert.False(state.SetCursorFree(false)); // PointerVisible was already false during temp look
        Assert.False(state.CursorFree);
        Assert.False(state.TemporaryLookHeld);
        Assert.False(state.PointerVisible);

        // Reset clears everything cleanly (leaving EDIT for PLAYTEST)
        state.SetCursorFree(true);
        state.WorkspaceForcesFreeCursor = true;
        state.OnRightMouse(pressed: true, pointerOverUi: false);
        state.Reset();

        Assert.False(state.CursorFree);
        Assert.False(state.TemporaryLookHeld);
        Assert.False(state.WorkspaceForcesFreeCursor);
        Assert.False(state.PointerVisible);
        Assert.True(state.MouseLookActive);
        Assert.False(state.IsCursorSessionActive);
    }
}
