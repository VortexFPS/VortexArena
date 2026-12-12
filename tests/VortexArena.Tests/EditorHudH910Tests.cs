using System.Numerics;
using VortexArena.Common.Physics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for backlog H9 &amp; H10 Godot-free models:
/// <see cref="EditorDragReadoutModel"/>, <see cref="EditorTypedDragInput"/>,
/// <see cref="EditorScaleAidsModel"/>, and <see cref="EditorTourModel"/>.
/// </summary>
public class EditorHudH910Tests
{
    // =========================================================================
    //  EditorDragReadoutModel — units, bounds, drag deltas, snap guides
    // =========================================================================

    [Fact]
    public void FormatDimensionHandlesGameUnitsAndMetres()
    {
        Assert.Equal("128u", EditorDragReadoutModel.FormatDimension(128f, EditorUnitMode.GameUnits));
        Assert.Equal("12.5u", EditorDragReadoutModel.FormatDimension(12.5f, EditorUnitMode.GameUnits));
        Assert.Equal("0u", EditorDragReadoutModel.FormatDimension(-0.01f, EditorUnitMode.GameUnits));
        Assert.Equal("-64u", EditorDragReadoutModel.FormatDimension(-64f, EditorUnitMode.GameUnits));
        Assert.Equal("0u", EditorDragReadoutModel.FormatDimension(float.NaN, EditorUnitMode.GameUnits));

        // 32 Quake units = 1.0 metre
        Assert.Equal("4.0m", EditorDragReadoutModel.FormatDimension(128f, EditorUnitMode.Metres));
        Assert.Equal("0.5m", EditorDragReadoutModel.FormatDimension(16f, EditorUnitMode.Metres));
        Assert.Equal("-2.0m", EditorDragReadoutModel.FormatDimension(-64f, EditorUnitMode.Metres));
        Assert.Equal("0.0m", EditorDragReadoutModel.FormatDimension(-0.01f, EditorUnitMode.Metres));
        Assert.Equal("0.0m", EditorDragReadoutModel.FormatDimension(float.PositiveInfinity, EditorUnitMode.Metres));
    }

    [Fact]
    public void FormatBoundsSummaryFormatsExtentsInBothUnitModes()
    {
        var mins = new Vector3(-64f, 0f, -32f);
        var maxs = new Vector3(64f, 64f, 160f);

        Assert.Equal("128 \u00d7 64 \u00d7 192", EditorDragReadoutModel.FormatBoundsSummary(mins, maxs, EditorUnitMode.GameUnits));
        Assert.Equal("4.0m \u00d7 2.0m \u00d7 6.0m", EditorDragReadoutModel.FormatBoundsSummary(mins, maxs, EditorUnitMode.Metres));

        // Reversed mins/maxs still produce positive extents.
        Assert.Equal("128 \u00d7 64 \u00d7 192", EditorDragReadoutModel.FormatBoundsSummary(maxs, mins, EditorUnitMode.GameUnits));
    }

    [Fact]
    public void FormatDragDeltaHandlesMoveRotateAndScale()
    {
        // Single-axis Move (game units & metres)
        Assert.Equal("+32 X", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, new Vector3(32f, 0f, 0f), 0f, Vector3.One, Vector3.UnitX, EditorUnitMode.GameUnits));
        Assert.Equal("-16 Z", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, new Vector3(0f, 0f, -16f), 0f, Vector3.One, Vector3.UnitZ, EditorUnitMode.GameUnits));
        Assert.Equal("+1.0m X", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, new Vector3(32f, 0f, 0f), 0f, Vector3.One, Vector3.UnitX, EditorUnitMode.Metres));

        // Planar / multi-axis Move
        Assert.Equal("+32 X  -16 Y", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, new Vector3(32f, -16f, 0f), 0f, Vector3.One, Vector3.Zero, EditorUnitMode.GameUnits));
        Assert.Equal("0u", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, Vector3.Zero, 0f, Vector3.One, Vector3.Zero, EditorUnitMode.GameUnits));

        // Non-cardinal sloped face normal push
        Vector3 diag = Vector3.Normalize(new Vector3(1f, 0f, 1f));
        Assert.Equal("+32u", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Move, diag * 32f, 0f, Vector3.One, diag, EditorUnitMode.GameUnits));

        // Rotate
        Assert.Equal("+45\u00b0 Z", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Rotate, Vector3.Zero, 45f, Vector3.One, Vector3.UnitZ, EditorUnitMode.GameUnits));
        Assert.Equal("-15\u00b0 X", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Rotate, Vector3.Zero, -15f, Vector3.One, Vector3.UnitX, EditorUnitMode.Metres));
        Assert.Equal("+90\u00b0", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Rotate, Vector3.Zero, 90f, Vector3.One, Vector3.Zero, EditorUnitMode.GameUnits));

        // Scale (uniform, single-axis, multi-axis)
        Assert.Equal("1.5\u00d7", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Scale, Vector3.Zero, 0f, new Vector3(1.5f, 1.5f, 1.5f), Vector3.Zero, EditorUnitMode.GameUnits));
        Assert.Equal("2\u00d7 X", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Scale, Vector3.Zero, 0f, new Vector3(2f, 1f, 1f), Vector3.UnitX, EditorUnitMode.GameUnits));
        Assert.Equal("1.5\u00d7 1\u00d7 2\u00d7", EditorDragReadoutModel.FormatDragDelta(
            ToolMode.Scale, Vector3.Zero, 0f, new Vector3(1.5f, 1f, 2f), Vector3.Zero, EditorUnitMode.GameUnits));
    }

    [Fact]
    public void FormatSnapGuideProducesReadableCallouts()
    {
        Assert.Equal(string.Empty, EditorDragReadoutModel.FormatSnapGuide(false, VmapSelectionKind.Face, 12));
        Assert.Equal("Lines up with Brush #12 face", EditorDragReadoutModel.FormatSnapGuide(true, VmapSelectionKind.Face, 12));
        Assert.Equal("Lines up with Brush #7 corner", EditorDragReadoutModel.FormatSnapGuide(true, VmapSelectionKind.Vertex, 7));
        Assert.Equal("Lines up with Brush #3 edge", EditorDragReadoutModel.FormatSnapGuide(true, VmapSelectionKind.Edge, 3));
        Assert.Equal("Lines up with Brush #9", EditorDragReadoutModel.FormatSnapGuide(true, VmapSelectionKind.Brush, 9));
        Assert.Equal("Lines up with face", EditorDragReadoutModel.FormatSnapGuide(true, VmapSelectionKind.Face, 0));
    }

    [Fact]
    public void FormatTypedEntryShowsUnitAndAxis()
    {
        Assert.Equal("= -64u X", EditorDragReadoutModel.FormatTypedEntry(ToolMode.Move, "-64", Vector3.UnitX, EditorUnitMode.GameUnits));
        Assert.Equal("= -2.0m Y", EditorDragReadoutModel.FormatTypedEntry(ToolMode.Move, "-2.0", Vector3.UnitY, EditorUnitMode.Metres));
        Assert.Equal("= 45\u00b0 Z", EditorDragReadoutModel.FormatTypedEntry(ToolMode.Rotate, "45", Vector3.UnitZ, EditorUnitMode.GameUnits));
        Assert.Equal("= 1.5\u00d7", EditorDragReadoutModel.FormatTypedEntry(ToolMode.Scale, "1.5", Vector3.UnitX, EditorUnitMode.GameUnits));
    }

    [Fact]
    public void ParseUnitAndSizeLabelCvars()
    {
        Assert.Equal(EditorUnitMode.GameUnits, EditorDragReadoutModel.ParseUnitMode("0"));
        Assert.Equal(EditorUnitMode.GameUnits, EditorDragReadoutModel.ParseUnitMode(""));
        Assert.Equal(EditorUnitMode.Metres, EditorDragReadoutModel.ParseUnitMode("1"));
        Assert.Equal(EditorUnitMode.Metres, EditorDragReadoutModel.ParseUnitMode("metres"));

        Assert.Equal(EditorSizeLabelMode.Never, EditorDragReadoutModel.ParseSizeLabelMode("0"));
        Assert.Equal(EditorSizeLabelMode.WhileDragging, EditorDragReadoutModel.ParseSizeLabelMode("1"));
        Assert.Equal(EditorSizeLabelMode.Always, EditorDragReadoutModel.ParseSizeLabelMode("2"));
        Assert.Equal(EditorSizeLabelMode.Always, EditorDragReadoutModel.ParseSizeLabelMode(null));
    }

    // =========================================================================
    //  EditorTypedDragInput — mid-drag numeric entry buffer
    // =========================================================================

    [Fact]
    public void TypedDragInputParsesPositiveNegativeAndDecimalNumbers()
    {
        var input = new EditorTypedDragInput();
        Assert.True(input.IsEmpty);
        Assert.False(input.HasInput);
        Assert.False(input.TryEvaluate(out _));

        Assert.True(input.AppendChar('6'));
        Assert.True(input.AppendChar('4'));
        Assert.Equal("64", input.Text);
        Assert.True(input.TryEvaluate(out float v1));
        Assert.Equal(64f, v1);

        // '-' toggles leading sign even after digits have been typed.
        Assert.True(input.AppendChar('-'));
        Assert.Equal("-64", input.Text);
        Assert.True(input.TryEvaluate(out float v2));
        Assert.Equal(-64f, v2);

        // Pressing '-' again clears the negative sign.
        Assert.True(input.AppendChar('-'));
        Assert.Equal("64", input.Text);
        Assert.True(input.TryEvaluate(out float v3));
        Assert.Equal(64f, v3);

        // Decimal numbers; duplicate decimal point rejected.
        input.Clear();
        Assert.True(input.AppendChar('-'));
        Assert.True(input.AppendChar('1'));
        Assert.True(input.AppendChar('.'));
        Assert.False(input.AppendChar('.'));
        Assert.True(input.AppendChar('5'));
        Assert.Equal("-1.5", input.Text);
        Assert.True(input.TryEvaluate(out float v4));
        Assert.Equal(-1.5f, v4);
    }

    [Fact]
    public void TypedDragInputBackspaceClearAndInvalidInputGuards()
    {
        var input = new EditorTypedDragInput();
        Assert.False(input.Backspace());

        // Non-numeric characters rejected.
        Assert.False(input.AppendChar('a'));
        Assert.False(input.AppendChar(' '));
        Assert.False(input.AppendChar('e'));
        Assert.True(input.IsEmpty);

        // Lone '-' or '.' or '-.' must not evaluate.
        Assert.True(input.AppendChar('-'));
        Assert.False(input.TryEvaluate(out _));
        Assert.True(input.AppendChar('.'));
        Assert.Equal("-.", input.Text);
        Assert.False(input.TryEvaluate(out _));

        // Backspace unwinds cleanly.
        Assert.True(input.Backspace());
        Assert.Equal("-", input.Text);
        Assert.True(input.Backspace());
        Assert.True(input.IsEmpty);
        Assert.False(input.Backspace());

        // Clear wipes buffer.
        Assert.True(input.AppendChar('9'));
        Assert.True(input.AppendChar('0'));
        input.Clear();
        Assert.True(input.IsEmpty);
        Assert.False(input.HasInput);
    }

    [Fact]
    public void TypedDragInputConvertsMetresOnlyForLinearMoves()
    {
        var input = new EditorTypedDragInput();
        input.AppendChar('2');

        Assert.True(input.TryEvaluateForDrag(ToolMode.Move, EditorUnitMode.GameUnits, out float moveU));
        Assert.Equal(2f, moveU);

        Assert.True(input.TryEvaluateForDrag(ToolMode.Move, EditorUnitMode.Metres, out float moveM));
        Assert.Equal(64f, moveM); // 2m * 32u/m

        // Rotate degrees and Scale multipliers stay unscaled in Metres mode.
        Assert.True(input.TryEvaluateForDrag(ToolMode.Rotate, EditorUnitMode.Metres, out float rotDeg));
        Assert.Equal(2f, rotDeg);

        Assert.True(input.TryEvaluateForDrag(ToolMode.Scale, EditorUnitMode.Metres, out float scaleFactor));
        Assert.Equal(2f, scaleFactor);
    }

    // =========================================================================
    //  EditorScaleAidsModel — physics parity & reachability height tiers
    // =========================================================================

    [Fact]
    public void ScaleAidsConstantsMatchPlayerPhysicsDefaults()
    {
        MovementParameters mp = MovementParameters.Defaults;
        Assert.Equal(mp.PlayerMins, EditorScaleAidsModel.PlayerHullMins);
        Assert.Equal(mp.PlayerMaxs, EditorScaleAidsModel.PlayerHullMaxs);
        Assert.Equal(EditorScaleAidsModel.StepHeight, mp.StepHeight);
        Assert.Equal(EditorScaleAidsModel.EyeOffsetFromOrigin, PlayerPhysics.StandViewOfs.Z);
        Assert.Equal(69f, EditorScaleAidsModel.StandingHeight);
        Assert.Equal(59f, EditorScaleAidsModel.EyeHeightFromFeet);
        Assert.Equal("Step", EditorScaleAidsModel.ReachLabel(ReachClass.Step));
        Assert.Equal("Jump", EditorScaleAidsModel.ReachLabel(ReachClass.Jump));
        Assert.Equal("Crouch-jump / Ramp", EditorScaleAidsModel.ReachLabel(ReachClass.CrouchJumpOrRamp));
        Assert.Equal("Unreachable", EditorScaleAidsModel.ReachLabel(ReachClass.Unreachable));

        EditorScaleAidsModel.ComputePlayerHullAtFloor(
            new Vector3(100f, 200f, 64f),
            out Vector3 mins,
            out Vector3 maxs,
            out float eyeZ);
        Assert.Equal(new Vector3(84f, 184f, 64f), mins);
        Assert.Equal(new Vector3(116f, 216f, 133f), maxs);
        Assert.Equal(123f, eyeZ);
    }

    [Theory]
    [InlineData(-64f, ReachClass.Step)]
    [InlineData(0f, ReachClass.Step)]
    [InlineData(16f, ReachClass.Step)]
    [InlineData(31f, ReachClass.Step)]
    [InlineData(31.5f, ReachClass.Jump)]
    [InlineData(32f, ReachClass.Jump)]
    [InlineData(42f, ReachClass.Jump)]
    [InlineData(42.5f, ReachClass.CrouchJumpOrRamp)]
    [InlineData(50f, ReachClass.CrouchJumpOrRamp)]
    [InlineData(58f, ReachClass.CrouchJumpOrRamp)]
    [InlineData(58.5f, ReachClass.Unreachable)]
    [InlineData(96f, ReachClass.Unreachable)]
    [InlineData(float.NaN, ReachClass.Unreachable)]
    [InlineData(float.PositiveInfinity, ReachClass.Unreachable)]
    public void ClassifyHeightDeltaMapsThresholdsAccurately(float dz, ReachClass expected)
    {
        Assert.Equal(expected, EditorScaleAidsModel.ClassifyHeightDelta(dz));
    }

    // =========================================================================
    //  EditorTourModel — five-card navigation, clamping, dismiss, restart
    // =========================================================================

    [Fact]
    public void TourModelStepsClampDismissAndRestartCleanly()
    {
        var tour = new EditorTourModel();
        Assert.True(tour.IsActive);
        Assert.False(tour.IsDismissed);
        Assert.Equal(5, tour.TotalSteps);
        Assert.Equal(0, tour.CurrentStep);
        Assert.True(tour.IsFirstStep);
        Assert.False(tour.IsLastStep);

        // Lower bound clamping
        Assert.False(tour.Prev());
        Assert.Equal(0, tour.CurrentStep);

        // Step through all 5 cards
        for (int expected = 1; expected < tour.TotalSteps; expected++)
        {
            Assert.True(tour.Next());
            Assert.Equal(expected, tour.CurrentStep);
            Assert.False(string.IsNullOrWhiteSpace(tour.Current.Title));
            Assert.False(string.IsNullOrWhiteSpace(tour.Current.Body));
            Assert.False(string.IsNullOrWhiteSpace(tour.Current.KeyHint));
        }

        Assert.True(tour.IsLastStep);

        // Upper bound clamping
        Assert.False(tour.Next());
        Assert.Equal(4, tour.CurrentStep);

        // Step backward
        Assert.True(tour.Prev());
        Assert.Equal(3, tour.CurrentStep);

        // Dismiss
        tour.Dismiss();
        Assert.False(tour.IsActive);
        Assert.True(tour.IsDismissed);

        // Restart resets to card 0 and reactivates
        tour.Restart();
        Assert.True(tour.IsActive);
        Assert.False(tour.IsDismissed);
        Assert.Equal(0, tour.CurrentStep);
        Assert.True(tour.IsFirstStep);
    }

    // =========================================================================
    //  EditorHudResponsiveLayout — small viewport scaling and tour placement
    // =========================================================================

    [Fact]
    public void ResponsiveScaleLeavesStandardResolutionsUntouchedAndShrinksAt960x540()
    {
        Assert.Equal(1.0f, EditorHudResponsiveLayout.FitScaleForViewport(1.0f, 1280f, 720f), precision: 4);
        Assert.Equal(1.0f, EditorHudResponsiveLayout.FitScaleForViewport(1.0f, 1920f, 1080f), precision: 4);

        float small = EditorHudResponsiveLayout.FitScaleForViewport(1.0f, 960f, 540f);
        Assert.InRange(small, EditorHudResponsiveLayout.MinScale, 0.85f);

        // Extremely small viewports still respect MinScale.
        Assert.Equal(EditorHudResponsiveLayout.MinScale, EditorHudResponsiveLayout.FitScaleForViewport(1.0f, 640f, 360f), precision: 4);
    }

    [Fact]
    public void TourPlacementLiftsAboveBlocksDockOnNarrowViewportsAndStaysInsideBounds()
    {
        float smallScale = EditorHudResponsiveLayout.FitScaleForViewport(1.0f, 960f, 540f);
        EditorTourPlacement fly = EditorHudResponsiveLayout.ComputeTourPlacement(smallScale, 960f, 540f, avoidBlocksBottomDock: false);
        EditorTourPlacement blocks = EditorHudResponsiveLayout.ComputeTourPlacement(smallScale, 960f, 540f, avoidBlocksBottomDock: true);

        Assert.True(blocks.BottomClearPx > fly.BottomClearPx, "Blocks workspace on 960x540 must lift tour above the bottom dock");
        Assert.True(blocks.WidthPx + blocks.RightMarginPx * 2 <= 960);

        // Wide 1920x1080 has room beside the centered Blocks dock, so no lift is needed.
        EditorTourPlacement wideBlocks = EditorHudResponsiveLayout.ComputeTourPlacement(1.0f, 1920f, 1080f, avoidBlocksBottomDock: true);
        EditorTourPlacement wideFly = EditorHudResponsiveLayout.ComputeTourPlacement(1.0f, 1920f, 1080f, avoidBlocksBottomDock: false);
        Assert.Equal(wideFly.BottomClearPx, wideBlocks.BottomClearPx);
    }
}
