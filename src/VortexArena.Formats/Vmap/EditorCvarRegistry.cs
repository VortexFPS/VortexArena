using System;
using System.Collections.Generic;
using System.Globalization;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The thirteen top-level pages of the unified Map Editor Settings dialog
/// (overhaul plan §10, mockup 11, backlog S1/S2).
/// </summary>
public enum EditorSettingsPage
{
    General,
    Controls,
    Grid,
    View,
    Lighting,
    Blocks,
    Fly,
    Radiant,
    Decorate,
    CoEdit,
    Help,
    Accessibility,
    Performance,
}

/// <summary>Sidebar grouping for <see cref="EditorSettingsPage"/> in the settings navigation column.</summary>
public enum EditorSettingsPageGroup
{
    Core,
    Workspaces,
    More,
}

/// <summary>UI widget kind generated automatically from an <see cref="EditorCvarSpec"/> (backlog S1/S2).</summary>
public enum EditorCvarControlKind
{
    Toggle,
    Slider,
    IntStepper,
    Choice,
    Text,
}

/// <summary>One labelled option inside a <see cref="EditorCvarControlKind.Choice"/> cvar specification.</summary>
public readonly record struct EditorCvarChoice(string Label, string Value);

/// <summary>
/// Single-source-of-truth metadata for one <c>cl_editor_*</c> console variable (backlog S2).
/// Drives the generated Editor Settings pages, right-hand help pane, command finder, cvar default
/// registration, and setup export/import validation.
/// </summary>
public sealed record EditorCvarSpec(
    string Name,
    string Label,
    string Help,
    EditorSettingsPage Page,
    EditorCvarControlKind ControlKind,
    string DefaultValue,
    float Min = 0f,
    float Max = 1f,
    float Step = 1f,
    IReadOnlyList<EditorCvarChoice>? Choices = null,
    bool Persist = true,
    string? Unit = null)
{
    /// <summary>Validate whether <paramref name="rawValue"/> is legal for this cvar specification.</summary>
    public bool TryValidateValue(string? rawValue, out string? error)
    {
        if (rawValue is null)
        {
            error = $"Cvar '{Name}' value must not be null.";
            return false;
        }

        if (rawValue.Length > 1024)
        {
            error = $"Cvar '{Name}' value exceeds maximum length (1024).";
            return false;
        }

        // Prevent console-command injection through imported cvar values.
        for (int i = 0; i < rawValue.Length; i++)
        {
            char ch = rawValue[i];
            if (ch == '\r' || ch == '\n' || ch == ';' || ch == '\0' || char.IsControl(ch))
            {
                error = $"Cvar '{Name}' contains forbidden control or separator characters.";
                return false;
            }
        }

        switch (ControlKind)
        {
            case EditorCvarControlKind.Toggle:
                if (rawValue is "0" or "1")
                {
                    error = null;
                    return true;
                }
                if (float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float tv)
                    && float.IsFinite(tv) && (tv == 0f || tv == 1f))
                {
                    error = null;
                    return true;
                }
                error = $"Toggle cvar '{Name}' must be \"0\" or \"1\" (got '{rawValue}').";
                return false;

            case EditorCvarControlKind.Slider:
            case EditorCvarControlKind.IntStepper:
                if (!float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float num)
                    || !float.IsFinite(num))
                {
                    error = $"Numeric cvar '{Name}' must be a finite number (got '{rawValue}').";
                    return false;
                }
                const float eps = 1e-4f;
                if (num < Min - eps || num > Max + eps)
                {
                    error = $"Cvar '{Name}' value {rawValue} is outside allowed range [{Min.ToString("0.####", CultureInfo.InvariantCulture)}, {Max.ToString("0.####", CultureInfo.InvariantCulture)}].";
                    return false;
                }
                error = null;
                return true;

            case EditorCvarControlKind.Choice:
                if (Choices is null || Choices.Count == 0)
                {
                    error = null;
                    return true;
                }
                for (int i = 0; i < Choices.Count; i++)
                {
                    if (string.Equals(Choices[i].Value, rawValue, StringComparison.OrdinalIgnoreCase))
                    {
                        error = null;
                        return true;
                    }
                    // Also allow equivalent numeric formatting (e.g. "16.0" vs "16") for numeric choices.
                    if (float.TryParse(Choices[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float cv)
                        && float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float rv)
                        && MathF.Abs(cv - rv) <= 1e-4f)
                    {
                        error = null;
                        return true;
                    }
                }
                error = $"Cvar '{Name}' value '{rawValue}' is not one of the allowed choices.";
                return false;

            case EditorCvarControlKind.Text:
                error = null;
                return true;

            default:
                error = $"Unsupported control kind for cvar '{Name}'.";
                return false;
        }
    }
}

/// <summary>Display metadata for each <see cref="EditorSettingsPage"/>.</summary>
public static class EditorSettingsPageInfo
{
    /// <summary>All thirteen pages in sidebar order.</summary>
    public static readonly IReadOnlyList<EditorSettingsPage> All = new[]
    {
        EditorSettingsPage.General,
        EditorSettingsPage.Controls,
        EditorSettingsPage.Grid,
        EditorSettingsPage.View,
        EditorSettingsPage.Lighting,
        EditorSettingsPage.Blocks,
        EditorSettingsPage.Fly,
        EditorSettingsPage.Radiant,
        EditorSettingsPage.Decorate,
        EditorSettingsPage.CoEdit,
        EditorSettingsPage.Help,
        EditorSettingsPage.Accessibility,
        EditorSettingsPage.Performance,
    };

    /// <summary>Plain-English sidebar label matching overhaul plan §10 and mockup 11.</summary>
    public static string Label(EditorSettingsPage page) => page switch
    {
        EditorSettingsPage.General => "General",
        EditorSettingsPage.Controls => "Controls & keys",
        EditorSettingsPage.Grid => "Grid & snapping",
        EditorSettingsPage.View => "View & overlays",
        EditorSettingsPage.Lighting => "Lighting preview",
        EditorSettingsPage.Blocks => "Blocks",
        EditorSettingsPage.Fly => "Fly",
        EditorSettingsPage.Radiant => "Radiant",
        EditorSettingsPage.Decorate => "Decorate",
        EditorSettingsPage.CoEdit => "Building together",
        EditorSettingsPage.Help => "Help & hints",
        EditorSettingsPage.Accessibility => "Accessibility",
        EditorSettingsPage.Performance => "Performance",
        _ => page.ToString(),
    };

    /// <summary>Sidebar group heading for <paramref name="page"/>.</summary>
    public static EditorSettingsPageGroup Group(EditorSettingsPage page) => page switch
    {
        EditorSettingsPage.Blocks
            or EditorSettingsPage.Fly
            or EditorSettingsPage.Radiant
            or EditorSettingsPage.Decorate => EditorSettingsPageGroup.Workspaces,
        EditorSettingsPage.CoEdit
            or EditorSettingsPage.Help
            or EditorSettingsPage.Accessibility
            or EditorSettingsPage.Performance => EditorSettingsPageGroup.More,
        _ => EditorSettingsPageGroup.Core,
    };

    /// <summary>Sidebar icon identifier for <paramref name="page"/>.</summary>
    public static EditorIconId Icon(EditorSettingsPage page) => page switch
    {
        EditorSettingsPage.General => EditorIconId.ActionSettings,
        EditorSettingsPage.Controls => EditorIconId.CursorLook,
        EditorSettingsPage.Grid => EditorIconId.ActionGrid,
        EditorSettingsPage.View => EditorIconId.ToolNone,
        EditorSettingsPage.Lighting => EditorIconId.ToolLight,
        EditorSettingsPage.Blocks => EditorIconId.WorkspaceBlocks,
        EditorSettingsPage.Fly => EditorIconId.WorkspaceFly,
        EditorSettingsPage.Radiant => EditorIconId.WorkspaceRadiant,
        EditorSettingsPage.Decorate => EditorIconId.WorkspaceDecorate,
        EditorSettingsPage.CoEdit => EditorIconId.ToolEntity,
        EditorSettingsPage.Help => EditorIconId.ActionSearch,
        EditorSettingsPage.Accessibility => EditorIconId.StatusOk,
        EditorSettingsPage.Performance => EditorIconId.ModeScale,
        _ => EditorIconId.ActionSettings,
    };

    /// <summary>One-line overview shown in the Help pane before a specific setting is hovered.</summary>
    public static string Description(EditorSettingsPage page) => page switch
    {
        EditorSettingsPage.General => "Default workspace on entry, autosave backups, selection grouping, and entity label style.",
        EditorSettingsPage.Controls => "Key layout presets, per-workspace keybinds with conflict detection, cursor mode, and handle grab feel.",
        EditorSettingsPage.Grid => "Visual world grid spacing, independent alignment snap grid, geometry snapping, and texture lock.",
        EditorSettingsPage.View => "HUD visibility, vertex/collision/tool-brush overlays, entity occlusion, waypoint links, and BSP comparison.",
        EditorSettingsPage.Lighting => "Real-time and baked lightmap preview quality, shadows, indirect bounces, ambient occlusion, and sun controls.",
        EditorSettingsPage.Blocks => "Block grid cell size and building reach for the Minecraft-style Blocks workspace.",
        EditorSettingsPage.Fly => "First-person Fly editing defaults including blend-map painting resolution and brush feel.",
        EditorSettingsPage.Radiant => "Four-view pane layout, classic Shift+Click vs plain-click selection, and orthographic wireframe defaults.",
        EditorSettingsPage.Decorate => "Editor-only procedural decoration preview detail, roll thumbnail count, classification prompts, and fairness relief limit. Under decision O5-B, the map's saved recipe decides in gameplay with no player override.",
        EditorSettingsPage.CoEdit => "Multiplayer co-editing visibility for peer cursors, active selections, and nameplates.",
        EditorSettingsPage.Help => "Contextual input hint strip fading, learned-hint reset, tool rail descriptions, and first-run tour.",
        EditorSettingsPage.Accessibility => "HUD panel scale, high-contrast outlines, colour-blind-friendly axis colours, reduced motion, and hold-vs-toggle.",
        EditorSettingsPage.Performance => "Incremental world rebuild frame budget, background bake CPU share, curve tessellation, and thumbnail cache.",
        _ => string.Empty,
    };

    /// <summary>Try to parse a page name or token (e.g. <c>lighting</c>, <c>controls</c>, <c>grid</c>).</summary>
    public static bool TryParse(string? text, out EditorSettingsPage page)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            page = EditorSettingsPage.General;
            return false;
        }

        string token = text.Trim().ToLowerInvariant();
        if (Enum.TryParse(token, ignoreCase: true, out page))
            return true;

        switch (token)
        {
            case "keys" or "keybinds" or "binds" or "input":
                page = EditorSettingsPage.Controls;
                return true;
            case "snap" or "snapping":
                page = EditorSettingsPage.Grid;
                return true;
            case "overlays" or "overlay":
                page = EditorSettingsPage.View;
                return true;
            case "light" or "lights" or "bake":
                page = EditorSettingsPage.Lighting;
                return true;
            case "decor" or "decoration":
                page = EditorSettingsPage.Decorate;
                return true;
            case "co-edit" or "multiplayer" or "together":
                page = EditorSettingsPage.CoEdit;
                return true;
            case "hints" or "tour":
                page = EditorSettingsPage.Help;
                return true;
            case "a11y" or "contrast" or "scale":
                page = EditorSettingsPage.Accessibility;
                return true;
            case "perf":
                page = EditorSettingsPage.Performance;
                return true;
            default:
                page = EditorSettingsPage.General;
                return false;
        }
    }
}

/// <summary>
/// Unified registry of EVERY <c>cl_editor_*</c> console variable in the repository (backlog S2).
/// Enforced by the unit test <c>EveryClEditorCvarInRepo_IsRegisteredInEditorCvarRegistry</c> so no editor
/// cvar can ever ship without a settings page, control type, and plain-English help text.
/// </summary>
public static class EditorCvarRegistry
{
    // ---- New S1–S4 settings cvar name constants ----
    public const string CvarKeyPreset = "cl_editor_key_preset";
    public const string CvarHighContrast = "cl_editor_high_contrast";
    public const string CvarReduceMotion = "cl_editor_reduce_motion";
    public const string CvarAltAxisColors = "cl_editor_alt_axis_colors";
    public const string CvarAutosaveInterval = "cl_editor_autosave_interval";
    public const string CvarAutosaveBackups = "cl_editor_autosave_backups";
    public const string CvarEntityLabels = "cl_editor_entity_labels";
    public const string CvarHudVisible = "cl_editor_hud_visible";
    public const string CvarDecorPreviewDetail = "cl_editor_decor_preview_detail";
    public const string CvarDecorRolls = "cl_editor_decor_rolls";
    public const string CvarDecorAskUnsure = "cl_editor_decor_ask_unsure";
    public const string CvarDecorReliefLimit = "cl_editor_decor_relief_limit";
    public const string CvarBlockSize = "cl_editor_block_size";
    public const string CvarBlockReach = "cl_editor_block_reach";
    public const string CvarRadiantLayout = "cl_editor_radiant_layout";
    public const string CvarRadiantClassicClick = "cl_editor_radiant_classic_click";
    public const string CvarRebuildBudgetMs = "cl_editor_rebuild_budget_ms";
    public const string CvarIncrementalRebuild = "cl_editor_incremental_rebuild";
    public const string CvarCoeditCursors = "cl_editor_coedit_cursors";
    public const string CvarCoeditLabels = "cl_editor_coedit_labels";
    public const string CvarLightmapAtlas = "cl_editor_lightmap_atlas";
    public const string CvarLightmapLuxel = "cl_editor_lightmap_luxel";
    public const string CvarSelectionUndo = "cl_editor_selection_undo";

    private static readonly EditorCvarChoice[] GridLadderChoices =
    {
        new("1u", "1"),
        new("2u", "2"),
        new("4u", "4"),
        new("8u", "8"),
        new("16u", "16"),
        new("32u", "32"),
        new("64u", "64"),
        new("128u", "128"),
        new("256u", "256"),
        new("512u", "512"),
        new("1024u", "1024"),
    };

    private static readonly EditorCvarSpec[] Specs =
    {
        // =========================================================================
        //  General
        // =========================================================================
        new(
            Name: EditorWorkspaceInfo.CvarDefaultWorkspace,
            Label: "Workspace to open in",
            Help: "Which editing workspace opens automatically when you enter a map-editor session.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: EditorWorkspaceInfo.DefaultWorkspaceValue,
            Choices: new[]
            {
                new EditorCvarChoice("Blocks", "blocks"),
                new EditorCvarChoice("Fly", "fly"),
                new EditorCvarChoice("Radiant", "radiant"),
                new EditorCvarChoice("Decorate", "decorate"),
            }),
        new(
            Name: CvarAutosaveInterval,
            Label: "Autosave interval",
            Help: "Seconds between background recovery autosaves while the map has unsaved changes. Set to 0 to disable autosave.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "300",
            Min: 0f,
            Max: 1800f,
            Step: 30f,
            Unit: "s"),
        new(
            Name: "cl_editor_autosave",
            Label: "Legacy autosave timer",
            Help: "Compatibility autosave interval in seconds read by the editor save loop (0 disables). Kept in sync with Autosave interval.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "300",
            Min: 0f,
            Max: 1800f,
            Step: 30f,
            Unit: "s"),
        new(
            Name: CvarAutosaveBackups,
            Label: "Autosave backups kept",
            Help: "How many rotating recovery autosave files are kept alongside a map before older backups are pruned.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "5",
            Min: 1f,
            Max: 20f,
            Step: 1f),
        new(
            Name: CvarEntityLabels,
            Label: "Entity naming style",
            Help: "Whether entity inspectors and overlays display plain English names (e.g. Jump pad), raw Quake classnames (trigger_push), or both.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "both",
            Choices: new[]
            {
                new EditorCvarChoice("Plain", "plain"),
                new EditorCvarChoice("Technical", "technical"),
                new EditorCvarChoice("Both", "both"),
            }),
        new(
            Name: "cl_editor_group_select",
            Label: "Select whole groups",
            Help: "Clicking any brush or entity inside a named group selects the entire group. Turn off to pick individual members without ungrouping.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: CvarSelectionUndo,
            Label: "Include selection in Undo/Redo",
            Help: "When on, Ctrl+Z / Undo and Redo step through selection changes as well as map edits so a mis-click never loses a careful selection. Use editor_undo_sel / editor_redo_sel for selection-only undo.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_thumbnails",
            Label: "Texture browser thumbnails",
            Help: "Show visual preview tiles in the texture browser instead of a plain shader-path text list.",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),

        // =========================================================================
        //  Controls & keys
        // =========================================================================
        new(
            Name: CvarKeyPreset,
            Label: "Key layout preset",
            Help: "Active keyboard preset applied across editor workspaces: Vortex first-person, NetRadiant classic, or Block builder.",
            Page: EditorSettingsPage.Controls,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "vortex",
            Choices: new[]
            {
                new EditorCvarChoice("Vortex", "vortex"),
                new EditorCvarChoice("NetRadiant classic", "radiant"),
                new EditorCvarChoice("Block builder", "blocks"),
            }),
        new(
            Name: "cl_editor_cursor_hold",
            Label: "Hold key for free cursor",
            Help: "When on, hold the cursor key (Tab by default) to free the pointer and release to return to mouse-look. When off, tapping Tab toggles cursor mode.",
            Page: EditorSettingsPage.Controls,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_grab_radius",
            Label: "Handle & corner grab radius",
            Help: "Pick tolerance in world units for grabbing a vertex, edge, or gizmo handle instead of the surrounding face.",
            Page: EditorSettingsPage.Controls,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "12",
            Min: 2f,
            Max: 64f,
            Step: 1f,
            Unit: "u"),

        // =========================================================================
        //  Grid & snapping
        // =========================================================================
        new(
            Name: "cl_editor_grid",
            Label: "Show world grid",
            Help: "Project the world-space alignment grid onto visible level geometry (toggled in the viewport by tapping G).",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_grid_size",
            Label: "Visual grid spacing",
            Help: "Spacing in Quake units of the drawn reference grid lines. Independent of the alignment snap grid so you can coarsen visual lines without changing snap precision.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "64",
            Choices: GridLadderChoices),
        new(
            Name: "cl_editor_grid_snap",
            Label: "Snap to alignment grid",
            Help: "Snap brush moves, extrusions, and new geometry to the alignment grid step regardless of whether the visual grid is drawn.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_grid_snap_size",
            Label: "Alignment grid step",
            Help: "Snap constraint step in Quake units for dragging, stretching, and placing geometry (also adjusted by holding G + Scroll).",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "16",
            Choices: GridLadderChoices),
        new(
            Name: "cl_editor_grid_major",
            Label: "Major grid line interval",
            Help: "Draw a brighter, heavier major grid line every N minor grid subdivisions (classic Radiant uses 8).",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "8",
            Min: 2f,
            Max: 32f,
            Step: 2f),
        new(
            Name: "cl_editor_grid_fade_start",
            Label: "Grid fade start distance",
            Help: "Distance in world units from the camera where the drawn world grid begins fading out to prevent distant line moire.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1024",
            Min: 128f,
            Max: 8192f,
            Step: 128f,
            Unit: "u"),
        new(
            Name: "cl_editor_grid_fade_end",
            Label: "Grid fade end distance",
            Help: "Distance in world units from the camera where the drawn world grid has completely faded out.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "6144",
            Min: 512f,
            Max: 16384f,
            Step: 256f,
            Unit: "u"),
        new(
            Name: "cl_editor_snap",
            Label: "Snap to nearby geometry",
            Help: "Snap moved selections to nearby face planes, edges, and vertices of neighbouring brushes so seams line up cleanly.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_snap_radius",
            Label: "Geometry snap distance",
            Help: "Maximum distance in world units at which nearby brush planes, edges, and corners pull a dragged selection into alignment.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "16",
            Min: 1f,
            Max: 128f,
            Step: 1f,
            Unit: "u"),
        new(
            Name: "cl_editor_texture_lock",
            Label: "Texture lock",
            Help: "Keep face texture alignment anchored to brush geometry when moving, rotating, or scaling instead of sliding the texture across surfaces.",
            Page: EditorSettingsPage.Grid,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),

        // =========================================================================
        //  View & overlays
        // =========================================================================
        new(
            Name: CvarHudVisible,
            Label: "Show editor HUD",
            Help: "Show the top bar, bottom status bar, tool rail, option bar, crosshair readout, and hint strip while editing.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_show_vertices",
            Label: "Show brush corner vertices",
            Help: "Draw corner markers on nearby brushes within the overlay draw range to inspect vertex alignment.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_show_collision",
            Label: "Show invisible collision volumes",
            Help: "Highlight clip and nodraw collision brushes that otherwise render nothing in the 3D viewport.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_show_tool_brushes",
            Label: "Show tool brushes",
            Help: "Display q3map2 utility brushes (hint, skip, clip, trigger, caulk) as selectable, editable geometry.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_overlay_range",
            Label: "Overlay draw range",
            Help: "Maximum distance from the camera in world units for drawing vertex and collision overlays.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1024",
            Min: 256f,
            Max: 8192f,
            Step: 128f,
            Unit: "u"),
        new(
            Name: "cl_editor_entity_occlusion",
            Label: "Hide entities behind walls",
            Help: "Depth-test entity bounding boxes against solid geometry so distant items do not clutter the viewport. Turn off to see items through walls.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_waypoint_links",
            Label: "Show bot waypoint links",
            Help: "Draw navigation link lines between bot waypoints when working with the Waypoint tool.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_entity_links",
            Label: "Show entity target links",
            Help: "Draw directed target-to-targetname arrows between linked entities (triggers, teleporters, doors, and spotlights).",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_jumppad_arcs",
            Label: "Show jump-pad trajectories",
            Help: "Draw exact ballistic flight arcs, apex markers, and draggable landing rings for trigger_push jump pads.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_cull_occluded",
            Label: "Cull buried brush faces",
            Help: "Drop face area completely buried inside neighbouring solids when building the editor world. Turn off to inspect hidden internal overlaps.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_show_bsp",
            Label: "Compare original compiled BSP",
            Help: "Temporarily display the original compiled BSP world instead of the live edited document (non-persistent A/B comparison view).",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0",
            Persist: false),

        // =========================================================================
        //  Lighting preview
        // =========================================================================
        new(
            Name: "cl_editor_lighting",
            Label: "Lighting preview",
            Help: "Light the edited world from the map's own light entities and emissive surfaces. Turn off for flat fullbright editing.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_light_bake",
            Label: "Precompute baked lighting",
            Help: "Run the background q3map2-style light baker into mesh lighting instead of driving every fixture as a live real-time omni light.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: CvarLightmapAtlas,
            Label: "Lightmap atlas baking",
            Help: "Bake per-face RGBA8 lightmap and deluxemap atlas textures sampled via UV2 instead of per-vertex colours. Off keeps fast interactive vertex-bake edits; on produces crisp bilinear-filtered lightmaps.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: CvarLightmapLuxel,
            Label: "Lightmap atlas luxel size",
            Help: "World-space Quake units per luxel when baking lightmap atlas charts (8–64u; 16u matches q3map2 default). Smaller values sharpen shadows and allocate more chart texels.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "16",
            Min: 8f,
            Max: 64f,
            Step: 4f,
            Unit: "u"),
        new(
            Name: "cl_editor_light_scale",
            Label: "Live light brightness",
            Help: "Overall brightness multiplier applied to real-time point and surface lights.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1",
            Min: 0f,
            Max: 4f,
            Step: 0.05f,
            Unit: "x"),
        new(
            Name: "cl_editor_light_ambient",
            Label: "Ambient floor",
            Help: "Minimum ambient fill light so unlit maps or rooms without -keeplights entities stay dim rather than pitch black.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.004",
            Min: 0f,
            Max: 0.5f,
            Step: 0.002f),
        new(
            Name: "cl_editor_light_shadows",
            Label: "Real-time shadow light budget",
            Help: "How many of the nearest real-time point lights cast dynamic shadow cubemaps. Set to 0 to disable dynamic point shadows.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "6",
            Min: 0f,
            Max: 32f,
            Step: 1f),
        new(
            Name: "cl_editor_light_falloff",
            Label: "Point light falloff exponent",
            Help: "Attenuation curve exponent for live point lights. 2 matches q3map2 inverse-square falloff; 1 spreads light more softly across rooms.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "2",
            Min: 0.5f,
            Max: 4f,
            Step: 0.1f),
        new(
            Name: "cl_editor_light_range",
            Label: "Point light range scale",
            Help: "Multiplier on the derived reach radius of real-time point and surface lights.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1",
            Min: 0.25f,
            Max: 3f,
            Step: 0.05f,
            Unit: "x"),
        new(
            Name: "cl_editor_light_bakemode",
            Label: "Real-time light GI participation",
            Help: "Godot Light3D bake mode for the map's point lights when SDFGI is enabled (Disabled, Static, or Dynamic).",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "2",
            Choices: new[]
            {
                new EditorCvarChoice("Disabled", "0"),
                new EditorCvarChoice("Static", "1"),
                new EditorCvarChoice("Dynamic", "2"),
            }),
        new(
            Name: "cl_editor_surface_lights",
            Label: "Emit light from surface shaders",
            Help: "Generate light emitters from q3map_surfaceLight glowing strips and panels, which provide most illumination in Xonotic maps.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_sky_light",
            Label: "Reflected sky ambient",
            Help: "Allow the sky background to reflect uniform light onto interior surfaces. Off keeps sealed Q3 interiors lit only by their fixtures.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_sun_scale",
            Label: "Sun & sky brightness",
            Help: "Brightness multiplier for the map's sky sun light and sky dome, separate from interior fixture brightness.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1",
            Min: 0f,
            Max: 4f,
            Step: 0.05f,
            Unit: "x"),
        new(
            Name: "cl_editor_sun_shadow_distance",
            Label: "Sun shadow distance",
            Help: "How far from the camera directional sun shadows are rendered, in Quake units.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "6000",
            Min: 512f,
            Max: 16384f,
            Step: 256f,
            Unit: "u"),
        new(
            Name: "cl_editor_bake_scale",
            Label: "Baked light exposure",
            Help: "Live shader brightness multiplier on precomputed baked lighting (updates immediately without re-baking).",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.0043",
            Min: 0.0005f,
            Max: 0.02f,
            Step: 0.0005f),
        new(
            Name: "cl_editor_bake_gamma",
            Label: "Baked light response curve",
            Help: "Live gamma/contrast curve applied to baked lightmaps (updates immediately without re-baking).",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1.05",
            Min: 0.5f,
            Max: 2.5f,
            Step: 0.05f),
        new(
            Name: "cl_editor_bake_shadows",
            Label: "Trace shadows in bake",
            Help: "Cast occlusion shadow rays during light baking so every fixture produces accurate hard and soft shadows.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_bake_bounce",
            Label: "Indirect bounce lighting",
            Help: "Enable radiosity-style indirect light bounce during baking (equivalent to q3map2 -bounce) so shadowed corners stay readable.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_bake_bounces",
            Label: "Indirect bounce passes",
            Help: "Number of indirect bounce iterations computed during a light bake (8 matches stock Xonotic compiles).",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "8",
            Min: 0f,
            Max: 16f,
            Step: 1f),
        new(
            Name: "cl_editor_bake_luxel",
            Label: "Baked luxel spacing",
            Help: "Distance between baked light samples in Quake units (q3map2 -samplesize). Smaller values sharpen shadows at quadratic bake cost.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "24",
            Choices: new[]
            {
                new EditorCvarChoice("8u (Ultra)", "8"),
                new EditorCvarChoice("12u (Fine)", "12"),
                new EditorCvarChoice("16u (High)", "16"),
                new EditorCvarChoice("24u (Normal)", "24"),
                new EditorCvarChoice("32u (Fast)", "32"),
                new EditorCvarChoice("48u (Draft)", "48"),
                new EditorCvarChoice("64u (Coarse)", "64"),
            }),
        new(
            Name: "cl_editor_bake_dirt",
            Label: "Baked corner AO (-dirty)",
            Help: "Ambient occlusion darkening baked into wall/floor junctions and corners (q3map2 -dirty). Set to 0 to disable.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.8",
            Min: 0f,
            Max: 1f,
            Step: 0.05f),
        new(
            Name: "cl_editor_bake_phong",
            Label: "Phong normal smoothing in bake",
            Help: "Shade curved and angled surfaces using q3map_shadeAngle blended normals during baking.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_deluxe",
            Label: "Deluxemap normal shading",
            Help: "Live strength (0–1) of per-pixel normal-map response driven by baked directional deluxemaps.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1",
            Min: 0f,
            Max: 1f,
            Step: 0.05f),
        new(
            Name: "cl_editor_patch_shadows",
            Label: "Curved patches cast shadows",
            Help: "Include bezier curve patches as shadow casters during light baking (q3map2 -patchshadows).",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_patch_thickness",
            Label: "Patch shadow thickness",
            Help: "Shadow-caster prism thickness in Quake units for curved patches during raytraced bakes.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.1",
            Min: 0f,
            Max: 4f,
            Step: 0.05f,
            Unit: "u"),
        new(
            Name: "cl_editor_sample_offset",
            Label: "Bake sample surface offset",
            Help: "How far in Quake units each light/shadow bake sample sits above its face (q3map2 _lightmapSampleOffset) to avoid self-shadowing.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1.0",
            Min: 0.1f,
            Max: 4f,
            Step: 0.1f,
            Unit: "u"),
        new(
            Name: "cl_editor_ssao",
            Label: "Screen-space ambient occlusion",
            Help: "Real-time SSAO corner darkening in the editor viewport as a live stand-in for baked dirtmaps.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_ssao_intensity",
            Label: "SSAO intensity",
            Help: "Strength of real-time screen-space ambient occlusion darkening in corners and crevices.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "4",
            Min: 0f,
            Max: 10f,
            Step: 0.25f),
        new(
            Name: "cl_editor_ssao_radius",
            Label: "SSAO sampling radius",
            Help: "World-space radius in Quake units within which SSAO darkens nearby corners.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "48",
            Min: 4f,
            Max: 192f,
            Step: 4f,
            Unit: "u"),
        new(
            Name: "cl_editor_gi",
            Label: "Real-time SDFGI bounce",
            Help: "Enable Godot signed-distance-field global illumination in the editor. Off by default because it suppresses direct real-time point lights.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_gi_cellsize",
            Label: "SDFGI minimum cell size",
            Help: "Smallest SDFGI cascade voxel size in Quake units. Smaller resolves thinner corridors at higher GPU cost.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "8",
            Choices: new[]
            {
                new EditorCvarChoice("4u", "4"),
                new EditorCvarChoice("8u", "8"),
                new EditorCvarChoice("16u", "16"),
                new EditorCvarChoice("32u", "32"),
            }),
        new(
            Name: "cl_editor_gi_cascades",
            Label: "SDFGI cascades",
            Help: "Number of nested SDFGI distance cascades (1–8). More cascades cover a wider map for additional VRAM.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "4",
            Min: 1f,
            Max: 8f,
            Step: 1f),
        new(
            Name: "cl_editor_gi_energy",
            Label: "SDFGI bounce strength",
            Help: "Indirect bounce light energy multiplier when SDFGI is enabled.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "4",
            Min: 0f,
            Max: 8f,
            Step: 0.2f),
        new(
            Name: "cl_editor_glow",
            Label: "Editor bloom / glow",
            Help: "Enable post-process HDR bloom over the editor viewport. Off by default so bright fixture strips do not wash out lighting contrast.",
            Page: EditorSettingsPage.Lighting,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),

        // =========================================================================
        //  Blocks workspace
        // =========================================================================
        new(
            Name: CvarBlockSize,
            Label: "Block size",
            Help: "Default cell size in Quake units for block-grid building. 32u is ideal for jumpable ledges and walk-up stairs/slabs.",
            Page: EditorSettingsPage.Blocks,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "32",
            Choices: new[]
            {
                new EditorCvarChoice("16u (Fine)", "16"),
                new EditorCvarChoice("32u (Standard)", "32"),
                new EditorCvarChoice("64u (Large)", "64"),
            }),
        new(
            Name: CvarBlockReach,
            Label: "Block placement reach",
            Help: "How many blocks away from the camera you can place, pick, fill, or break blocks.",
            Page: EditorSettingsPage.Blocks,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "16",
            Min: 2f,
            Max: 32f,
            Step: 1f),

        // =========================================================================
        //  Fly workspace
        // =========================================================================
        new(
            Name: "cl_editor_blend_texel",
            Label: "Blend-map texel size",
            Help: "World units per blend-weight texel for newly painted faces. Frozen into each blend map on creation so changing it later does not rescale existing paint.",
            Page: EditorSettingsPage.Fly,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "4",
            Choices: new[]
            {
                new EditorCvarChoice("1u", "1"),
                new EditorCvarChoice("2u", "2"),
                new EditorCvarChoice("4u", "4"),
                new EditorCvarChoice("8u", "8"),
                new EditorCvarChoice("16u", "16"),
            }),
        new(
            Name: "cl_editor_paint_channel",
            Label: "Active paint channel",
            Help: "Which of the four blend-map RGBA weight channels (0–3) the Paint tool writes into.",
            Page: EditorSettingsPage.Fly,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "0",
            Choices: new[]
            {
                new EditorCvarChoice("Ch 0 (R)", "0"),
                new EditorCvarChoice("Ch 1 (G)", "1"),
                new EditorCvarChoice("Ch 2 (B)", "2"),
                new EditorCvarChoice("Ch 3 (A)", "3"),
            }),
        new(
            Name: "cl_editor_paint_radius",
            Label: "Paint brush radius",
            Help: "Blend-paint brush radius as a fraction of the target face size so painting stays proportional at any scale.",
            Page: EditorSettingsPage.Fly,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.15",
            Min: 0.02f,
            Max: 1f,
            Step: 0.01f),
        new(
            Name: "cl_editor_paint_strength",
            Label: "Paint stroke strength",
            Help: "How strongly a single paint stroke pushes blend layer weight toward full opacity (0–1).",
            Page: EditorSettingsPage.Fly,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.6",
            Min: 0.05f,
            Max: 1f,
            Step: 0.05f),
        new(
            Name: "cl_editor_paint_hardness",
            Label: "Paint brush hardness",
            Help: "Where the brush plateau ends and smoothstep falloff begins (0 = soft feather, 1 = crisp hard edge).",
            Page: EditorSettingsPage.Fly,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.35",
            Min: 0f,
            Max: 1f,
            Step: 0.05f),

        // =========================================================================
        //  Radiant workspace
        // =========================================================================
        new(
            Name: CvarRadiantLayout,
            Label: "Pane arrangement",
            Help: "How the camera and Top/Front/Side flat views are tiled in the Radiant workspace.",
            Page: EditorSettingsPage.Radiant,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "quad",
            Choices: new[]
            {
                new EditorCvarChoice("2×2 Quad", "quad"),
                new EditorCvarChoice("Large camera", "camera_focus"),
                new EditorCvarChoice("Camera + 1 flat", "split"),
            }),
        new(
            Name: CvarRadiantClassicClick,
            Label: "Classic Shift+Click selection",
            Help: "When on, requires Shift+Click to select brushes like desktop NetRadiant. When off (default), a plain left-click selects directly.",
            Page: EditorSettingsPage.Radiant,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_ortho_zoom",
            Label: "Flat-view zoom extent",
            Help: "Vertical span of the orthographic flat view in world units (smaller zooms in closer).",
            Page: EditorSettingsPage.Radiant,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "2048",
            Min: 64f,
            Max: 16384f,
            Step: 64f,
            Unit: "u"),
        new(
            Name: "cl_editor_ortho_slab",
            Label: "Flat-view floor-filter slab",
            Help: "Half-thickness in world units of the near/far depth slab that slices out upper and lower floors in flat view.",
            Page: EditorSettingsPage.Radiant,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "4096",
            Min: 64f,
            Max: 8192f,
            Step: 64f,
            Unit: "u"),
        new(
            Name: "cl_editor_ortho_wire_alpha",
            Label: "Flat-view wireframe opacity",
            Help: "Opacity of brush wireframe outlines drawn over textured geometry in orthographic flat views (0 hides wireframe, 1 is solid).",
            Page: EditorSettingsPage.Radiant,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.5",
            Min: 0f,
            Max: 1f,
            Step: 0.05f),

        // =========================================================================
        //  Decorate workspace (editor-only; O5-B: map recipe decides in gameplay, no player override)
        // =========================================================================
        new(
            Name: CvarDecorPreviewDetail,
            Label: "Decoration preview detail",
            Help: "Editor-only geometry detail level generated while interactively tuning procedural style dials. Does not override gameplay rendering: under O5-B, the map's saved recipe decides for every player.",
            Page: EditorSettingsPage.Decorate,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "medium",
            Choices: new[]
            {
                new EditorCvarChoice("Low (Fast)", "low"),
                new EditorCvarChoice("Medium", "medium"),
                new EditorCvarChoice("High (Full)", "high"),
            }),
        new(
            Name: CvarDecorRolls,
            Label: "Style roll thumbnails",
            Help: "Editor-only count of deterministic seed variation thumbnails generated when previewing a decoration style.",
            Page: EditorSettingsPage.Decorate,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "4",
            Min: 2f,
            Max: 8f,
            Step: 1f),
        new(
            Name: CvarDecorAskUnsure,
            Label: "Ask when map analysis is unsure",
            Help: "Editor-only prompt setting: show plain-English confirmation questions during Understand when a room feature could be classified more than one way.",
            Page: EditorSettingsPage.Decorate,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: CvarDecorReliefLimit,
            Label: "Fairness relief depth limit",
            Help: "Editor-only authoring limit: maximum render-only architectural relief depth (in Quake units) allowed within player touch height so decoration never lies about collision.",
            Page: EditorSettingsPage.Decorate,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "8",
            Min: 2f,
            Max: 24f,
            Step: 1f,
            Unit: "u"),

        // =========================================================================
        //  Building together (Co-edit)
        // =========================================================================
        new(
            Name: CvarCoeditCursors,
            Label: "Show co-editors' cursors & selections",
            Help: "Highlight what other connected mappers are aiming at and selecting in real time during co-editing sessions.",
            Page: EditorSettingsPage.CoEdit,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: CvarCoeditLabels,
            Label: "Show co-editor nameplates",
            Help: "Display floating name tags above other connected mappers in the 3D editing viewport.",
            Page: EditorSettingsPage.CoEdit,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),

        // =========================================================================
        //  Help & hints
        // =========================================================================
        new(
            Name: "cl_editor_hints_mode",
            Label: "Contextual hint strip",
            Help: "Controls the bottom-center input hint strip: Always show, fade out each hint once you have used it a few times (Until learned), or Never show.",
            Page: EditorSettingsPage.Help,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "1",
            Choices: new[]
            {
                new EditorCvarChoice("Always", "0"),
                new EditorCvarChoice("Until learned", "1"),
                new EditorCvarChoice("Never", "2"),
            }),
        new(
            Name: "cl_editor_rail_desc",
            Label: "Tool description beside rail",
            Help: "Show the one-line plain-English description callout next to the active tool on the left tool rail.",
            Page: EditorSettingsPage.Help,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_hints_learned",
            Label: "Learned hints record",
            Help: "Compact id:count ledger tracking how many times each hinted input has been used. Clear or press Reset learned hints to re-show every hint.",
            Page: EditorSettingsPage.Help,
            ControlKind: EditorCvarControlKind.Text,
            DefaultValue: ""),

        // =========================================================================
        //  Accessibility
        // =========================================================================
        new(
            Name: "cl_editor_hud_scale",
            Label: "HUD & text scale",
            Help: "Uniform scale multiplier (0.75× to 1.75×) applied to all editor HUD bars, tool rails, dialogs, keycaps, and typography.",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "1",
            Min: 0.75f,
            Max: 1.75f,
            Step: 0.05f,
            Unit: "x"),
        new(
            Name: CvarHighContrast,
            Label: "High-contrast panels & borders",
            Help: "Use denser opaque backdrops and brighter structural outlines across editor HUD panels and dialogs for improved legibility.",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: CvarAltAxisColors,
            Label: "Alternative X/Y/Z axis colours",
            Help: "Switch gizmo and coordinate axis indicators to a colour-blind-friendly palette (axis letters X, Y, Z are always shown beside colours).",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: CvarReduceMotion,
            Label: "Reduce motion & animations",
            Help: "Disable smooth transitions, hover fades, and animated pulse cues across the editor HUD.",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),

        // =========================================================================
        //  Performance
        // =========================================================================
        new(
            Name: CvarIncrementalRebuild,
            Label: "Incremental world rebuild",
            Help: "Rebuild only the spatial world cells touched by an edit instead of regenerating the entire map. Turn off to force full rebuilds for A/B comparison.",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: CvarRebuildBudgetMs,
            Label: "World rebuild frame budget",
            Help: "Target per-frame millisecond budget allocated to incremental world mesh and collision rebuilds after edits.",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "8",
            Min: 2f,
            Max: 33f,
            Step: 1f,
            Unit: "ms"),
        new(
            Name: "cl_editor_bake_cpu",
            Label: "Light bake CPU share",
            Help: "Fraction of CPU cores the background lightmap baker may use (0 = single core, 1 = all cores; below 0.5 runs worker threads at lowest priority).",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.Slider,
            DefaultValue: "0.75",
            Min: 0f,
            Max: 1f,
            Step: 0.05f),
        new(
            Name: "cl_editor_patch_subdiv",
            Label: "Bezier patch subdivisions",
            Help: "Tessellation steps per quadratic bezier patch block in the editor world. Higher values make curves smoother at higher triangle count.",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "8",
            Min: 2f,
            Max: 16f,
            Step: 1f),
        new(
            Name: "cl_editor_thumb_size",
            Label: "Texture thumbnail resolution",
            Help: "Source decode size in pixels for texture browser thumbnails (96px RGBA8 is ~36 KB each).",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "96",
            Choices: new[]
            {
                new EditorCvarChoice("48 px", "48"),
                new EditorCvarChoice("64 px", "64"),
                new EditorCvarChoice("96 px", "96"),
                new EditorCvarChoice("128 px", "128"),
                new EditorCvarChoice("192 px", "192"),
                new EditorCvarChoice("256 px", "256"),
            }),
        new(
            Name: "cl_editor_thumb_cache",
            Label: "Texture thumbnail cache limit",
            Help: "Maximum number of decoded texture thumbnails kept resident in VRAM before least-recently-drawn tiles are evicted.",
            Page: EditorSettingsPage.Performance,
            ControlKind: EditorCvarControlKind.IntStepper,
            DefaultValue: "512",
            Min: 64f,
            Max: 2048f,
            Step: 64f),

        // ---- H6-H10 additions ----
        new(
            Name: "cl_editor_wheel_enabled",
            Label: "Enable radial tool wheel",
            Help: "Show the hold-Q radial tool and mode wheel for flick-based tool selection.",
            Page: EditorSettingsPage.Controls,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "1"),
        new(
            Name: "cl_editor_wheel_toggle",
            Label: "Toggle tool wheel instead of hold",
            Help: "When on, tapping Q opens or commits the radial tool wheel instead of requiring Q to be held.",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_size_labels",
            Label: "Selection size labels",
            Help: "Controls when W × D × H bounding-box dimension badges are drawn on the active selection.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "2",
            Choices: new[]
            {
                new EditorCvarChoice("Never", "0"),
                new EditorCvarChoice("While dragging", "1"),
                new EditorCvarChoice("Always", "2"),
            }),
        new(
            Name: "cl_editor_units",
            Label: "Measurement units",
            Help: "Display dimensions and drag deltas in Quake game units (u) or metres (m, 32u = 1m).",
            Page: EditorSettingsPage.General,
            ControlKind: EditorCvarControlKind.Choice,
            DefaultValue: "0",
            Choices: new[]
            {
                new EditorCvarChoice("Game units (u)", "0"),
                new EditorCvarChoice("Metres (m)", "1"),
            }),
        new(
            Name: "cl_editor_colorblind_axes",
            Label: "Colour-blind axis triad",
            Help: "Use an Okabe-Ito colour-blind safe triad for 3D transform handles and the orientation tripod.",
            Page: EditorSettingsPage.Accessibility,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_player_ghost",
            Label: "Player-size scale ghost",
            Help: "Show a translucent standing/crouch player-hull wireframe at the crosshair or pinned spot to judge corridor and doorway scale.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_reach_overlay",
            Label: "Ledge reachability overlay",
            Help: "Tint nearby ledge height markers by whether a player can step, jump, crouch-jump, or cannot reach them from the current floor.",
            Page: EditorSettingsPage.View,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
        new(
            Name: "cl_editor_tour_done",
            Label: "First-run tour completed",
            Help: "Marks the first-run editor tour as dismissed. Set to 0 or run editor_tour to replay it.",
            Page: EditorSettingsPage.Help,
            ControlKind: EditorCvarControlKind.Toggle,
            DefaultValue: "0"),
    };

    private static readonly Dictionary<string, EditorCvarSpec> Lookup = BuildLookup();
    private static readonly Dictionary<EditorSettingsPage, IReadOnlyList<EditorCvarSpec>> ByPage = BuildByPage();

    /// <summary>Every registered <c>cl_editor_*</c> cvar specification in canonical display order.</summary>
    public static IReadOnlyList<EditorCvarSpec> All => Specs;

    /// <summary>Case-insensitive lookup table keyed by exact cvar name.</summary>
    public static IReadOnlyDictionary<string, EditorCvarSpec> ByName => Lookup;

    /// <summary>Look up a registered editor cvar specification by name.</summary>
    public static bool TryGet(string? name, out EditorCvarSpec spec)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            spec = null!;
            return false;
        }
        return Lookup.TryGetValue(name.Trim(), out spec!);
    }

    /// <summary>All registered editor cvars belonging to <paramref name="page"/>.</summary>
    public static IReadOnlyList<EditorCvarSpec> ForPage(EditorSettingsPage page)
        => ByPage.TryGetValue(page, out IReadOnlyList<EditorCvarSpec>? list)
            ? list
            : Array.Empty<EditorCvarSpec>();

    /// <summary>
    /// Search across every page by plain label, exact <c>cl_editor_*</c> name, help text, page name,
    /// and choice labels. Multiple space-separated words must all match (case-insensitive AND).
    /// Empty or whitespace-only queries return <see cref="All"/>.
    /// </summary>
    public static IReadOnlyList<EditorCvarSpec> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Specs;

        string[] tokens = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return Specs;

        var results = new List<EditorCvarSpec>();
        for (int i = 0; i < Specs.Length; i++)
        {
            EditorCvarSpec spec = Specs[i];
            if (MatchesAllTokens(spec, tokens))
                results.Add(spec);
        }
        return results;
    }

    /// <summary>Count how many settings on each <see cref="EditorSettingsPage"/> match <paramref name="query"/>.</summary>
    public static Dictionary<EditorSettingsPage, int> CountMatchesByPage(string? query)
    {
        var counts = new Dictionary<EditorSettingsPage, int>(EditorSettingsPageInfo.All.Count);
        for (int i = 0; i < EditorSettingsPageInfo.All.Count; i++)
            counts[EditorSettingsPageInfo.All[i]] = 0;

        IReadOnlyList<EditorCvarSpec> matches = Search(query);
        for (int i = 0; i < matches.Count; i++)
            counts[matches[i].Page] = counts[matches[i].Page] + 1;

        return counts;
    }

    private static bool MatchesAllTokens(EditorCvarSpec spec, string[] tokens)
    {
        string pageLabel = EditorSettingsPageInfo.Label(spec.Page);
        string pageEnum = spec.Page.ToString();

        for (int t = 0; t < tokens.Length; t++)
        {
            string tok = tokens[t];
            bool hit = spec.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || spec.Label.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || spec.Help.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || pageLabel.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || pageEnum.Contains(tok, StringComparison.OrdinalIgnoreCase);

            if (!hit && spec.Choices is not null)
            {
                for (int c = 0; c < spec.Choices.Count; c++)
                {
                    if (spec.Choices[c].Label.Contains(tok, StringComparison.OrdinalIgnoreCase)
                        || spec.Choices[c].Value.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = true;
                        break;
                    }
                }
            }

            if (!hit)
                return false;
        }
        return true;
    }

    private static Dictionary<string, EditorCvarSpec> BuildLookup()
    {
        var map = new Dictionary<string, EditorCvarSpec>(Specs.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Specs.Length; i++)
        {
            EditorCvarSpec spec = Specs[i];
            if (!map.TryAdd(spec.Name, spec))
                throw new InvalidOperationException($"Duplicate editor cvar registered in EditorCvarRegistry: '{spec.Name}'.");
        }
        return map;
    }

    private static Dictionary<EditorSettingsPage, IReadOnlyList<EditorCvarSpec>> BuildByPage()
    {
        var buckets = new Dictionary<EditorSettingsPage, List<EditorCvarSpec>>();
        for (int i = 0; i < EditorSettingsPageInfo.All.Count; i++)
            buckets[EditorSettingsPageInfo.All[i]] = new List<EditorCvarSpec>();

        for (int i = 0; i < Specs.Length; i++)
            buckets[Specs[i].Page].Add(Specs[i]);

        var result = new Dictionary<EditorSettingsPage, IReadOnlyList<EditorCvarSpec>>(buckets.Count);
        foreach ((EditorSettingsPage page, List<EditorCvarSpec> list) in buckets)
            result[page] = list.AsReadOnly();
        return result;
    }
}
