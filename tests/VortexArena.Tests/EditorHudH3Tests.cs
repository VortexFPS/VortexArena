using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for the Godot-free H3 Tool Rail and Option Bar models:
/// <see cref="EditorToolRailModel"/> and <see cref="EditorToolOptionsModel"/>.
/// </summary>
public class EditorHudH3Tests
{
    // =========================================================================
    //  EditorToolRailModel — tool catalog metadata
    // =========================================================================

    [Fact]
    public void EveryEditorToolHasValidUniqueMetadataInRailModel()
    {
        EditorTool[] allEnumTools = Enum.GetValues<EditorTool>();
        Assert.Equal(allEnumTools.Length, EditorToolRailModel.All.Count);
        Assert.Equal(14, EditorToolRailModel.All.Count);

        var seenTools = new HashSet<EditorTool>();
        var seenIcons = new HashSet<EditorIconId>();
        var seenCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (EditorToolMeta meta in EditorToolRailModel.All)
        {
            Assert.True(seenTools.Add(meta.Tool), $"Duplicate tool {meta.Tool} in rail catalog");
            Assert.False(string.IsNullOrWhiteSpace(meta.DisplayName), $"{meta.Tool} has empty display name");
            Assert.False(string.IsNullOrWhiteSpace(meta.TechnicalName), $"{meta.Tool} has empty technical name");
            Assert.False(string.IsNullOrWhiteSpace(meta.Description), $"{meta.Tool} has empty description");
            Assert.False(string.IsNullOrWhiteSpace(meta.Command), $"{meta.Tool} has empty command");

            Assert.Equal(EditorIconCatalog.ForTool(meta.Tool), meta.Icon);
            Assert.True(seenIcons.Add(meta.Icon), $"{meta.Tool} collides on icon {meta.Icon}");

            Assert.StartsWith("editor_tool ", meta.Command, StringComparison.Ordinal);
            Assert.True(seenCommands.Add(meta.Command), $"{meta.Tool} collides on command '{meta.Command}'");
            Assert.Equal(meta, EditorToolRailModel.GetMeta(meta.Tool));
        }

        foreach (EditorTool tool in allEnumTools)
            Assert.Contains(tool, seenTools);
    }

    [Fact]
    public void PlainWordsFirstDisplayNamesMatchOverhaulVocabulary()
    {
        Assert.Equal("Look", EditorToolRailModel.GetMeta(EditorTool.None).DisplayName);
        Assert.Equal("Curve", EditorToolRailModel.GetMeta(EditorTool.Patch).DisplayName);
        Assert.Equal("Texture", EditorToolRailModel.GetMeta(EditorTool.Shader).DisplayName);
        Assert.Equal("Cut", EditorToolRailModel.GetMeta(EditorTool.Clip).DisplayName);
        Assert.Equal("Measure", EditorToolRailModel.GetMeta(EditorTool.Measure).DisplayName);
        Assert.Equal("Select", EditorToolRailModel.GetMeta(EditorTool.Select).DisplayName);
        Assert.Equal("Brush", EditorToolRailModel.GetMeta(EditorTool.Brush).DisplayName);
    }

    [Fact]
    public void PrimaryAndSecondaryPartitionPlacesFirstSixToolsAboveDivider()
    {
        EditorTool[] expectedPrimary =
        {
            EditorTool.Select,
            EditorTool.Brush,
            EditorTool.Face,
            EditorTool.Edge,
            EditorTool.Vertex,
            EditorTool.Patch,
        };

        Assert.Equal(expectedPrimary.Length, EditorToolRailModel.Primary.Count);
        Assert.Equal(8, EditorToolRailModel.Secondary.Count);

        for (int i = 0; i < expectedPrimary.Length; i++)
        {
            Assert.Equal(expectedPrimary[i], EditorToolRailModel.Primary[i].Tool);
            Assert.Equal(expectedPrimary[i], EditorToolRailModel.All[i].Tool);
            Assert.True(EditorToolRailModel.All[i].IsPrimary);
        }

        for (int i = expectedPrimary.Length; i < EditorToolRailModel.All.Count; i++)
            Assert.False(EditorToolRailModel.All[i].IsPrimary);

        Assert.Contains(EditorToolRailModel.Secondary, m => m.Tool == EditorTool.None);
        Assert.Contains(EditorToolRailModel.Secondary, m => m.Tool == EditorTool.Shader);
        Assert.Contains(EditorToolRailModel.Secondary, m => m.Tool == EditorTool.Measure);
    }

    [Fact]
    public void ToolCommandRoundTripsAndParsesPlainDisplayNames()
    {
        foreach (EditorTool tool in Enum.GetValues<EditorTool>())
        {
            string cmd = EditorToolRailModel.CommandForTool(tool);
            Assert.Equal($"editor_tool {tool}", cmd);

            Assert.True(EditorToolRailModel.TryParseToolCommand(cmd, out EditorTool fromCmd));
            Assert.Equal(tool, fromCmd);

            Assert.True(EditorToolRailModel.TryParseToolCommand(cmd.ToLowerInvariant(), out EditorTool fromLower));
            Assert.Equal(tool, fromLower);

            Assert.True(EditorToolRailModel.TryParseToolCommand(tool.ToString(), out EditorTool fromName));
            Assert.Equal(tool, fromName);

            string display = EditorToolRailModel.GetMeta(tool).DisplayName;
            Assert.True(EditorToolRailModel.TryParseToolCommand(display, out EditorTool fromDisplay));
            Assert.Equal(tool, fromDisplay);
        }

        Assert.False(EditorToolRailModel.TryParseToolCommand(null, out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("", out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("editor_tool", out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("editor_tool ", out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("editor_tool UnknownTool", out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("1", out _));
        Assert.False(EditorToolRailModel.TryParseToolCommand("editor_tool 2", out _));
    }

    [Fact]
    public void FormatRailTooltipIncludesPlainNameTechnicalAliasAndOptionalKey()
    {
        EditorToolMeta brush = EditorToolRailModel.GetMeta(EditorTool.Brush);
        string boundBrush = EditorToolRailModel.FormatRailTooltip(brush, "[2]");
        Assert.StartsWith("Brush [2] — ", boundBrush, StringComparison.Ordinal);
        Assert.Contains(brush.Description, boundBrush, StringComparison.Ordinal);

        EditorToolMeta patch = EditorToolRailModel.GetMeta(EditorTool.Patch);
        string boundCurve = EditorToolRailModel.FormatRailTooltip(patch, "[6]");
        Assert.StartsWith("Curve (Patch) [6] — ", boundCurve, StringComparison.Ordinal);

        EditorToolMeta clip = EditorToolRailModel.GetMeta(EditorTool.Clip);
        string unboundCut = EditorToolRailModel.FormatRailTooltip(clip, "[--]");
        Assert.StartsWith("Cut (Clip) — ", unboundCut, StringComparison.Ordinal);
        Assert.DoesNotContain("[--]", unboundCut, StringComparison.Ordinal);
    }

    // =========================================================================
    //  EditorToolRailModel — mode segments
    // =========================================================================

    [Fact]
    public void ModeSegmentsMatchEditorToolsModesForEveryTool()
    {
        Assert.Empty(EditorToolRailModel.BuildModeSegments(EditorTool.None));

        foreach (EditorTool tool in EditorTools.All)
        {
            IReadOnlyList<ToolMode> expectedModes = EditorTools.ModesFor(tool);
            IReadOnlyList<EditorToolModeSegment> segments = EditorToolRailModel.BuildModeSegments(tool);

            Assert.Equal(expectedModes.Count, segments.Count);
            if (tool == EditorTool.None)
            {
                Assert.Empty(segments);
                continue;
            }

            Assert.NotEmpty(segments);
            for (int i = 0; i < expectedModes.Count; i++)
            {
                ToolMode mode = expectedModes[i];
                EditorToolModeSegment seg = segments[i];

                Assert.Equal(mode, seg.Mode);
                Assert.Equal(mode.ToString(), seg.Id);
                Assert.False(string.IsNullOrWhiteSpace(seg.Label));
                Assert.Equal(EditorTools.Label(mode), seg.FullLabel);
                Assert.Equal(EditorIconCatalog.ForMode(mode), seg.Icon);
                Assert.Equal($"editor_mode {mode}", seg.Command);
                Assert.Contains(seg.Command, seg.Tooltip, StringComparison.Ordinal);

                Assert.True(EditorToolRailModel.TryParseModeCommand(seg.Command, out ToolMode parsed));
                Assert.Equal(mode, parsed);
                Assert.True(EditorToolRailModel.TryParseModeCommand(seg.Id, out ToolMode parsedId));
                Assert.Equal(mode, parsedId);
            }
        }

        Assert.False(EditorToolRailModel.TryParseModeCommand(null, out _));
        Assert.False(EditorToolRailModel.TryParseModeCommand("editor_mode", out _));
        Assert.False(EditorToolRailModel.TryParseModeCommand("99", out _));
    }

    // =========================================================================
    //  EditorToolOptionsModel — contextual Option Bar definitions
    // =========================================================================

    [Theory]
    [InlineData(EditorTool.Select)]
    [InlineData(EditorTool.Brush)]
    [InlineData(EditorTool.Face)]
    [InlineData(EditorTool.Edge)]
    [InlineData(EditorTool.Vertex)]
    [InlineData(EditorTool.Patch)]
    public void SpatialGeometryToolsExposeGridStepSnapAndTextureLock(EditorTool tool)
    {
        IReadOnlyList<EditorToolOptionDescriptor> opts = EditorToolOptionsModel.OptionsFor(tool);
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.GridSnap && o.CvarName == "cl_editor_grid_snap");
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.AlignStep && o.CvarName == "cl_editor_grid_snap_size");
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.GeometrySnap && o.CvarName == "cl_editor_snap");
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.TextureLock && o.CvarName == "cl_editor_texture_lock");
    }

    [Fact]
    public void PaintToolExposesChannelRadiusStrengthAndHardness()
    {
        IReadOnlyList<EditorToolOptionDescriptor> opts = EditorToolOptionsModel.OptionsFor(EditorTool.Paint);

        EditorToolOptionDescriptor ch = Assert.Single(opts, o => o.Id == EditorToolOptionId.PaintChannel);
        Assert.Equal(EditorToolOptionKind.Choice, ch.Kind);
        Assert.Equal(new[] { "0", "1", "2", "3" }, ch.Choices);
        Assert.Equal("editor_paint channel 2", EditorToolOptionsModel.BuildChoiceCommand(ch, 2));
        Assert.Null(EditorToolOptionsModel.BuildChoiceCommand(ch, -1));
        Assert.Null(EditorToolOptionsModel.BuildChoiceCommand(ch, 4));

        Assert.Contains(opts, o => o.Id == EditorToolOptionId.PaintRadius && o.CvarName == "cl_editor_paint_radius");
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.PaintStrength && o.CvarName == "cl_editor_paint_strength");
        Assert.Contains(opts, o => o.Id == EditorToolOptionId.PaintHardness && o.CvarName == "cl_editor_paint_hardness");
    }

    [Fact]
    public void SpecializedToolsExposeExpectedContextualControls()
    {
        IReadOnlyList<EditorToolOptionDescriptor> shaderOpts = EditorToolOptionsModel.OptionsFor(EditorTool.Shader);
        Assert.Contains(shaderOpts, o => o.Id == EditorToolOptionId.TextureLock);

        IReadOnlyList<EditorToolOptionDescriptor> lightOpts = EditorToolOptionsModel.OptionsFor(EditorTool.Light);
        Assert.Contains(lightOpts, o => o.Id == EditorToolOptionId.LightingPreview && o.CvarName == "cl_editor_lighting");

        IReadOnlyList<EditorToolOptionDescriptor> clipOpts = EditorToolOptionsModel.OptionsFor(EditorTool.Clip);
        Assert.Contains(clipOpts, o => o.Id == EditorToolOptionId.ClipApply && o.Command == "editor_clip apply");
        Assert.Contains(clipOpts, o => o.Id == EditorToolOptionId.ClipClear && o.Command == "editor_clip cancel");

        IReadOnlyList<EditorToolOptionDescriptor> waypointOpts = EditorToolOptionsModel.OptionsFor(EditorTool.Waypoint);
        Assert.Contains(waypointOpts, o => o.Id == EditorToolOptionId.WaypointShowLinks && o.CvarName == "cl_editor_waypoint_links");

        IReadOnlyList<EditorToolOptionDescriptor> measureOpts = EditorToolOptionsModel.OptionsFor(EditorTool.Measure);
        Assert.Contains(measureOpts, o => o.Id == EditorToolOptionId.MeasureClear && o.Command == "editor_measure clear");
    }

    [Fact]
    public void EveryOptionDescriptorHasValidLabelTooltipAndExecutableBacking()
    {
        foreach (EditorTool tool in Enum.GetValues<EditorTool>())
        {
            IReadOnlyList<EditorToolOptionDescriptor> opts = EditorToolOptionsModel.OptionsFor(tool);
            Assert.NotEmpty(opts);

            foreach (EditorToolOptionDescriptor opt in opts)
            {
                Assert.False(string.IsNullOrWhiteSpace(opt.Label), $"{tool}/{opt.Id} has empty label");
                Assert.False(string.IsNullOrWhiteSpace(opt.Tooltip), $"{tool}/{opt.Id} has empty tooltip");

                switch (opt.Kind)
                {
                    case EditorToolOptionKind.Toggle:
                        Assert.False(string.IsNullOrWhiteSpace(opt.CvarName));
                        Assert.False(string.IsNullOrWhiteSpace(opt.Command));
                        break;

                    case EditorToolOptionKind.Action:
                        Assert.False(string.IsNullOrWhiteSpace(opt.Command));
                        break;

                    case EditorToolOptionKind.Stepper:
                        Assert.NotNull(EditorToolOptionsModel.BuildStepCommand(opt, opt.DefaultValue, -1));
                        Assert.NotNull(EditorToolOptionsModel.BuildStepCommand(opt, opt.DefaultValue, +1));
                        break;

                    case EditorToolOptionKind.Choice:
                        Assert.NotNull(opt.Choices);
                        Assert.NotEmpty(opt.Choices);
                        Assert.NotNull(EditorToolOptionsModel.BuildChoiceCommand(opt, 0));
                        break;
                }
            }
        }
    }

    [Fact]
    public void StepperHelpersClampAndFormatValuesCleanly()
    {
        Assert.Equal("16u", EditorToolOptionsModel.FormatValue(EditorToolOptionsModel.AlignStepOption, 16f));
        Assert.Equal("editor_grid_snap_size -", EditorToolOptionsModel.BuildStepCommand(EditorToolOptionsModel.AlignStepOption, 16f, -1));
        Assert.Equal("editor_grid_snap_size +", EditorToolOptionsModel.BuildStepCommand(EditorToolOptionsModel.AlignStepOption, 16f, +1));

        Assert.Equal("0.15", EditorToolOptionsModel.FormatValue(EditorToolOptionsModel.PaintRadiusOption, 0.15f));
        Assert.Equal("editor_paint radius 0.2", EditorToolOptionsModel.BuildStepCommand(EditorToolOptionsModel.PaintRadiusOption, 0.15f, +1));
        Assert.Equal("editor_paint radius 0.05", EditorToolOptionsModel.BuildStepCommand(EditorToolOptionsModel.PaintRadiusOption, 0.05f, -1));

        Assert.Equal(1.0f, EditorToolOptionsModel.StepValue(EditorToolOptionsModel.PaintStrengthOption, 0.95f, +1));
        Assert.Equal(0.05f, EditorToolOptionsModel.StepValue(EditorToolOptionsModel.PaintStrengthOption, 0.05f, -1));

        Assert.Equal("Keep: Back", EditorToolOptionsModel.FormatClipKeepLabel(ClipKeep.Back));
        Assert.Equal("Keep: Front", EditorToolOptionsModel.FormatClipKeepLabel(ClipKeep.Front));
        Assert.Equal("Keep: Both", EditorToolOptionsModel.FormatClipKeepLabel(ClipKeep.Both));
    }
}
