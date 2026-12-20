using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog H5 Godot-free models:
/// <see cref="EditorCrosshairFormatter"/>, <see cref="EditorCrosshairData"/>, and <see cref="EditorHintTracker"/>.
/// </summary>
public class EditorHudH5Tests
{
    // =========================================================================
    //  EditorCrosshairFormatter — visibility & hiding
    // =========================================================================

    [Fact]
    public void ToolNoneIdleHidesCleanly()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.None,
            Mode = ToolMode.None,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Brush,
            HoverSubject = "Brush #1",
            HoverDistance = 128f,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.False(data.Visible);
        Assert.False(data.HasRefusal);
        Assert.Empty(data.Actions);
        Assert.True(data.ContentEquals(EditorCrosshairData.Hidden));
    }

    [Fact]
    public void ToolNoneStillShowsExplicitRefusal()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.None,
            Mode = ToolMode.None,
            Refusal = "Map is read-only",
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.HasRefusal);
        Assert.Equal("Map is read-only", data.Refusal);
        Assert.Equal(EditorCrosshairTone.Bad, data.Tone);
    }

    [Fact]
    public void CursorFreeIdleHidesCrosshairReadout()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Brush,
            HoverSubject = "Brush #10",
            HoverDistance = 96f,
            CursorFree = true,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.False(data.Visible);
    }

    // =========================================================================
    //  EditorCrosshairFormatter — idle, hover, multi-select, handles
    // =========================================================================

    [Fact]
    public void IdleWithoutHoverShowsToolAndMode()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.Equal("Brush > Move", data.Title);
        Assert.Equal(EditorCrosshairTone.Neutral, data.Tone);
        Assert.False(data.PlaceAboveCenter);
        Assert.Equal(2, data.Actions.Count);
        Assert.Equal(new EditorCrosshairAction("LMB", "Select"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Menu"), data.Actions[1]);
    }

    [Fact]
    public void HoverFaceFormatsSubjectDistanceAndSelectActions()
    {
        string subject = EditorCrosshairFormatter.FormatSelectionSubject(VmapSelection.OfFace(412, 2));
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Face,
            Mode = ToolMode.Move,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Face,
            HoverSubject = subject,
            HoverDistance = 192.4f,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.Equal("Brush #412 \u00b7 Face 2 (192u)", data.Title);
        Assert.Equal(EditorCrosshairTone.Info, data.Tone);
        Assert.False(data.IsDragReadout);
        Assert.Equal(3, data.Actions.Count);
        Assert.Equal(new EditorCrosshairAction("LMB", "Select"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("Shift+LMB", "Add"), data.Actions[1]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Menu"), data.Actions[2]);
    }

    [Fact]
    public void MultiSelectWithHoverShowsSelectionSummaryAndDragHint()
    {
        VmapSelection[] sel =
        {
            VmapSelection.OfBrush(10),
            VmapSelection.OfBrush(11),
            VmapSelection.OfBrush(12),
        };
        string summary = EditorCrosshairFormatter.FormatSelectionSummary(sel);
        Assert.Equal("3 brushes", summary);

        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Brush,
            HoverSubject = "Brush #14",
            HoverDistance = 256f,
            SelectionCount = sel.Length,
            SelectionSubject = summary,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.Equal("Brush #14 (256u)", data.Title);
        Assert.Equal("Selected: 3 brushes", data.Subtitle);
        Assert.Equal(EditorCrosshairTone.Info, data.Tone);
        Assert.Equal(new EditorCrosshairAction("LMB", "Select / drag"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("Shift+LMB", "Add"), data.Actions[1]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Menu"), data.Actions[2]);
    }

    [Fact]
    public void FormatSelectionSummaryHandlesMixedAndEntityKinds()
    {
        VmapSelection[] mixed = { VmapSelection.OfBrush(1), VmapSelection.OfPatch(2) };
        Assert.Equal("2 items", EditorCrosshairFormatter.FormatSelectionSummary(mixed));

        VmapSelection[] patches = { VmapSelection.OfPatch(1), VmapSelection.OfPatch(2) };
        Assert.Equal("2 patches", EditorCrosshairFormatter.FormatSelectionSummary(patches));

        VmapSelection[] singleEntity = { VmapSelection.OfEntity(9) };
        Assert.Equal(
            "info_player_deathmatch",
            EditorCrosshairFormatter.FormatSelectionSummary(singleEntity, _ => "info_player_deathmatch"));
    }

    [Fact]
    public void HoverHandleUsesAccentToneAndDragVerb()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
            HasHoverHandle = true,
            HoverHandleKind = HandleKind.MoveAxis,
            HoverHandleAxis = Vector3.UnitX,
            SelectionCount = 1,
            SelectionSubject = "Brush #412",
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.Equal("Move X \u00b7 Brush #412", data.Title);
        Assert.Equal(EditorCrosshairTone.Accent, data.Tone);
        Assert.Equal(new EditorCrosshairAction("LMB", "Drag X"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Menu"), data.Actions[1]);
    }

    // =========================================================================
    //  EditorCrosshairFormatter — dragging (move, rotate, scale)
    // =========================================================================

    [Fact]
    public void DraggingMoveSingleAxisWithSnapShowsLiveGreenReadout()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
            IsDragging = true,
            DragDelta = new Vector3(32f, 0f, 0f),
            DragAxis = Vector3.UnitX,
            DragSnapped = true,
            DragSnapKind = VmapSelectionKind.Face,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.IsDragReadout);
        Assert.Equal(EditorCrosshairTone.Good, data.Tone);
        Assert.Equal("Move +32 X \u00b7 snap\u2192face", data.Title);
        Assert.Equal(3, data.Actions.Count);
        Assert.Equal(new EditorCrosshairAction("Release", "Commit"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Cancel"), data.Actions[1]);
        Assert.Equal(new EditorCrosshairAction("Ctrl", "Free drag"), data.Actions[2]);
    }

    [Fact]
    public void DraggingMoveMultiAxisShowsVectorAndDistance()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Move,
            IsDragging = true,
            DragDelta = new Vector3(30f, -40f, 0f),
            DragAxis = Vector3.Zero,
            SnapInverted = true,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.IsDragReadout);
        Assert.Equal(EditorCrosshairTone.Good, data.Tone);
        Assert.Equal("Move (30, -40, 0) \u00b7 50u", data.Title);
        Assert.Equal("Snap inverted", data.Subtitle);
        Assert.Equal(new EditorCrosshairAction("Ctrl", "Grid snap"), data.Actions[2]);
    }

    [Fact]
    public void DraggingRotateFormatsSignedDegreesAndAxis()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Rotate,
            IsDragging = true,
            DragAngle = -45f,
            DragAxis = Vector3.UnitZ,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.IsDragReadout);
        Assert.Equal(EditorCrosshairTone.Good, data.Tone);
        Assert.Equal("Rotate -45\u00b0 Z", data.Title);
    }

    [Fact]
    public void DraggingScaleFormatsUniformAndAxisScale()
    {
        var uniform = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Scale,
            IsDragging = true,
            DragScale = new Vector3(1.5f, 1.5f, 1.5f),
            DragAxis = Vector3.Zero,
        };
        EditorCrosshairData uniformData = EditorCrosshairFormatter.Format(in uniform);
        Assert.Equal("Scale 1.5x", uniformData.Title);
        Assert.Equal(EditorCrosshairTone.Good, uniformData.Tone);

        var axial = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Scale,
            IsDragging = true,
            DragScale = new Vector3(1f, 2f, 1f),
            DragAxis = Vector3.UnitY,
        };
        EditorCrosshairData axialData = EditorCrosshairFormatter.Format(in axial);
        Assert.Equal("Scale 2x Y", axialData.Title);

        var nonUniform = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Scale,
            IsDragging = true,
            DragScale = new Vector3(1.5f, 2f, 0.5f),
            DragAxis = Vector3.Zero,
        };
        EditorCrosshairData nonUniformData = EditorCrosshairFormatter.Format(in nonUniform);
        Assert.Equal("Scale (1.5, 2, 0.5)", nonUniformData.Title);
    }

    // =========================================================================
    //  EditorCrosshairFormatter — tool-specific actions & refusals
    // =========================================================================

    [Fact]
    public void PaintOnPatchProducesBadRefusal()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Paint,
            Mode = ToolMode.PaintWeight,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Patch,
            HoverSubject = "Patch #7",
            HoverDistance = 120f,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.HasRefusal);
        Assert.Equal("Patches have no blend map", data.Refusal);
        Assert.Equal("Patches have no blend map", data.Title);
        Assert.Equal("Patch #7 (120u)", data.Subtitle);
        Assert.Equal(EditorCrosshairTone.Bad, data.Tone);
    }

    [Fact]
    public void PaintOnFaceShowsPaintActionWithoutRefusal()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Paint,
            Mode = ToolMode.PaintWeight,
            PaintChannel = 1,
            HoverHit = true,
            HoverKind = VmapSelectionKind.Face,
            HoverSubject = "Brush #412 \u00b7 Face 2",
            HoverDistance = 96f,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.False(data.HasRefusal);
        Assert.Equal(EditorCrosshairTone.Info, data.Tone);
        Assert.Contains("Paint ch1", data.Title);
        Assert.Equal(new EditorCrosshairAction("LMB", "Paint"), data.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("RMB", "Menu"), data.Actions[1]);
    }

    [Fact]
    public void PasteWithEmptyClipboardProducesBadRefusal()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Paste,
            ClipboardEmpty = true,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.HasRefusal);
        Assert.Equal("Clipboard is empty", data.Refusal);
        Assert.Equal(EditorCrosshairTone.Bad, data.Tone);
    }

    [Fact]
    public void PasteWithClipboardShowsPlaceAction()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Brush,
            Mode = ToolMode.Paste,
            ClipboardEmpty = false,
            ClipboardSummary = "2 brushes",
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.False(data.HasRefusal);
        Assert.Equal(EditorCrosshairTone.Accent, data.Tone);
        Assert.Equal("Paste \u00b7 2 brushes", data.Title);
        Assert.Equal(new EditorCrosshairAction("LMB", "Place"), data.Actions[0]);
    }

    [Fact]
    public void ClipToolAdaptsActionsAsPointsArePlaced()
    {
        var placing = new EditorCrosshairInput
        {
            Tool = EditorTool.Clip,
            Mode = ToolMode.TwoPoint,
            SelectionCount = 1,
            SelectionSubject = "Brush #5",
            ClipPointCount = 1,
            ClipPointsNeeded = 2,
            ClipKeep = ClipKeep.Back,
        };
        EditorCrosshairData placingData = EditorCrosshairFormatter.Format(in placing);
        Assert.Equal(new EditorCrosshairAction("LMB", "Place cut point"), placingData.Actions[0]);
        Assert.Equal(new EditorCrosshairAction("Esc", "Clear"), placingData.Actions[1]);

        var ready = placing with { ClipPointCount = 2 };
        EditorCrosshairData readyData = EditorCrosshairFormatter.Format(in ready);
        Assert.Contains(readyData.Actions, a => a == new EditorCrosshairAction("Enter", "Cut"));
        Assert.Contains(readyData.Actions, a => a == new EditorCrosshairAction("LMB", "Place cut point"));
    }

    [Fact]
    public void WaypointToolPlacesReadoutAboveCenter()
    {
        var input = new EditorCrosshairInput
        {
            Tool = EditorTool.Waypoint,
            Mode = ToolMode.Place,
        };

        EditorCrosshairData data = EditorCrosshairFormatter.Format(in input);

        Assert.True(data.Visible);
        Assert.True(data.PlaceAboveCenter);
        Assert.Equal(new EditorCrosshairAction("LMB", "Place"), data.Actions[0]);
    }

    [Fact]
    public void CrosshairDataContentEqualsComparesActionsByValue()
    {
        var a = new EditorCrosshairData(
            true,
            "Brush #1",
            "",
            EditorCrosshairTone.Info,
            "",
            new[] { new EditorCrosshairAction("LMB", "Select"), new EditorCrosshairAction("RMB", "Menu") },
            false,
            false);
        var b = new EditorCrosshairData(
            true,
            "Brush #1",
            "",
            EditorCrosshairTone.Info,
            "",
            new[] { new EditorCrosshairAction("LMB", "Select"), new EditorCrosshairAction("RMB", "Menu") },
            false,
            false);
        var c = b with { Actions = new[] { new EditorCrosshairAction("LMB", "Paint") } };

        Assert.True(a.ContentEquals(in b));
        Assert.False(a.ContentEquals(in c));
    }

    // =========================================================================
    //  EditorHintTracker — states, modes, usage, fade, reset, serialization
    // =========================================================================

    [Fact]
    public void EveryHintStateProvidesFourToSevenUniqueDefinitions()
    {
        foreach (EditorHintState state in Enum.GetValues<EditorHintState>())
        {
            IReadOnlyList<EditorHintDefinition> defs = EditorHintTracker.HintsFor(state);
            Assert.InRange(defs.Count, 4, 7);

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (EditorHintDefinition def in defs)
            {
                Assert.False(string.IsNullOrWhiteSpace(def.Id), $"{state} contains blank hint id");
                Assert.False(string.IsNullOrWhiteSpace(def.InputSpec), $"{state}/{def.Id} missing InputSpec");
                Assert.False(string.IsNullOrWhiteSpace(def.Label), $"{state}/{def.Id} missing Label");
                Assert.True(ids.Add(def.Id), $"{state} contains duplicate hint id '{def.Id}'");
            }
        }
    }

    [Fact]
    public void ResolveStatePrioritizesDraggingCursorPaintClipHandleIdle()
    {
        Assert.Equal(
            EditorHintState.Dragging,
            EditorHintTracker.ResolveState(EditorTool.Paint, ToolMode.PaintWeight, isDragging: true, cursorFree: true, hoveringHandle: true, isPainting: true, selectionCount: 2));

        Assert.Equal(
            EditorHintState.CursorFree,
            EditorHintTracker.ResolveState(EditorTool.Paint, ToolMode.PaintWeight, isDragging: false, cursorFree: true, hoveringHandle: true, isPainting: false, selectionCount: 2));

        Assert.Equal(
            EditorHintState.PaintActive,
            EditorHintTracker.ResolveState(EditorTool.Paint, ToolMode.PaintWeight, isDragging: false, cursorFree: false, hoveringHandle: false, isPainting: false, selectionCount: 0));

        Assert.Equal(
            EditorHintState.ClipPlacing,
            EditorHintTracker.ResolveState(EditorTool.Clip, ToolMode.TwoPoint, isDragging: false, cursorFree: false, hoveringHandle: false, isPainting: false, selectionCount: 1));

        Assert.Equal(
            EditorHintState.HoveringHandle,
            EditorHintTracker.ResolveState(EditorTool.Brush, ToolMode.Move, isDragging: false, cursorFree: false, hoveringHandle: true, isPainting: false, selectionCount: 1));

        Assert.Equal(
            EditorHintState.Idle,
            EditorHintTracker.ResolveState(EditorTool.Brush, ToolMode.Move, isDragging: false, cursorFree: false, hoveringHandle: false, isPainting: false, selectionCount: 0));
    }

    [Fact]
    public void DisplayModesAlwaysUntilLearnedAndNeverFilterCorrectly()
    {
        var tracker = new EditorHintTracker();
        Assert.Equal(EditorHintsDisplayMode.UntilLearned, tracker.DisplayMode);

        // Learn "select" completely (3 uses)
        tracker.RecordUse("select");
        tracker.RecordUse("select");
        tracker.RecordUse("select");
        Assert.True(tracker.IsLearned("select"));

        // UntilLearned hides learned hints
        IReadOnlyList<EditorVisibleHint> untilLearned = tracker.GetVisibleHints(EditorHintState.Idle);
        Assert.DoesNotContain(untilLearned, h => h.Id == "select");
        Assert.Contains(untilLearned, h => h.Id == "context_menu" && MathF.Abs(h.Alpha - 1f) < 1e-4f);

        // Always shows every hint at full alpha even when learned
        tracker.DisplayMode = EditorHintsDisplayMode.Always;
        IReadOnlyList<EditorVisibleHint> always = tracker.GetVisibleHints(EditorHintState.Idle);
        Assert.Equal(EditorHintTracker.HintsFor(EditorHintState.Idle).Count, always.Count);
        Assert.All(always, h => Assert.Equal(1f, h.Alpha, precision: 4));

        // Never returns empty
        tracker.DisplayMode = EditorHintsDisplayMode.Never;
        Assert.Empty(tracker.GetVisibleHints(EditorHintState.Idle));
        Assert.Equal(0f, tracker.GetAlpha("context_menu"));
    }

    [Fact]
    public void UntilLearnedComputesFadeAlphaAcrossThresholdAndStopsDirtyingOnceLearned()
    {
        var tracker = new EditorHintTracker(learnedThreshold: 3);

        // 0 uses -> 1.0
        Assert.Equal(0, tracker.GetUseCount("context_menu"));
        Assert.False(tracker.IsLearned("context_menu"));
        Assert.Equal(1.0f, tracker.GetAlpha("context_menu"), precision: 4);

        // 1 use -> strictly between 1.0 and 0.55 (0.775)
        Assert.Equal(1, tracker.RecordUse("context_menu"));
        Assert.True(tracker.PersistenceDirty);
        Assert.False(tracker.IsLearned("context_menu"));
        float alphaAfter1 = tracker.GetAlpha("context_menu");
        Assert.InRange(alphaAfter1, 0.56f, 0.99f);

        // 2 uses -> 0.55
        Assert.Equal(2, tracker.RecordUse("context_menu"));
        Assert.False(tracker.IsLearned("context_menu"));
        Assert.Equal(EditorHintTracker.NearLearnedAlpha, tracker.GetAlpha("context_menu"), precision: 4);

        // 3 uses -> learned, alpha 0.0, filtered out
        Assert.Equal(3, tracker.RecordUse("context_menu"));
        Assert.True(tracker.IsLearned("context_menu"));
        Assert.Equal(0f, tracker.GetAlpha("context_menu"), precision: 4);
        Assert.DoesNotContain(tracker.GetVisibleHints(EditorHintState.Idle), h => h.Id == "context_menu");

        // Subsequent uses after learned do not re-dirty persistence or revision
        tracker.ClearPersistenceDirty();
        int revBefore = tracker.Revision;
        Assert.Equal(4, tracker.RecordUse("context_menu"));
        Assert.False(tracker.PersistenceDirty);
        Assert.Equal(revBefore, tracker.Revision);
    }

    [Fact]
    public void ResetLearnedRestoresAllHintsToFullAlpha()
    {
        var tracker = new EditorHintTracker();
        for (int i = 0; i < 3; i++)
            tracker.RecordUse("select");
        tracker.RecordUse("context_menu");
        tracker.ClearPersistenceDirty();

        tracker.ResetLearned();

        Assert.True(tracker.PersistenceDirty);
        Assert.Equal(0, tracker.GetUseCount("select"));
        Assert.Equal(0, tracker.GetUseCount("context_menu"));
        Assert.False(tracker.IsLearned("select"));
        Assert.Equal(1f, tracker.GetAlpha("select"), precision: 4);
        Assert.Equal(string.Empty, tracker.Serialize());
        Assert.Equal(
            EditorHintTracker.HintsFor(EditorHintState.Idle).Count,
            tracker.GetVisibleHints(EditorHintState.Idle).Count);
    }

    [Fact]
    public void SerializeAndDeserializeRoundTripIsDeterministicAndTolerant()
    {
        var original = new EditorHintTracker();
        original.RecordUse("select");
        original.RecordUse("select");
        original.RecordUse("select");
        original.RecordUse("clip_point");
        original.RecordUse("context_menu");
        original.RecordUse("context_menu");

        string serialized = original.Serialize();
        Assert.Equal("clip_point:1,context_menu:2,select:3", serialized);
        Assert.DoesNotContain(";", serialized);
        Assert.DoesNotContain(" ", serialized);

        var restored = new EditorHintTracker();
        restored.Deserialize(serialized);

        Assert.Equal(1, restored.GetUseCount("clip_point"));
        Assert.Equal(2, restored.GetUseCount("context_menu"));
        Assert.Equal(3, restored.GetUseCount("select"));
        Assert.True(restored.IsLearned("select"));
        Assert.False(restored.IsLearned("context_menu"));
        Assert.Equal(EditorHintTracker.NearLearnedAlpha, restored.GetAlpha("context_menu"), precision: 4);
        Assert.Equal(serialized, restored.Serialize());
        Assert.False(restored.PersistenceDirty);

        // Tolerates malformed tokens, whitespace, zero/negative values, and '=' separator
        restored.Deserialize(" bad , foo:0 , bar:-2 , select=3 , , nope:abc , undo:2 ");
        Assert.Equal(3, restored.GetUseCount("select"));
        Assert.Equal(2, restored.GetUseCount("undo"));
        Assert.Equal(0, restored.GetUseCount("foo"));
        Assert.Equal(0, restored.GetUseCount("bar"));
        Assert.Equal(0, restored.GetUseCount("nope"));
    }

    [Theory]
    [InlineData("0", EditorHintsDisplayMode.Always)]
    [InlineData("1", EditorHintsDisplayMode.UntilLearned)]
    [InlineData("2", EditorHintsDisplayMode.Never)]
    [InlineData("always", EditorHintsDisplayMode.Always)]
    [InlineData("never", EditorHintsDisplayMode.Never)]
    [InlineData("off", EditorHintsDisplayMode.Never)]
    [InlineData("", EditorHintsDisplayMode.UntilLearned)]
    [InlineData(null, EditorHintsDisplayMode.UntilLearned)]
    [InlineData("99", EditorHintsDisplayMode.UntilLearned)]
    public void ParseDisplayModeHandlesNumericAndNamedValues(string? raw, EditorHintsDisplayMode expected)
        => Assert.Equal(expected, EditorHintTracker.ParseDisplayMode(raw));
}
