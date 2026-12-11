using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for Map Editor Settings (backlog S1–S4):
/// <list type="bullet">
///   <item>S2 enforcement gate verifying every <c>cl_editor_*</c> cvar in <c>game/</c> and <c>src/</c>
///         is registered in <see cref="EditorCvarRegistry"/> with non-empty label, help, and page.</item>
///   <item>Registry search, page grouping, validation, and uniqueness invariants.</item>
///   <item>S3 key layout presets (<c>Vortex</c>, <c>NetRadiantClassic</c>, <c>BlockBuilder</c>),
///         per-workspace bind layers, conflict detection, and non-silent conflict resolution.</item>
///   <item>S4 deterministic JSON setup export/import round-trip and strict malformed-input rejection.</item>
/// </list>
/// </summary>
public class EditorSettingsTests
{
    private static readonly Regex ClEditorCvarRegex = new(
        "\"(cl_editor_[a-z0-9_]+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // =========================================================================
    //  S2 Enforcement Gate: 100% coverage of every cl_editor_* cvar in repo
    // =========================================================================

    [Fact]
    public void EveryClEditorCvarInRepo_IsRegisteredInEditorCvarRegistry()
    {
        string repoRoot = TestPaths.RepoRoot;
        Assert.True(
            File.Exists(Path.Combine(repoRoot, "VortexArena.csproj")),
            $"Could not locate repository root at '{repoRoot}'.");

        var discovered = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (string subDir in new[] { "game", "src" })
        {
            string root = Path.Combine(repoRoot, subDir);
            Assert.True(Directory.Exists(root), $"Expected source directory '{root}'.");

            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                // Ignore generated build artifacts if any live beneath src/
                string normalized = file.Replace('\\', '/');
                if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = File.ReadAllText(file);
                foreach (Match match in ClEditorCvarRegex.Matches(text))
                {
                    string cvar = match.Groups[1].Value;
                    if (!discovered.TryGetValue(cvar, out List<string>? files))
                    {
                        files = new List<string>(2);
                        discovered[cvar] = files;
                    }
                    string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                    if (!files.Contains(rel, StringComparer.Ordinal))
                        files.Add(rel);
                }
            }
        }

        // Sanity: we expect at least the 72 pre-existing + 16 new cvars discovered across game/ and src/.
        Assert.True(discovered.Count >= 80, $"Expected at least 80 cl_editor_* cvars in repo, found {discovered.Count}.");

        var missing = new List<string>();
        var incomplete = new List<string>();

        foreach ((string cvar, List<string> files) in discovered)
        {
            if (!EditorCvarRegistry.TryGet(cvar, out EditorCvarSpec spec))
            {
                missing.Add($"{cvar} (referenced in {string.Join(", ", files)})");
                continue;
            }

            if (string.IsNullOrWhiteSpace(spec.Label) || string.IsNullOrWhiteSpace(spec.Help))
                incomplete.Add($"{cvar} (missing Label or Help)");
        }

        Assert.True(
            missing.Count == 0,
            "Unregistered cl_editor_* cvars found (every editor cvar must be added to EditorCvarRegistry):\n  - "
            + string.Join("\n  - ", missing));

        Assert.True(
            incomplete.Count == 0,
            "Editor cvars with blank Label or Help:\n  - " + string.Join("\n  - ", incomplete));
    }

    // =========================================================================
    //  S2 Registry invariants, page grouping & search
    // =========================================================================

    [Fact]
    public void RegistryHasNoDuplicateNamesAndEverySpecIsSelfConsistent()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (EditorCvarSpec spec in EditorCvarRegistry.All)
        {
            Assert.True(seen.Add(spec.Name), $"Duplicate cvar name in EditorCvarRegistry: '{spec.Name}'.");
            Assert.StartsWith("cl_editor_", spec.Name, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(spec.Label), $"Blank label for '{spec.Name}'.");
            Assert.False(string.IsNullOrWhiteSpace(spec.Help), $"Blank help for '{spec.Name}'.");
            Assert.True(Enum.IsDefined(spec.Page), $"Invalid page on '{spec.Name}'.");
            Assert.True(
                spec.TryValidateValue(spec.DefaultValue, out string? err),
                $"Default value '{spec.DefaultValue}' for '{spec.Name}' failed validation: {err}");

            if (spec.ControlKind is EditorCvarControlKind.Slider or EditorCvarControlKind.IntStepper)
            {
                Assert.True(spec.Max > spec.Min, $"Numeric spec '{spec.Name}' must have Max > Min.");
                Assert.True(spec.Step > 0f, $"Numeric spec '{spec.Name}' must have Step > 0.");
            }

            if (spec.ControlKind == EditorCvarControlKind.Choice)
            {
                Assert.NotNull(spec.Choices);
                Assert.True(spec.Choices!.Count >= 2, $"Choice spec '{spec.Name}' must offer at least 2 choices.");
                foreach (EditorCvarChoice choice in spec.Choices)
                {
                    Assert.False(string.IsNullOrWhiteSpace(choice.Label), $"Blank choice label on '{spec.Name}'.");
                    Assert.False(string.IsNullOrWhiteSpace(choice.Value), $"Blank choice value on '{spec.Name}'.");
                }
            }
        }

        Assert.Equal(EditorCvarRegistry.All.Count, EditorCvarRegistry.ByName.Count);
    }

    [Fact]
    public void AllThirteenPagesHaveMetadataAndAtLeastOneRegisteredSetting()
    {
        EditorSettingsPage[] allPages = Enum.GetValues<EditorSettingsPage>();
        Assert.Equal(13, allPages.Length);
        Assert.Equal(13, EditorSettingsPageInfo.All.Count);

        int totalAcrossPages = 0;
        foreach (EditorSettingsPage page in allPages)
        {
            Assert.False(string.IsNullOrWhiteSpace(EditorSettingsPageInfo.Label(page)));
            Assert.False(string.IsNullOrWhiteSpace(EditorSettingsPageInfo.Description(page)));
            Assert.True(EditorSettingsPageInfo.TryParse(page.ToString(), out EditorSettingsPage parsed));
            Assert.Equal(page, parsed);

            IReadOnlyList<EditorCvarSpec> pageSpecs = EditorCvarRegistry.ForPage(page);
            Assert.True(pageSpecs.Count > 0, $"Page '{page}' has zero registered cvars.");
            Assert.All(pageSpecs, s => Assert.Equal(page, s.Page));
            totalAcrossPages += pageSpecs.Count;
        }

        Assert.Equal(EditorCvarRegistry.All.Count, totalAcrossPages);
    }

    [Fact]
    public void SearchMatchesAcrossLabelCvarNameHelpAndPageName()
    {
        // Empty query returns all specs.
        Assert.Equal(EditorCvarRegistry.All.Count, EditorCvarRegistry.Search("").Count);
        Assert.Equal(EditorCvarRegistry.All.Count, EditorCvarRegistry.Search("   ").Count);

        // Exact cvar name match
        IReadOnlyList<EditorCvarSpec> byCvar = EditorCvarRegistry.Search("cl_editor_bake_luxel");
        Assert.Single(byCvar);
        Assert.Equal("cl_editor_bake_luxel", byCvar[0].Name);

        // Label / help match across multiple pages
        IReadOnlyList<EditorCvarSpec> snapMatches = EditorCvarRegistry.Search("snap");
        Assert.Contains(snapMatches, s => s.Name == "cl_editor_grid_snap");
        Assert.Contains(snapMatches, s => s.Name == "cl_editor_snap_radius");

        // Page name match ("Accessibility" includes cl_editor_hud_scale, cl_editor_high_contrast, cl_editor_reduce_motion)
        IReadOnlyList<EditorCvarSpec> a11yMatches = EditorCvarRegistry.Search("accessibility");
        Assert.Contains(a11yMatches, s => s.Name == "cl_editor_hud_scale");
        Assert.Contains(a11yMatches, s => s.Name == EditorCvarRegistry.CvarHighContrast);
        Assert.Contains(a11yMatches, s => s.Name == EditorCvarRegistry.CvarReduceMotion);

        // Multi-token AND query
        IReadOnlyList<EditorCvarSpec> multiMatches = EditorCvarRegistry.Search("bake bounce");
        Assert.Contains(multiMatches, s => s.Name == "cl_editor_bake_bounce");
        Assert.Contains(multiMatches, s => s.Name == "cl_editor_bake_bounces");
        Assert.DoesNotContain(multiMatches, s => s.Name == "cl_editor_grid");

        // Unmatched query
        Assert.Empty(EditorCvarRegistry.Search("xyzzynotarealsetting"));

        // Per-page count sum equals total search match count
        Dictionary<EditorSettingsPage, int> counts = EditorCvarRegistry.CountMatchesByPage("grid");
        Assert.Equal(EditorCvarRegistry.Search("grid").Count, counts.Values.Sum());
    }

    // =========================================================================
    //  S3 Key presets, per-workspace layers & non-silent conflict resolution
    // =========================================================================

    [Theory]
    [InlineData(EditorKeyPreset.Vortex, "vortex")]
    [InlineData(EditorKeyPreset.NetRadiantClassic, "radiant")]
    [InlineData(EditorKeyPreset.BlockBuilder, "blocks")]
    public void EveryPresetPopulatesAllFiveWorkspacesWithZeroInternalConflicts(EditorKeyPreset preset, string expectedToken)
    {
        Assert.Equal(expectedToken, EditorKeyPresets.Token(preset));
        Assert.True(EditorKeyPresets.TryParse(expectedToken, out EditorKeyPreset parsed));
        Assert.Equal(preset, parsed);

        Dictionary<EditorWorkspace, Dictionary<string, string>> layers = EditorKeyPresets.BuildLayers(preset);
        Assert.Equal(EditorWorkspaceInfo.All.Count, layers.Count);

        foreach (EditorWorkspace ws in EditorWorkspaceInfo.All)
        {
            Assert.True(layers.ContainsKey(ws), $"Preset {preset} missing workspace {ws}.");
            Assert.True(layers[ws].Count > 0, $"Preset {preset} has empty bind layer for {ws}.");
            // F10 always opens Editor Settings across every workspace and preset.
            Assert.Equal("editor_settings", layers[ws]["f10"]);
            // F5–F9 always switch workspaces.
            Assert.Equal("editor_workspace blocks", layers[ws]["f5"]);
            Assert.Equal("editor_workspace fly", layers[ws]["f6"]);
            Assert.Equal("editor_workspace radiant", layers[ws]["f7"]);
            Assert.Equal("editor_workspace decorate", layers[ws]["f8"]);
            Assert.Equal("editor_workspace play", layers[ws]["f9"]);
        }

        // Shipped presets must have zero audit conflicts.
        Assert.Empty(EditorKeyPresets.AuditConflicts(layers, preset));
    }

    [Fact]
    public void PresetsMatchOverhaulPlanKeysForFlyRadiantAndBlocks()
    {
        // Vortex Fly (§6)
        Dictionary<EditorWorkspace, Dictionary<string, string>> vortex = EditorKeyPresets.BuildLayers(EditorKeyPreset.Vortex);
        Dictionary<string, string> fly = vortex[EditorWorkspace.Fly];
        Assert.Equal("editor_tool Select", fly["1"]);
        Assert.Equal("editor_tool Brush", fly["2"]);
        Assert.Equal("editor_tool Face", fly["3"]);
        Assert.Equal("editor_tool Edge", fly["4"]);
        Assert.Equal("editor_tool Vertex", fly["5"]);
        Assert.Equal("editor_tool Patch", fly["6"]);
        Assert.Equal("editor_mode", fly["7"]);
        Assert.Equal("editor_ortho", fly["8"]);
        Assert.Equal("editor_grid_snap", fly["9"]);
        Assert.Equal("editor_show_bsp", fly["0"]);
        Assert.Equal("editor_grid", fly["g"]);
        Assert.Equal("editor_wheel", fly["q"]);
        Assert.Equal("editor_cursor", fly["tab"]);
        Assert.Equal("editor_settings", fly["f10"]);
        Assert.Equal("editor_grid_snap_size -", fly["["]);
        Assert.Equal("editor_grid_snap_size +", fly["]"]);
        // Fly in Vortex must not hijack WASD movement keys.
        Assert.False(fly.ContainsKey("w"));
        Assert.False(fly.ContainsKey("a"));
        Assert.False(fly.ContainsKey("s"));
        Assert.False(fly.ContainsKey("d"));

        // NetRadiant classic (§7: w/r/q/g/x/v/e/f/space/backspace/h/[/]/s/n/t/l)
        Dictionary<EditorWorkspace, Dictionary<string, string>> radiant = EditorKeyPresets.BuildLayers(EditorKeyPreset.NetRadiantClassic);
        foreach (EditorWorkspace ws in new[] { EditorWorkspace.Radiant, EditorWorkspace.Fly })
        {
            Dictionary<string, string> r = radiant[ws];
            Assert.Equal("editor_mode Move", r["w"]);
            Assert.Equal("editor_mode Rotate", r["r"]);
            Assert.Equal("editor_mode Scale", r["q"]);
            Assert.Equal("editor_tool Shader", r["g"]);
            Assert.Equal("editor_tool Clip", r["x"]);
            Assert.Equal("editor_tool Vertex", r["v"]);
            Assert.Equal("editor_tool Edge", r["e"]);
            Assert.Equal("editor_tool Face", r["f"]);
            Assert.Equal("editor_select duplicate", r["space"]);
            Assert.Equal("editor_select delete", r["backspace"]);
            Assert.Equal("editor_hide", r["h"]);
            Assert.Equal("editor_grid_snap_size -", r["["]);
            Assert.Equal("editor_grid_snap_size +", r["]"]);
            Assert.Equal("editor_shader", r["s"]);
            Assert.Equal("editor_entity", r["n"]);
            Assert.Equal("editor_shader browse", r["t"]);
            Assert.Equal("editor_entity list", r["l"]);
        }

        // Block builder (§8: 1-9/r/f/z/e)
        Dictionary<EditorWorkspace, Dictionary<string, string>> blocks = EditorKeyPresets.BuildLayers(EditorKeyPreset.BlockBuilder);
        Dictionary<string, string> b = blocks[EditorWorkspace.Blocks];
        for (int slot = 1; slot <= 9; slot++)
            Assert.Equal($"editor_block_slot {slot}", b[slot.ToString()]);
        Assert.Equal("editor_block_rotate", b["r"]);
        Assert.Equal("editor_block_fly", b["f"]);
        Assert.Equal("editor_undo", b["z"]);
        Assert.Equal("editor_block_palette", b["e"]);
    }

    [Fact]
    public void ConflictDetectionAndResolutionNeverSilentlyDropBinds()
    {
        Dictionary<EditorWorkspace, Dictionary<string, string>> layers = EditorKeyPresets.BuildLayers(EditorKeyPreset.Vortex);

        // In Fly, [2] = editor_tool Brush and [3] = editor_tool Face.
        // Rebinding [2] to editor_tool Face must report a conflict with Brush and note Face's prior key [3].
        EditorBindConflict? conflict = EditorKeyPresets.FindConflict(layers, EditorWorkspace.Fly, "2", "editor_tool Face");
        Assert.True(conflict.HasValue);
        Assert.Equal(EditorWorkspace.Fly, conflict!.Value.Workspace);
        Assert.Equal("2", conflict.Value.Key);
        Assert.Equal("editor_tool Brush", conflict.Value.ExistingCommand);
        Assert.Equal("editor_tool Face", conflict.Value.NewCommand);
        Assert.Equal("3", conflict.Value.PreviousKeyForNewCommand);

        // Rebinding the SAME command to its own key is NOT a conflict.
        Assert.Null(EditorKeyPresets.FindConflict(layers, EditorWorkspace.Fly, "2", "editor_tool Brush"));

        // 1. Cancel leaves bindings completely untouched.
        EditorRebindResult cancelled = EditorKeyPresets.RebindWithConflictResolution(
            layers, EditorWorkspace.Fly, "2", "editor_tool Face", EditorBindConflictResolution.Cancel);
        Assert.False(cancelled.Applied);
        Assert.True(cancelled.Conflict.HasValue);
        Assert.Equal("editor_tool Brush", layers[EditorWorkspace.Fly]["2"]);
        Assert.Equal("editor_tool Face", layers[EditorWorkspace.Fly]["3"]);

        // 2. Swap exchanges [2] and [3] cleanly without unbinding either command.
        EditorRebindResult swapped = EditorKeyPresets.RebindWithConflictResolution(
            layers, EditorWorkspace.Fly, "2", "editor_tool Face", swapOrReplace: true);
        Assert.True(swapped.Applied);
        Assert.Equal("editor_tool Brush", swapped.DisplacedCommand);
        Assert.Equal("3", swapped.DisplacedMovedToKey);
        Assert.False(swapped.DisplacedUnbound);
        Assert.Equal("editor_tool Face", layers[EditorWorkspace.Fly]["2"]);
        Assert.Equal("editor_tool Brush", layers[EditorWorkspace.Fly]["3"]);
        Assert.Contains("Swapped", swapped.Summary, StringComparison.OrdinalIgnoreCase);

        // 3. Replace explicitly unbinds the displaced command and reports it in result & Summary.
        EditorRebindResult replaced = EditorKeyPresets.RebindWithConflictResolution(
            layers, EditorWorkspace.Fly, "2", "editor_tool Clip", swapOrReplace: false);
        Assert.True(replaced.Applied);
        Assert.Equal("editor_tool Face", replaced.DisplacedCommand);
        Assert.Null(replaced.DisplacedMovedToKey);
        Assert.True(replaced.DisplacedUnbound);
        Assert.Equal("editor_tool Clip", layers[EditorWorkspace.Fly]["2"]);
        Assert.Null(EditorKeyPresets.FindKeyForCommand(layers[EditorWorkspace.Fly], "editor_tool Face"));
        Assert.Contains("unbound", replaced.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("editor_tool Face", replaced.Summary, StringComparison.OrdinalIgnoreCase);

        // 4. Other workspaces remain completely isolated from Fly edits.
        Assert.Equal("editor_tool Face", layers[EditorWorkspace.Radiant]["f"]);
    }

    [Fact]
    public void KeyNormalizationAndConflictAuditHandleEdgeCases()
    {
        Assert.Equal("[", EditorKeyPresets.NormalizeKey("BracketLeft"));
        Assert.Equal("]", EditorKeyPresets.NormalizeKey("[BracketRight]"));
        Assert.Equal("ctrl+shift+h", EditorKeyPresets.NormalizeKey("Shift+Ctrl+H"));
        Assert.Equal("escape", EditorKeyPresets.NormalizeKey("Esc"));
        Assert.Equal("delete", EditorKeyPresets.NormalizeKey("Del"));

        Dictionary<EditorWorkspace, Dictionary<string, string>> layers = EditorKeyPresets.BuildLayers(EditorKeyPreset.Vortex);
        // Introduce both a duplicate command and a Fly WASD collision.
        layers[EditorWorkspace.Fly]["k"] = "editor_undo";
        layers[EditorWorkspace.Fly]["w"] = "editor_mode Move";

        IReadOnlyList<string> audit = EditorKeyPresets.AuditConflicts(layers, EditorKeyPreset.Vortex);
        Assert.Contains(audit, line => line.Contains("duplicate keys", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(audit, line => line.Contains("Fly movement", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    //  S4 Deterministic JSON Export / Import & strict validation
    // =========================================================================

    [Fact]
    public void ExportIsDeterministicAndRoundTripsThroughImport()
    {
        var customCvars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [EditorCvarRegistry.CvarKeyPreset] = "radiant",
            [EditorCvarRegistry.CvarHighContrast] = "1",
            [EditorCvarRegistry.CvarReduceMotion] = "1",
            [EditorCvarRegistry.CvarAltAxisColors] = "1",
            [EditorCvarRegistry.CvarBlockSize] = "64",
            [EditorCvarRegistry.CvarBlockReach] = "12",
            [EditorCvarRegistry.CvarDecorRolls] = "6",
            [EditorCvarRegistry.CvarRadiantLayout] = "camera_focus",
            [EditorCvarRegistry.CvarRebuildBudgetMs] = "12",
            ["cl_editor_hud_scale"] = "1.25",
            ["cl_editor_grid_snap_size"] = "32",
            ["cl_editor_hints_learned"] = "select:3,undo:2",
        };

        Dictionary<EditorWorkspace, Dictionary<string, string>> bindsA = EditorKeyPresets.BuildLayers(EditorKeyPreset.NetRadiantClassic);
        bindsA[EditorWorkspace.Fly]["f4"] = "editor_tool Measure";

        // Build a second binds dictionary with keys inserted in reverse order to prove export determinism.
        var bindsB = new Dictionary<EditorWorkspace, Dictionary<string, string>>();
        foreach (EditorWorkspace ws in EditorWorkspaceInfo.All.Reverse())
        {
            var reversedLayer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in bindsA[ws].Reverse())
                reversedLayer[kv.Key] = kv.Value;
            bindsB[ws] = reversedLayer;
        }

        string jsonA = EditorSetupSerializer.Export(
            name => customCvars.TryGetValue(name, out string? v) ? v : null,
            bindsA,
            EditorKeyPreset.NetRadiantClassic);
        string jsonB = EditorSetupSerializer.Export(
            name => customCvars.TryGetValue(name, out string? v) ? v : null,
            bindsB,
            EditorKeyPreset.NetRadiantClassic);

        Assert.Equal(jsonA, jsonB);

        bool ok = EditorSetupSerializer.Import(
            jsonA,
            out Dictionary<string, string> importedCvars,
            out Dictionary<EditorWorkspace, Dictionary<string, string>> importedBinds,
            out EditorKeyPreset importedPreset,
            out string? error);

        Assert.True(ok, $"Expected round-trip import to succeed, got error: {error}");
        Assert.Null(error);
        Assert.Equal(EditorKeyPreset.NetRadiantClassic, importedPreset);
        Assert.Equal(EditorCvarRegistry.All.Count, importedCvars.Count);

        foreach ((string k, string expected) in customCvars)
            Assert.Equal(expected, importedCvars[k]);

        Assert.Equal("editor_tool Measure", importedBinds[EditorWorkspace.Fly]["f4"]);
        Assert.Equal("editor_mode Move", importedBinds[EditorWorkspace.Radiant]["w"]);
        Assert.Equal("editor_block_palette", importedBinds[EditorWorkspace.Blocks]["e"]);

        // Re-exporting imported data produces the exact same bytes.
        string jsonC = EditorSetupSerializer.Export(
            name => importedCvars.TryGetValue(name, out string? v) ? v : null,
            importedBinds,
            importedPreset);
        Assert.Equal(jsonA, jsonC);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("{ not valid json", "Invalid JSON")]
    [InlineData("[]", "object")]
    [InlineData("{\"format\":\"wrong\",\"version\":1,\"cvars\":{},\"binds\":{}}", "format")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":99,\"cvars\":{},\"binds\":{}}", "version")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"preset\":\"unknown\",\"cvars\":{},\"binds\":{}}", "preset")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{\"sv_cheats\":\"1\"},\"binds\":{}}", "disallowed cvar")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{\"cl_editor_hud_scale\":\"99\"},\"binds\":{}}", "outside allowed range")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{\"cl_editor_grid\":\"maybe\"},\"binds\":{}}", "Toggle")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{\"cl_editor_key_preset\":\"bogus\"},\"binds\":{}}", "allowed choices")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{\"cl_editor_hints_learned\":\"a:1;quit\"},\"binds\":{}}", "forbidden")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{},\"binds\":{\"mars\":{\"x\":\"editor_undo\"}}}", "Unknown workspace")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{},\"binds\":{\"fly\":{\"x\":\"editor_undo; quit\"}}}", "forbidden")]
    [InlineData("{\"format\":\"vortex-editor-setup\",\"version\":1,\"cvars\":{},\"binds\":{\"fly\":{\"x\":\"quit\"}}}", "not an editor command")]
    public void ImportRejectsMalformedAndUnsafePayloads(string payload, string expectedErrorFragment)
    {
        bool ok = EditorSetupSerializer.Import(
            payload,
            out Dictionary<string, string> cvars,
            out Dictionary<EditorWorkspace, Dictionary<string, string>> binds,
            out string? error);

        Assert.False(ok);
        Assert.Empty(cvars);
        Assert.Empty(binds);
        Assert.NotNull(error);
        Assert.Contains(expectedErrorFragment, error!, StringComparison.OrdinalIgnoreCase);
    }
}
