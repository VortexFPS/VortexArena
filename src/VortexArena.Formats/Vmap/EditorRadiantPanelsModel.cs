using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VortexArena.Formats.Vmap;

// =================================================================================================
//  R5 — Single undoable key-delete op
// =================================================================================================

/// <summary>
/// Remove a single spawn key from one entity in a single undoable step (backlog R5).
/// Refuses to remove <c>classname</c> (which would leave an unspawnable entity) and returns <c>false</c>
/// when the entity does not exist or does not currently carry the key so no empty undo entry is recorded.
/// </summary>
public sealed class DeleteEntityKeyOp : IVmapOp
{
    private readonly int _entityId;
    private readonly string _key;

    public DeleteEntityKeyOp(int entityId, string key)
    {
        _entityId = entityId;
        _key = key?.Trim() ?? string.Empty;
    }

    public int EntityId => _entityId;

    public string Key => _key;

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();

    public IReadOnlyList<int> TouchedEntityIds => new[] { _entityId };

    public string Describe() => $"Remove key '{_key}' from entity #{_entityId.ToString(CultureInfo.InvariantCulture)}";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_key.Length == 0 || _key.Equals("classname", StringComparison.OrdinalIgnoreCase))
            return false;
        if (doc.FindEntity(_entityId) is not { } entity)
            return false;
        return entity.Fields.Remove(_key);
    }
}

// =================================================================================================
//  R4 — Radiant Menu Bar & Compact Icon Toolbar Catalog
// =================================================================================================

/// <summary>One menu item inside a top-level Radiant workspace pull-down menu (backlog R4).</summary>
public sealed record EditorRadiantMenuItemSpec(
    string Id,
    string Label,
    string Command,
    string Explanation,
    EditorIconId Icon = EditorIconId.ToolNone,
    string? BindLookupCommand = null,
    string FallbackShortcut = "",
    bool IsSeparator = false,
    bool IsToggle = false)
{
    /// <summary>Command token queried in <c>EditorBinds</c> for live shortcut badges.</summary>
    public string EffectiveBindCommand => string.IsNullOrWhiteSpace(BindLookupCommand) ? Command : BindLookupCommand;

    /// <summary>Create a horizontal menu divider entry.</summary>
    public static EditorRadiantMenuItemSpec Separator(string id)
        => new(id, string.Empty, string.Empty, string.Empty, EditorIconId.ToolNone, null, string.Empty, IsSeparator: true);
}

/// <summary>One top-level Radiant menu (<c>File</c>, <c>Edit</c>, <c>View</c>, …) (backlog R4).</summary>
public sealed record EditorRadiantMenuSpec(
    string Id,
    string Title,
    IReadOnlyList<EditorRadiantMenuItemSpec> Items);

/// <summary>One compact icon button in the Radiant workspace toolbar (backlog R4).</summary>
public sealed record EditorRadiantToolbarButtonSpec(
    string Id,
    string Group,
    EditorIconId IconId,
    string Label,
    string Command,
    string ShortcutHint,
    string Explanation,
    string? BindLookupCommand = null,
    EditorTool? ActiveForTool = null,
    ToolMode? ActiveForMode = null)
{
    /// <summary>Command token queried in <c>EditorBinds</c> for live shortcut display.</summary>
    public string EffectiveBindCommand => string.IsNullOrWhiteSpace(BindLookupCommand) ? Command : BindLookupCommand;
}

/// <summary>
/// Pure Godot-free catalog of the Radiant workspace's top menu bar and compact icon toolbar (backlog R4).
/// Every actionable entry carries a plain-English label, a console command string, live shortcut metadata,
/// and a one-line explanation displayed on hover and mirrored into the Radiant status bar.
/// </summary>
public static class EditorRadiantChromeCatalog
{
    private static readonly EditorRadiantMenuSpec[] MenuSpecs = BuildMenus();
    private static readonly EditorRadiantToolbarButtonSpec[] ToolbarSpecs = BuildToolbar();

    /// <summary>All nine Radiant top-level menus in standard order.</summary>
    public static IReadOnlyList<EditorRadiantMenuSpec> Menus => MenuSpecs;

    /// <summary>All compact toolbar buttons in visual left-to-right group order.</summary>
    public static IReadOnlyList<EditorRadiantToolbarButtonSpec> ToolbarButtons => ToolbarSpecs;

    /// <summary>
    /// Resolve the displayed shortcut label for a menu or toolbar action: prefers a live binding from
    /// <paramref name="liveKeyLookup"/> and falls back to <paramref name="fallbackShortcut"/>.
    /// </summary>
    public static string ResolveShortcut(
        string bindLookupCommand,
        string fallbackShortcut,
        Func<string, string?>? liveKeyLookup = null)
    {
        if (liveKeyLookup is not null && !string.IsNullOrWhiteSpace(bindLookupCommand))
        {
            string? raw = liveKeyLookup(bindLookupCommand);
            if (!string.IsNullOrWhiteSpace(raw) && !EditorGlyphParser.IsUnbound(raw))
                return FormatShortcutCombo(raw);
        }

        if (string.IsNullOrWhiteSpace(fallbackShortcut) || EditorGlyphParser.IsUnbound(fallbackShortcut))
            return string.Empty;

        return FormatShortcutCombo(fallbackShortcut);
    }

    /// <summary>Format a normalized key combo (e.g. <c>"ctrl+tab"</c>, <c>"shift+u"</c>) cleanly for menus and tooltips.</summary>
    public static string FormatShortcutCombo(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        IReadOnlyList<EditorInputGlyph> glyphs = EditorGlyphParser.Parse(raw);
        if (glyphs.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(20);
        for (int i = 0; i < glyphs.Count; i++)
        {
            EditorInputGlyph g = glyphs[i];
            if (g.IsUnbound)
                return string.Empty;
            if (g.Kind == GlyphKind.Separator && g.Label == "+")
                sb.Append('+');
            else if (g.Kind == GlyphKind.Separator)
                sb.Append(g.Label).Append(' ');
            else
                sb.Append(g.Label);
        }
        return sb.ToString();
    }

    private static EditorRadiantMenuSpec[] BuildMenus() => new[]
    {
        new EditorRadiantMenuSpec("file", "File", new[]
        {
            new EditorRadiantMenuItemSpec(
                "file.import", "Browse and Import…", "editor_import",
                "Choose a Radiant .map file and open an editable copy.", EditorIconId.ActionSearch),
            new EditorRadiantMenuItemSpec(
                "file.new_room", "New Room Box…", "editor_shape hollow_room",
                "Opens the Shape Builder with a hollow room shell so you can block out a fresh arena room.",
                EditorIconId.ModeCreate),
            new EditorRadiantMenuItemSpec(
                "file.prefabs", "List Saved Prefabs", "editor_prefab list",
                "Lists reusable prefab .vmap snippets saved in your editor prefabs directory.",
                EditorIconId.ActionSearch),
            new EditorRadiantMenuItemSpec(
                "file.save", "Save Map", "editor_save",
                "Writes the edited .vmap package to your user maps directory without overwriting stock pk3 files.",
                EditorIconId.ActionSave, FallbackShortcut: "Ctrl+S"),
            new EditorRadiantMenuItemSpec(
                "file.save_mapinfo", "Save Map Info", "editor_mapinfo save",
                "Writes map title, author, description, and gametype metadata to the mapinfo file.",
                EditorIconId.ActionSave),
            EditorRadiantMenuItemSpec.Separator("file.sep1"),
            new EditorRadiantMenuItemSpec(
                "file.history", "Show Edit History", "editor_history",
                "Prints the undo/redo journal and branch checkpoints to the console.",
                EditorIconId.ActionUndo),
            new EditorRadiantMenuItemSpec(
                "file.playtest", "Playtest Map", "editor_workspace play",
                "Drops straight into the live map as a player so you can test jumps, sightlines, and items.",
                EditorIconId.WorkspacePlay, FallbackShortcut: "F9"),
            EditorRadiantMenuItemSpec.Separator("file.sep2"),
            new EditorRadiantMenuItemSpec(
                "file.settings", "Editor Settings…", "editor_settings",
                "Opens the unified Map Editor Settings dialog for keys, grid, view, lighting, and Radiant options.",
                EditorIconId.ActionSettings, FallbackShortcut: "F10"),
        }),

        new EditorRadiantMenuSpec("edit", "Edit", new[]
        {
            new EditorRadiantMenuItemSpec(
                "edit.undo", "Undo", "editor_undo",
                "Reverts the most recent map edit or selection step.",
                EditorIconId.ActionUndo, FallbackShortcut: "Ctrl+Z"),
            new EditorRadiantMenuItemSpec(
                "edit.redo", "Redo", "editor_redo",
                "Re-applies the last undone edit or selection step.",
                EditorIconId.ActionRedo, FallbackShortcut: "Ctrl+Y"),
            new EditorRadiantMenuItemSpec(
                "edit.undo_sel", "Undo Selection Only", "editor_undo_sel",
                "Restores the previous selection without undoing geometry changes.",
                EditorIconId.ActionUndo),
            new EditorRadiantMenuItemSpec(
                "edit.redo_sel", "Redo Selection Only", "editor_redo_sel",
                "Steps forward to the next selection in the selection history.",
                EditorIconId.ActionRedo),
            EditorRadiantMenuItemSpec.Separator("edit.sep1"),
            new EditorRadiantMenuItemSpec(
                "edit.cut", "Cut Selection", "editor_select copy; editor_select delete",
                "Copies the selected brushes, patches, or entities to the clipboard and removes them from the map.",
                EditorIconId.ActionDelete, FallbackShortcut: "Ctrl+X"),
            new EditorRadiantMenuItemSpec(
                "edit.copy", "Copy Selection", "editor_select copy",
                "Copies the current selection to the editor clipboard.",
                EditorIconId.ActionCopy, FallbackShortcut: "Ctrl+C"),
            new EditorRadiantMenuItemSpec(
                "edit.paste", "Paste", "editor_select paste",
                "Places the copied objects from the clipboard into the map.",
                EditorIconId.ModePaste, FallbackShortcut: "Ctrl+V"),
            new EditorRadiantMenuItemSpec(
                "edit.duplicate", "Clone / Duplicate", "editor_select duplicate",
                "Clones the current selection so you can position a copy right away.",
                EditorIconId.ActionCopy, FallbackShortcut: "Space"),
            new EditorRadiantMenuItemSpec(
                "edit.delete", "Delete Selection", "editor_select delete",
                "Deletes all currently selected brushes, patches, and entities.",
                EditorIconId.ActionDelete, FallbackShortcut: "Backspace"),
            EditorRadiantMenuItemSpec.Separator("edit.sep2"),
            new EditorRadiantMenuItemSpec(
                "edit.deselect", "Deselect All", "editor_select deselect",
                "Clears the current selection across all views.",
                EditorIconId.Close, FallbackShortcut: "Esc"),
            new EditorRadiantMenuItemSpec(
                "edit.invert", "Invert Selection", "editor_select invert",
                "Selects every visible object that is not currently selected.",
                EditorIconId.ToolSelect, FallbackShortcut: "I"),
            EditorRadiantMenuItemSpec.Separator("edit.sep3"),
            new EditorRadiantMenuItemSpec(
                "edit.find_replace", "Find & Replace…", "editor_find_replace",
                "Finds and replaces materials across the map or locates entities by class, key, or value.",
                EditorIconId.ActionSearch),
            new EditorRadiantMenuItemSpec(
                "edit.connect", "Connect Entities", "editor_entity connect",
                "Links the first selected entity's target key to the second entity's targetname.",
                EditorIconId.ToolWaypoint, FallbackShortcut: "Ctrl+K"),
        }),

        new EditorRadiantMenuSpec("view", "View", new[]
        {
            new EditorRadiantMenuItemSpec(
                "view.cycle_ortho", "Cycle Flat View (Top / Front / Side)", "editor_ortho_axis",
                "Switches the active orthographic flat view between Top (XY), Front (XZ), and Side (YZ).",
                EditorIconId.WorkspaceRadiant, FallbackShortcut: "Ctrl+Tab"),
            new EditorRadiantMenuItemSpec(
                "view.toggle_ortho", "Toggle Flat Ortho View", "editor_ortho",
                "Toggles the standalone orthographic flat-view overlay.",
                EditorIconId.WorkspaceRadiant),
            new EditorRadiantMenuItemSpec(
                "view.focus", "Frame Selection in Camera", "editor_focus",
                "Moves the 3D camera to frame the currently selected brushes or entities.",
                EditorIconId.ActionSearch),
            EditorRadiantMenuItemSpec.Separator("view.sep1"),
            new EditorRadiantMenuItemSpec(
                "view.grid_toggle", "Toggle World Grid", "editor_grid",
                "Shows or hides the world-space alignment reference grid.",
                EditorIconId.ActionGrid, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "view.snap_toggle", "Toggle Grid Snap", "editor_grid_snap",
                "Turns snapping to the alignment grid on or off while dragging.",
                EditorIconId.ActionSnap, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "view.grid_down", "Halve Grid Size", "editor_grid_snap_size -",
                "Steps the alignment grid down one power of two for finer edits.",
                EditorIconId.ActionGrid, FallbackShortcut: "["),
            new EditorRadiantMenuItemSpec(
                "view.grid_up", "Double Grid Size", "editor_grid_snap_size +",
                "Steps the alignment grid up one power of two for larger blockout moves.",
                EditorIconId.ActionGrid, FallbackShortcut: "]"),
            EditorRadiantMenuItemSpec.Separator("view.sep2"),
            new EditorRadiantMenuItemSpec(
                "view.hide", "Hide Selected", "editor_hide",
                "Temporarily hides the selected geometry so you can work behind it.",
                EditorIconId.ActionHide, FallbackShortcut: "H"),
            new EditorRadiantMenuItemSpec(
                "view.isolate", "Isolate Selected", "editor_hide unselected",
                "Hides everything except the current selection so you can focus on one area.",
                EditorIconId.ActionHide),
            new EditorRadiantMenuItemSpec(
                "view.show_all", "Show All Hidden", "editor_hide show",
                "Brings back every brush and group hidden during editing.",
                EditorIconId.ActionShowAll, FallbackShortcut: "Shift+H"),
            EditorRadiantMenuItemSpec.Separator("view.sep3"),
            new EditorRadiantMenuItemSpec(
                "view.wire", "Cycle Wireframe Opacity", "editor_wire",
                "Cycles orthographic wireframe brightness over textured geometry.",
                EditorIconId.ToolBrush),
            new EditorRadiantMenuItemSpec(
                "view.bsp", "Compare Original BSP", "editor_show_bsp",
                "Switches between your edited geometry and the original compiled BSP map.",
                EditorIconId.ToolNone, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "view.ghost", "Toggle Player Scale Ghost", "editor_player_ghost",
                "Shows a standing and crouching player-hull outline so you can judge corridor and doorway scale.",
                EditorIconId.ToolEntity, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "view.reach", "Toggle Ledge Reachability", "editor_reach_overlay",
                "Colours nearby ledges by whether a player can step, jump, or crouch-jump up to them.",
                EditorIconId.ToolMeasure, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "view.check_map", "Check Map Problems", "editor_check_map",
                "Opens the live Map Problems checklist for missing spawns, leaks, tall steps, and bad jump pads.",
                EditorIconId.StatusWarning),
        }),

        new EditorRadiantMenuSpec("filter", "Filter", new[]
        {
            new EditorRadiantMenuItemSpec(
                "filter.panel", "Toggle Filter Panel…", "editor_filter",
                "Opens or closes the visibility filter panel to toggle whole classes of map objects.",
                EditorIconId.ActionHide),
            EditorRadiantMenuItemSpec.Separator("filter.sep1"),
            new EditorRadiantMenuItemSpec(
                "filter.world", "Toggle Structural World Brushes", "editor_filter world",
                "Hides or shows structural worldspawn brushes without modifying the map.",
                EditorIconId.ToolBrush, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.detail", "Toggle Detail Brushes", "editor_filter detail",
                "Hides or shows detail brushes so structural sealing walls are easy to inspect.",
                EditorIconId.ToolBrush, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.curves", "Toggle Curves / Patches", "editor_filter curves",
                "Hides or shows bezier curve patches across all views.",
                EditorIconId.ToolPatch, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.entities", "Toggle Point Entities", "editor_filter entities",
                "Hides or shows spawns, pickups, and point entities.",
                EditorIconId.ToolEntity, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.lights", "Toggle Lights", "editor_filter lights",
                "Hides or shows light entity markers.",
                EditorIconId.ToolLight, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.triggers", "Toggle Triggers & Jump Pads", "editor_filter triggers",
                "Hides or shows trigger volumes, teleporters, and jump pads.",
                EditorIconId.ToolWaypoint, IsToggle: true),
            new EditorRadiantMenuItemSpec(
                "filter.blocks", "Toggle Block Layer", "editor_filter blocks",
                "Hides or shows block-grid cells placed in the Blocks workspace.",
                EditorIconId.WorkspaceBlocks, IsToggle: true),
            EditorRadiantMenuItemSpec.Separator("filter.sep2"),
            new EditorRadiantMenuItemSpec(
                "filter.all", "Show Everything (Reset Filters)", "editor_filter all",
                "Clears every active visibility filter so all object types are shown again.",
                EditorIconId.ActionShowAll),
        }),

        new EditorRadiantMenuSpec("modify", "Modify", new[]
        {
            new EditorRadiantMenuItemSpec(
                "modify.move", "Move Mode", "editor_mode Move",
                "Moves the current selection along grid or view axes.",
                EditorIconId.ModeMove, FallbackShortcut: "W"),
            new EditorRadiantMenuItemSpec(
                "modify.rotate", "Rotate Mode", "editor_mode Rotate",
                "Rotates the current selection around its center.",
                EditorIconId.ModeRotate, FallbackShortcut: "R"),
            new EditorRadiantMenuItemSpec(
                "modify.scale", "Scale Mode", "editor_mode Scale",
                "Scales the current selection around its center.",
                EditorIconId.ModeScale, FallbackShortcut: "Q"),
            EditorRadiantMenuItemSpec.Separator("modify.sep1"),
            new EditorRadiantMenuItemSpec(
                "modify.mirror_x", "Mirror X (Left-Right)", "editor_mirror x",
                "Flips the selection left-to-right across the X axis about its center.",
                EditorIconId.ModeScale),
            new EditorRadiantMenuItemSpec(
                "modify.mirror_y", "Mirror Y (Front-Back)", "editor_mirror y",
                "Flips the selection front-to-back across the Y axis about its center.",
                EditorIconId.ModeScale),
            new EditorRadiantMenuItemSpec(
                "modify.mirror_z", "Mirror Z (Up-Down)", "editor_mirror z",
                "Flips the selection upside down across the Z axis about its center.",
                EditorIconId.ModeScale),
            new EditorRadiantMenuItemSpec(
                "modify.turn90_cw", "Turn 90° Clockwise", "editor_turn90 z cw",
                "Rotates the selection 90 degrees clockwise around the vertical Z axis.",
                EditorIconId.ModeRotate),
            new EditorRadiantMenuItemSpec(
                "modify.turn90_ccw", "Turn 90° Counter-Clockwise", "editor_turn90 z ccw",
                "Rotates the selection 90 degrees counter-clockwise around the vertical Z axis.",
                EditorIconId.ModeRotate),
            EditorRadiantMenuItemSpec.Separator("modify.sep2"),
            new EditorRadiantMenuItemSpec(
                "modify.drop_floor", "Drop to Floor", "editor_drop_floor",
                "Drops selected objects straight down until their bottom rests cleanly on the surface below.",
                EditorIconId.ChevronDown),
            new EditorRadiantMenuItemSpec(
                "modify.align_x_center", "Align Centers on X", "editor_align x center",
                "Lines up the X centers of all selected objects to match their shared middle.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "modify.align_y_center", "Align Centers on Y", "editor_align y center",
                "Lines up the Y centers of all selected objects to match their shared middle.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "modify.align_z_min", "Align Bottoms on Z", "editor_align z min",
                "Lines up the lowest Z faces of all selected objects to the same floor height.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "modify.distribute_x", "Distribute Evenly on X", "editor_distribute x",
                "Spaces three or more selected objects evenly between the leftmost and rightmost items.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "modify.distribute_y", "Distribute Evenly on Y", "editor_distribute y",
                "Spaces three or more selected objects evenly along the Y axis.",
                EditorIconId.ActionGrid),
            EditorRadiantMenuItemSpec.Separator("modify.sep3"),
            new EditorRadiantMenuItemSpec(
                "modify.snap_grid", "Snap Vertices to Grid", "editor_snap_grid",
                "Quantizes selected brush corners onto the current alignment grid.",
                EditorIconId.ActionSnap),
            new EditorRadiantMenuItemSpec(
                "modify.extrude", "Extrude Face", "editor_extrude",
                "Pulls the selected face outward by one grid step to create a connected brush.",
                EditorIconId.ToolFace),
            new EditorRadiantMenuItemSpec(
                "modify.bevel", "Bevel Edge", "editor_bevel",
                "Chamfers the selected brush edge by one grid step.",
                EditorIconId.ToolEdge),
        }),

        new EditorRadiantMenuSpec("brush", "Brush", new[]
        {
            new EditorRadiantMenuItemSpec(
                "brush.create_box", "Create Box Brush", "editor_brush_create",
                "Creates a new solid grid-sized box brush at the current focus point.",
                EditorIconId.ToolBrush),
            new EditorRadiantMenuItemSpec(
                "brush.shape_builder", "Shape Builder…", "editor_shape",
                "Opens the interactive Shape Builder for stairs, ramps, arches, cylinders, domes, and doorways.",
                EditorIconId.ModeCreate),
            EditorRadiantMenuItemSpec.Separator("brush.sep1"),
            new EditorRadiantMenuItemSpec(
                "brush.hollow", "Hollow Out (Inward)", "editor_csg hollow",
                "Turns each selected solid brush into six thin walls keeping the outer footprint fixed.",
                EditorIconId.ToolBrush),
            new EditorRadiantMenuItemSpec(
                "brush.room", "Make Hollow Room (Outward)", "editor_csg room",
                "Wraps walls outside each selected brush so the interior keeps the exact original dimensions.",
                EditorIconId.ToolBrush),
            new EditorRadiantMenuItemSpec(
                "brush.subtract", "CSG Subtract (Carve)", "editor_csg subtract",
                "Carves the selected brush volume out of every overlapping brush around it.",
                EditorIconId.ToolClip, FallbackShortcut: "Shift+U"),
            new EditorRadiantMenuItemSpec(
                "brush.merge", "CSG Merge", "editor_csg merge",
                "Combines selected brushes into one convex brush when their union is convex.",
                EditorIconId.ToolBrush, FallbackShortcut: "Ctrl+U"),
            EditorRadiantMenuItemSpec.Separator("brush.sep2"),
            new EditorRadiantMenuItemSpec(
                "brush.clip", "Clip / Slice Tool", "editor_tool Clip",
                "Places two or three points to slice selected brushes cleanly along a cut plane.",
                EditorIconId.ToolClip, FallbackShortcut: "X"),
            new EditorRadiantMenuItemSpec(
                "brush.face", "Face Tool", "editor_tool Face",
                "Pushes, extrudes, and edits individual brush faces.",
                EditorIconId.ToolFace, FallbackShortcut: "F"),
            new EditorRadiantMenuItemSpec(
                "brush.edge", "Edge Tool", "editor_tool Edge",
                "Drags or bevels individual brush edges while keeping solids convex.",
                EditorIconId.ToolEdge, FallbackShortcut: "E"),
            new EditorRadiantMenuItemSpec(
                "brush.vertex", "Vertex Tool", "editor_tool Vertex",
                "Moves individual brush corner vertices while automatically refitting adjacent planes.",
                EditorIconId.ToolVertex, FallbackShortcut: "V"),
            EditorRadiantMenuItemSpec.Separator("brush.sep3"),
            new EditorRadiantMenuItemSpec(
                "brush.select_touching", "Select Touching Brushes", "editor_select_touching",
                "Selects every brush overlapping or touching the current brush's bounding volume.",
                EditorIconId.ToolSelect),
            new EditorRadiantMenuItemSpec(
                "brush.select_inside", "Select Complete Inside", "editor_select_inside",
                "Selects every brush completely enclosed inside the current brush's bounds.",
                EditorIconId.ToolSelect),
            new EditorRadiantMenuItemSpec(
                "brush.select_material", "Select by Same Material", "editor_select_material",
                "Selects all brushes using the same material as the current selection.",
                EditorIconId.ToolShader),
            new EditorRadiantMenuItemSpec(
                "brush.select_class", "Select by Entity Class", "editor_select_class",
                "Selects every entity sharing the selected entity's classname.",
                EditorIconId.ToolEntity),
        }),

        new EditorRadiantMenuSpec("curve", "Curve", new[]
        {
            new EditorRadiantMenuItemSpec(
                "curve.tool", "Curve / Patch Tool", "editor_tool Patch",
                "Selects and moves quadratic bezier patch control points.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.palette", "Create Patch Palette…", "editor_patch palette",
                "Opens the curve patch creator listing all patch primitives and grid sizes.",
                EditorIconId.ModeCreate),
            new EditorRadiantMenuItemSpec(
                "curve.modify", "Modify Selected Patch…", "editor_patch modify",
                "Opens patch matrix tools (invert, transpose, redisperse, insert/remove rows and columns).",
                EditorIconId.ActionSettings),
            EditorRadiantMenuItemSpec.Separator("curve.sep1"),
            new EditorRadiantMenuItemSpec(
                "curve.simple_mesh", "Simple Patch Mesh (3×3)", "editor_patch create SimpleMesh",
                "Creates a flat 3×3 bezier patch mesh inside the selected brush or at the crosshair.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.bevel", "Bevel Curve", "editor_patch create Bevel",
                "Creates a 90-degree curved corner bevel patch.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.endcap", "End Cap Arch", "editor_patch create EndCap",
                "Creates a curved arch end-cap patch for closing vaulted ceilings or tunnels.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.cylinder", "Cylinder Curve", "editor_patch create Cylinder",
                "Creates a smooth cylindrical column or pipe patch.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.cone", "Cone Curve", "editor_patch create Cone",
                "Creates a tapered conical bezier patch.",
                EditorIconId.ToolPatch),
            new EditorRadiantMenuItemSpec(
                "curve.sphere", "Sphere / Dome Curve", "editor_patch create Sphere",
                "Creates a spherical dome patch mesh.",
                EditorIconId.ToolPatch),
            EditorRadiantMenuItemSpec.Separator("curve.sep2"),
            new EditorRadiantMenuItemSpec(
                "curve.invert", "Invert Curve Facing", "editor_patch invert",
                "Flips which side of the selected bezier patch is visible.",
                EditorIconId.ModeRotate),
            new EditorRadiantMenuItemSpec(
                "curve.transpose", "Transpose Rows & Columns", "editor_patch transpose",
                "Swaps the row and column axes of the selected patch grid.",
                EditorIconId.ModeRotate),
            new EditorRadiantMenuItemSpec(
                "curve.insert_cols", "Subdivide Columns", "editor_patch insertcolumns",
                "Adds extra control columns to the selected curve for finer shaping.",
                EditorIconId.ModeCreate),
            new EditorRadiantMenuItemSpec(
                "curve.insert_rows", "Subdivide Rows", "editor_patch insertrows",
                "Adds extra control rows to the selected curve for finer shaping.",
                EditorIconId.ModeCreate),
        }),

        new EditorRadiantMenuSpec("textures", "Textures", new[]
        {
            new EditorRadiantMenuItemSpec(
                "textures.surface", "Surface Inspector", "editor_shader",
                "Focuses surface alignment controls (shift, scale, rotation, fit, and layers).",
                EditorIconId.ToolShader, FallbackShortcut: "S"),
            new EditorRadiantMenuItemSpec(
                "textures.browser", "Texture Browser", "editor_shader browse",
                "Opens the thumbnail texture browser grouped by texture set.",
                EditorIconId.ToolShader, FallbackShortcut: "T"),
            new EditorRadiantMenuItemSpec(
                "textures.flags", "Surface & Content Flags…", "editor_shader flags",
                "Toggles Q3 surface and content flags (nodraw, sky, slick, ladder, nonsolid, playerclip).",
                EditorIconId.ActionSettings),
            EditorRadiantMenuItemSpec.Separator("textures.sep1"),
            new EditorRadiantMenuItemSpec(
                "textures.pick", "Pick Surface Texture", "editor_shader pick",
                "Samples the material from the aimed or selected face into the eyedropper.",
                EditorIconId.ToolShader),
            new EditorRadiantMenuItemSpec(
                "textures.apply", "Apply Picked Texture", "editor_shader apply",
                "Paints the eyedropper material onto the selected faces.",
                EditorIconId.ToolShader),
            new EditorRadiantMenuItemSpec(
                "textures.copy", "Copy Texture & Alignment", "editor_tex_copy",
                "Copies a face's material, UV alignment, rotation, scale, and layer stack.",
                EditorIconId.ActionCopy),
            new EditorRadiantMenuItemSpec(
                "textures.paste", "Paste Texture & Alignment", "editor_tex_paste",
                "Pastes the copied material and UV projection seamlessly onto selected faces.",
                EditorIconId.ModePaste),
            EditorRadiantMenuItemSpec.Separator("textures.sep2"),
            new EditorRadiantMenuItemSpec(
                "textures.fit", "Fit 1×1 to Face", "editor_tex_fit 1 1",
                "Scales and aligns the texture so one exact tile spans the selected face.",
                EditorIconId.ActionSnap),
            new EditorRadiantMenuItemSpec(
                "textures.align_edge", "Align Texture to Edge", "editor_tex_align_edge 0",
                "Rotates and anchors the texture cleanly along the face's polygon edge.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "textures.axial", "Reset to Axial Projection", "editor_shader axial",
                "Resets texture UVs to clean world-axis alignment with zero shift and rotation.",
                EditorIconId.ActionGrid),
            new EditorRadiantMenuItemSpec(
                "textures.natural", "Reset to Natural Scale", "editor_shader natural",
                "Restores default 64u scale while preserving the texture's current rotation angle.",
                EditorIconId.ModeScale),
            EditorRadiantMenuItemSpec.Separator("textures.sep3"),
            new EditorRadiantMenuItemSpec(
                "textures.hide_unseen", "Hide Unseen Buried Faces (Caulk)", "editor_hide_unseen",
                "Marks completely buried faces between solid brushes as common/caulk to reduce draw cost.",
                EditorIconId.ActionHide),
            new EditorRadiantMenuItemSpec(
                "textures.find_replace", "Find & Replace Textures…", "editor_find_replace textures",
                "Swaps one texture path for another across the map, visible geometry, or selection.",
                EditorIconId.ActionSearch),
            new EditorRadiantMenuItemSpec(
                "textures.paint", "Paint Blend Layers", "editor_tool Paint",
                "Switches to the blend-weight brush to paint grime, moss, or trim layers onto faces.",
                EditorIconId.ToolPaint),
        }),

        new EditorRadiantMenuSpec("help", "Help", new[]
        {
            new EditorRadiantMenuItemSpec(
                "help.finder", "Command Finder…", "editor_find",
                "Searches every editor tool, command, and setting and lets you bind keys on the spot.",
                EditorIconId.ActionSearch, FallbackShortcut: "F1"),
            new EditorRadiantMenuItemSpec(
                "help.tour", "Replay First-Run Tour", "editor_tour replay",
                "Walks through the core map-editor controls step by step.",
                EditorIconId.StatusOk),
            new EditorRadiantMenuItemSpec(
                "help.hints_reset", "Reset Learned Hints", "editor_hints_reset",
                "Shows all contextual input hints again from scratch.",
                EditorIconId.ActionUndo),
            EditorRadiantMenuItemSpec.Separator("help.sep1"),
            new EditorRadiantMenuItemSpec(
                "help.bind_conflicts", "Check Keybind Conflicts", "editor_bind conflicts",
                "Audits all workspace keybind layers for duplicate or colliding bindings.",
                EditorIconId.StatusWarning),
            new EditorRadiantMenuItemSpec(
                "help.check_map", "Run Map Checker", "editor_check_map refresh",
                "Scans the map immediately for leaks, missing spawns, narrow doors, and stuck items.",
                EditorIconId.StatusWarning),
            new EditorRadiantMenuItemSpec(
                "help.settings", "Editor Settings & Keys…", "editor_settings controls",
                "Opens the Controls & Keys settings page to inspect or customize NetRadiant shortcuts.",
                EditorIconId.ActionSettings, FallbackShortcut: "F10"),
        }),
    };

    private static EditorRadiantToolbarButtonSpec[] BuildToolbar() => new[]
    {
        // ---- File (3) ----
        new EditorRadiantToolbarButtonSpec("tb.new", "File", EditorIconId.ModeCreate, "New", "editor_shape hollow_room", "", "Starts a new hollow room via Shape Builder so you can block out a fresh space."),
        new EditorRadiantToolbarButtonSpec("tb.open", "File", EditorIconId.ActionSearch, "Open", "editor_prefab list", "", "Lists saved prefabs and opens map navigation tools."),
        new EditorRadiantToolbarButtonSpec("tb.save", "File", EditorIconId.ActionSave, "Save", "editor_save", "Ctrl+S", "Saves the current .vmap document to disk."),

        // ---- History (2) ----
        new EditorRadiantToolbarButtonSpec("tb.undo", "History", EditorIconId.ActionUndo, "Undo", "editor_undo", "Ctrl+Z", "Undoes the most recent edit or selection step."),
        new EditorRadiantToolbarButtonSpec("tb.redo", "History", EditorIconId.ActionRedo, "Redo", "editor_redo", "Ctrl+Y", "Re-applies the last undone edit or selection step."),

        // ---- Clipboard (3) ----
        new EditorRadiantToolbarButtonSpec("tb.cut", "Clipboard", EditorIconId.ActionDelete, "Cut", "editor_select copy; editor_select delete", "Ctrl+X", "Copies the current selection to the clipboard and deletes it from the map."),
        new EditorRadiantToolbarButtonSpec("tb.copy", "Clipboard", EditorIconId.ActionCopy, "Copy", "editor_select copy", "Ctrl+C", "Copies the current selection to the clipboard."),
        new EditorRadiantToolbarButtonSpec("tb.paste", "Clipboard", EditorIconId.ModePaste, "Paste", "editor_select paste", "Ctrl+V", "Enters paste mode to place copied brushes, patches, or entities."),

        // ---- Tools & Transform (7) ----
        new EditorRadiantToolbarButtonSpec("tb.select", "Tools", EditorIconId.ToolSelect, "Select", "editor_tool Select", "Shift+LMB", "Selects brushes, faces, patches, and entities.", ActiveForTool: EditorTool.Select),
        new EditorRadiantToolbarButtonSpec("tb.move", "Tools", EditorIconId.ModeMove, "Move", "editor_mode Move", "W", "Moves the selected brushes, patches, or entities along view or world axes.", ActiveForMode: ToolMode.Move),
        new EditorRadiantToolbarButtonSpec("tb.rotate", "Tools", EditorIconId.ModeRotate, "Rotate", "editor_mode Rotate", "R", "Rotates the selection around its bounding-box center.", ActiveForMode: ToolMode.Rotate),
        new EditorRadiantToolbarButtonSpec("tb.scale", "Tools", EditorIconId.ModeScale, "Scale", "editor_mode Scale", "Q", "Scales the selection uniformly or along an axis.", ActiveForMode: ToolMode.Scale),
        new EditorRadiantToolbarButtonSpec("tb.clip", "Tools", EditorIconId.ToolClip, "Clip", "editor_tool Clip", "X", "Slices selected brushes along a two-point or three-point cut plane.", ActiveForTool: EditorTool.Clip),
        new EditorRadiantToolbarButtonSpec("tb.edge", "Tools", EditorIconId.ToolEdge, "Edge", "editor_tool Edge", "E", "Drags or bevels individual brush edges while keeping solids convex.", ActiveForTool: EditorTool.Edge),
        new EditorRadiantToolbarButtonSpec("tb.vertex", "Tools", EditorIconId.ToolVertex, "Vertex", "editor_tool Vertex", "V", "Moves individual brush corner vertices and refits neighboring planes.", ActiveForTool: EditorTool.Vertex),

        // ---- Brush & CSG (4) ----
        new EditorRadiantToolbarButtonSpec("tb.box", "Brush", EditorIconId.ToolBrush, "Box", "editor_brush_create", "", "Creates a new grid-sized solid box brush at the focus point."),
        new EditorRadiantToolbarButtonSpec("tb.hollow", "Brush", EditorIconId.ToolFace, "Hollow", "editor_csg hollow", "", "Hollows out each selected solid brush into six walls."),
        new EditorRadiantToolbarButtonSpec("tb.subtract", "Brush", EditorIconId.ToolClip, "Subtract", "editor_csg subtract", "Shift+U", "Carves the selected brush out of all intersecting brushes (CSG Subtract)."),
        new EditorRadiantToolbarButtonSpec("tb.merge", "Brush", EditorIconId.ToolBrush, "Merge", "editor_csg merge", "Ctrl+U", "Merges selected convex brushes into a single solid brush (CSG Merge)."),

        // ---- Arrange (7) ----
        new EditorRadiantToolbarButtonSpec("tb.mirror_x", "Arrange", EditorIconId.ModeScale, "Mirror X", "editor_mirror x", "", "Flips the selection left-to-right about its center."),
        new EditorRadiantToolbarButtonSpec("tb.mirror_y", "Arrange", EditorIconId.ModeScale, "Mirror Y", "editor_mirror y", "", "Flips the selection front-to-back about its center."),
        new EditorRadiantToolbarButtonSpec("tb.mirror_z", "Arrange", EditorIconId.ModeScale, "Mirror Z", "editor_mirror z", "", "Flips the selection upside down about its center."),
        new EditorRadiantToolbarButtonSpec("tb.turn90", "Arrange", EditorIconId.ModeRotate, "Turn 90°", "editor_turn90 z cw", "", "Turns the selection 90 degrees clockwise around the vertical Z axis."),
        new EditorRadiantToolbarButtonSpec("tb.drop_floor", "Arrange", EditorIconId.ChevronDown, "Drop", "editor_drop_floor", "", "Drops the selection straight down until it rests cleanly on the floor below."),
        new EditorRadiantToolbarButtonSpec("tb.align", "Arrange", EditorIconId.ActionGrid, "Align", "editor_align x center", "", "Aligns selected objects to their shared center along X."),
        new EditorRadiantToolbarButtonSpec("tb.distribute", "Arrange", EditorIconId.ActionGrid, "Distribute", "editor_distribute x", "", "Spaces three or more selected objects evenly along X."),

        // ---- Grid (2) ----
        new EditorRadiantToolbarButtonSpec("tb.grid_down", "Grid", EditorIconId.ActionGrid, "Grid -", "editor_grid_snap_size -", "[", "Halves the alignment grid size for finer placement."),
        new EditorRadiantToolbarButtonSpec("tb.grid_up", "Grid", EditorIconId.ActionGrid, "Grid +", "editor_grid_snap_size +", "]", "Doubles the alignment grid size for larger blockout steps."),

        // ---- Create (4) ----
        new EditorRadiantToolbarButtonSpec("tb.entity", "Create", EditorIconId.ToolEntity, "Entity", "editor_tool Entity", "N", "Switches to the Entity tool and opens entity properties.", ActiveForTool: EditorTool.Entity),
        new EditorRadiantToolbarButtonSpec("tb.light", "Create", EditorIconId.ToolLight, "Light", "editor_tool Light", "", "Switches to the Light tool to place and tune point or spot lights.", ActiveForTool: EditorTool.Light),
        new EditorRadiantToolbarButtonSpec("tb.patch", "Create", EditorIconId.ToolPatch, "Patch", "editor_patch palette", "", "Opens the curve patch creator for meshes, bevels, arches, cylinders, and domes.", ActiveForTool: EditorTool.Patch),
        new EditorRadiantToolbarButtonSpec("tb.shapes", "Create", EditorIconId.ModeCreate, "Shapes", "editor_shape", "", "Opens the parametric Shape Builder for ramps, stairs, arches, rooms, and doorways."),

        // ---- Inspect & Utility (4) ----
        new EditorRadiantToolbarButtonSpec("tb.filter", "Inspect", EditorIconId.ActionHide, "Filter", "editor_filter", "", "Toggles the visibility filter panel to show or hide object categories."),
        new EditorRadiantToolbarButtonSpec("tb.check_map", "Inspect", EditorIconId.StatusWarning, "Check Map", "editor_check_map", "", "Opens the live Map Problems checklist for spawns, leaks, steps, and jump pads."),
        new EditorRadiantToolbarButtonSpec("tb.hide_unseen", "Inspect", EditorIconId.ActionHide, "Hide Unseen", "editor_hide_unseen", "", "Marks completely buried solid brush faces as common/caulk to save draw cost."),
        new EditorRadiantToolbarButtonSpec("tb.settings", "Inspect", EditorIconId.ActionSettings, "Settings", "editor_settings", "F10", "Opens the unified Map Editor Settings dialog."),
    };
}

// =================================================================================================
//  R5 — Entity List & Plain-Language Entity Panel Model
// =================================================================================================

/// <summary>Plain-language entity list categories shown in the Radiant Entity Panel (backlog R5).</summary>
public enum EditorEntityCategory
{
    Spawns,
    ItemsAndWeapons,
    Lights,
    TriggersAndJumpPads,
    Architecture,
    Other,
}

/// <summary>Entity display naming style matching <c>cl_editor_entity_labels</c> (<c>plain</c>/<c>technical</c>/<c>both</c>).</summary>
public enum EditorEntityLabelStyle
{
    Plain,
    Technical,
    Both,
}

/// <summary>One row in the grouped searchable Radiant Entity List (backlog R5).</summary>
public sealed record EditorEntityListEntry(
    int EntityId,
    string ClassName,
    string PlainClassName,
    string DisplayLabel,
    string TargetName,
    EditorEntityCategory Category,
    string CategoryLabel,
    bool IsBrushEntity,
    Vector3 WorldPos,
    Vector3 FocusTargetPos,
    EditorIconId Icon);

/// <summary>One editable (or read-only) entity spawn-key row in the Radiant Entity Inspector (backlog R5).</summary>
public sealed record EditorEntityPropertyRow(
    string RawKey,
    string PlainLabel,
    string DisplayLabel,
    string Value,
    string Help,
    EntityKeyKind Kind,
    bool IsSet,
    bool IsReadOnly,
    bool IsMixed);

/// <summary>One spawnflag toggle row in the Radiant Entity Inspector (backlog R5).</summary>
public sealed record EditorEntityFlagRow(
    string Name,
    int Bit,
    int BitValue,
    bool IsEnabled,
    bool IsMixed,
    string Help);

/// <summary>Complete inspection snapshot for one or more selected entities (backlog R5).</summary>
public sealed record EditorEntityInspectorData(
    bool HasSelection,
    int EntityCount,
    int PrimaryEntityId,
    string PrimaryClassName,
    string PlainClassName,
    string HeaderDisplay,
    string Description,
    bool IsBrushEntity,
    IReadOnlyList<int> SelectedEntityIds,
    IReadOnlyList<EditorEntityPropertyRow> Properties,
    IReadOnlyList<EditorEntityFlagRow> Flags)
{
    public static readonly EditorEntityInspectorData Empty = new(
        HasSelection: false,
        EntityCount: 0,
        PrimaryEntityId: 0,
        PrimaryClassName: string.Empty,
        PlainClassName: string.Empty,
        HeaderDisplay: "No entity selected",
        Description: "Click an entity in the list or viewport to inspect and edit its plain-language properties.",
        IsBrushEntity: false,
        SelectedEntityIds: Array.Empty<int>(),
        Properties: Array.Empty<EditorEntityPropertyRow>(),
        Flags: Array.Empty<EditorEntityFlagRow>());
}

/// <summary>
/// Pure Godot-free model for the Radiant Entity List and Plain-Language Entity Panel (backlog R5).
/// Translates Quake/Xonotic classnames and spawn keys into plain English shown beside their raw names,
/// groups entities cleanly, filters by search query, and produces single undoable edit/delete/spawn ops.
/// </summary>
public static class EditorEntityCatalogModel
{
    /// <summary>Ordered list of all six Radiant Entity List categories.</summary>
    public static readonly IReadOnlyList<EditorEntityCategory> AllCategories = new[]
    {
        EditorEntityCategory.Spawns,
        EditorEntityCategory.ItemsAndWeapons,
        EditorEntityCategory.Lights,
        EditorEntityCategory.TriggersAndJumpPads,
        EditorEntityCategory.Architecture,
        EditorEntityCategory.Other,
    };

    private static readonly Dictionary<string, string> PlainClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["worldspawn"] = "Map World Settings",
        ["info_player_deathmatch"] = "Deathmatch Spawn",
        ["info_player_start"] = "Player Spawn",
        ["info_player_team1"] = "Red Team Spawn",
        ["info_player_team2"] = "Blue Team Spawn",
        ["info_player_team3"] = "Yellow Team Spawn",
        ["info_player_team4"] = "Pink Team Spawn",
        ["info_player_intermission"] = "Intermission Camera",
        ["info_notnull"] = "Target Marker",
        ["info_null"] = "Spotlight Aim Target",
        ["target_position"] = "Target Position",
        ["target_teleporter"] = "Teleporter Destination",
        ["target_speaker"] = "Sound Emitter",
        ["target_push"] = "Jump Pad Target",
        ["target_relay"] = "Signal Relay",
        ["target_delay"] = "Delayed Relay",
        ["light"] = "Point Light",
        ["lightjunior"] = "Dynamic Grid Light",
        ["trigger_push"] = "Jump Pad",
        ["trigger_teleport"] = "Teleporter",
        ["trigger_hurt"] = "Hazard Zone",
        ["trigger_multiple"] = "Repeatable Trigger",
        ["trigger_once"] = "One-Shot Trigger",
        ["trigger_relay"] = "Trigger Relay",
        ["trigger_impulse"] = "Impulse Booster",
        ["trigger_swamp"] = "Swamp Slow Zone",
        ["func_door"] = "Sliding Door",
        ["func_door_rotating"] = "Swinging Door",
        ["func_plat"] = "Elevator Platform",
        ["func_button"] = "Push Button",
        ["func_train"] = "Moving Platform",
        ["func_rotating"] = "Rotating Brush",
        ["func_bobbing"] = "Bobbing Brush",
        ["func_pendulum"] = "Swinging Pendulum",
        ["func_illusionary"] = "Non-Solid Brush",
        ["func_wall"] = "Toggleable Wall",
        ["func_ladder"] = "Climbable Ladder",
        ["func_breakable"] = "Breakable Brush",
        ["item_health_small"] = "Small Health",
        ["item_health_medium"] = "Medium Health",
        ["item_health_big"] = "Big Health",
        ["item_health_mega"] = "Mega Health",
        ["item_armor_small"] = "Armor Shard",
        ["item_armor_medium"] = "Medium Armor",
        ["item_armor_big"] = "Big Armor",
        ["item_armor_mega"] = "Mega Armor",
        ["item_strength"] = "Strength Powerup",
        ["item_shield"] = "Shield Powerup",
        ["item_invincible"] = "Shield Powerup",
        ["item_flag_team1"] = "Red Flag",
        ["item_flag_team2"] = "Blue Flag",
        ["item_flag_team3"] = "Yellow Flag",
        ["item_flag_team4"] = "Pink Flag",
        ["item_bullets"] = "Bullets Ammo",
        ["item_cells"] = "Cells Ammo",
        ["item_rockets"] = "Rockets Ammo",
        ["item_shells"] = "Shells Ammo",
        ["misc_model"] = "Static Map Model",
        ["misc_teleporter_dest"] = "Teleporter Destination",
    };

    private static readonly Dictionary<string, string> PlainKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["classname"] = "Entity type",
        ["origin"] = "Position X Y Z",
        ["angle"] = "Facing angle",
        ["angles"] = "Pitch Yaw Roll",
        ["target"] = "Aim target",
        ["targetname"] = "Target name",
        ["light"] = "Light brightness",
        ["_color"] = "Color RGB",
        ["color"] = "Color RGB",
        ["radius"] = "Spotlight radius",
        ["wait"] = "Wait before closing",
        ["speed"] = "Push speed",
        ["dmg"] = "Damage",
        ["lip"] = "Remaining lip",
        ["height"] = "Travel height",
        ["delay"] = "Trigger delay",
        ["respawntime"] = "Respawn time",
        ["respawntimejitter"] = "Respawn jitter",
        ["message"] = "HUD message",
        ["noise"] = "Sound file",
        ["model"] = "Model path",
        ["modelscale"] = "Model scale",
        ["scale"] = "Scale",
        ["spawnflags"] = "Option flags",
        ["count"] = "Count",
        ["team"] = "Team number",
        ["gametypefilter"] = "Gametype filter",
        ["notteam"] = "Hide in team modes",
        ["notfree"] = "Hide in free-for-all",
        ["_ambient"] = "Ambient brightness",
        ["_minlight"] = "Minimum light",
        ["_sun"] = "Acts as sunlight",
        ["fade"] = "Falloff rate",
        ["volume"] = "Sound volume",
        ["attenuation"] = "Sound falloff",
        ["health"] = "Health",
        ["push"] = "Push strength",
    };

    /// <summary>Human-readable label for a category heading.</summary>
    public static string CategoryLabel(EditorEntityCategory category) => category switch
    {
        EditorEntityCategory.Spawns => "Spawns",
        EditorEntityCategory.ItemsAndWeapons => "Items & Weapons",
        EditorEntityCategory.Lights => "Lights",
        EditorEntityCategory.TriggersAndJumpPads => "Triggers & Jump Pads",
        EditorEntityCategory.Architecture => "Architecture / Brush Entities",
        _ => "Other",
    };

    /// <summary>Parse <c>cl_editor_entity_labels</c> (<c>plain</c>, <c>technical</c>, or <c>both</c>).</summary>
    public static EditorEntityLabelStyle ParseLabelStyle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EditorEntityLabelStyle.Both;

        return raw.Trim().ToLowerInvariant() switch
        {
            "plain" => EditorEntityLabelStyle.Plain,
            "technical" or "raw" => EditorEntityLabelStyle.Technical,
            _ => EditorEntityLabelStyle.Both,
        };
    }

    /// <summary>Classify an entity into one of the six Radiant Entity List categories.</summary>
    public static EditorEntityCategory Categorize(string? className, bool isBrushEntity = false)
    {
        string cls = className?.Trim() ?? string.Empty;
        if (cls.Length == 0)
            return isBrushEntity ? EditorEntityCategory.Architecture : EditorEntityCategory.Other;

        if (cls.StartsWith("info_player", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("spawn", StringComparison.OrdinalIgnoreCase)
               && !cls.Equals("worldspawn", StringComparison.OrdinalIgnoreCase))
        {
            return EditorEntityCategory.Spawns;
        }

        if (cls.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase))
        {
            return EditorEntityCategory.ItemsAndWeapons;
        }

        if (cls.Equals("light", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("light", StringComparison.OrdinalIgnoreCase))
        {
            return EditorEntityCategory.Lights;
        }

        if (cls.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("target_push", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("target_teleporter", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("misc_teleporter_dest", StringComparison.OrdinalIgnoreCase))
        {
            return EditorEntityCategory.TriggersAndJumpPads;
        }

        if (isBrushEntity
            || cls.StartsWith("func_", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("worldspawn", StringComparison.OrdinalIgnoreCase))
        {
            return EditorEntityCategory.Architecture;
        }

        return EditorEntityCategory.Other;
    }

    /// <summary>Translate a raw Quake/Xonotic classname into a plain-English label.</summary>
    public static string TranslateClassName(string? className)
    {
        string cls = className?.Trim() ?? string.Empty;
        if (cls.Length == 0)
            return "Unknown Entity";

        if (PlainClassNames.TryGetValue(cls, out string? known))
            return known;

        if (cls.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) && cls.Length > 7)
            return $"{HumanizeIdentifier(cls[7..])} Pickup";

        if (cls.StartsWith("item_", StringComparison.OrdinalIgnoreCase) && cls.Length > 5)
            return HumanizeIdentifier(cls[5..]);

        if (cls.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase) && cls.Length > 8)
            return $"{HumanizeIdentifier(cls[8..])} Trigger";

        if (cls.StartsWith("func_", StringComparison.OrdinalIgnoreCase) && cls.Length > 5)
            return HumanizeIdentifier(cls[5..]);

        if (cls.StartsWith("target_", StringComparison.OrdinalIgnoreCase) && cls.Length > 7)
            return $"{HumanizeIdentifier(cls[7..])} Target";

        if (cls.StartsWith("info_", StringComparison.OrdinalIgnoreCase) && cls.Length > 5)
            return HumanizeIdentifier(cls[5..]);

        return HumanizeIdentifier(cls);
    }

    /// <summary>
    /// Format a classname with the requested label style. In <see cref="EditorEntityLabelStyle.Both"/> (default),
    /// shows plain English beside the raw classname, e.g. <c>"Deathmatch Spawn (info_player_deathmatch)"</c>.
    /// </summary>
    public static string FormatClassDisplay(string? className, EditorEntityLabelStyle style = EditorEntityLabelStyle.Both)
    {
        string raw = className?.Trim() ?? string.Empty;
        if (raw.Length == 0)
            return "Unknown Entity";

        string plain = TranslateClassName(raw);
        return style switch
        {
            EditorEntityLabelStyle.Plain => plain,
            EditorEntityLabelStyle.Technical => raw,
            _ => $"{plain} ({raw})",
        };
    }

    /// <summary>Translate a raw spawn key into a plain-English label, consulting <paramref name="keyDef"/> when available.</summary>
    public static string TranslateKeyName(string? rawKey, EntityKeyDef? keyDef = null)
    {
        string key = rawKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
            return string.Empty;

        if (PlainKeyNames.TryGetValue(key, out string? known))
            return known;

        if (keyDef is not null
            && !string.IsNullOrWhiteSpace(keyDef.Name)
            && !string.Equals(keyDef.Name.Trim(), key, StringComparison.OrdinalIgnoreCase))
        {
            return keyDef.Name.Trim();
        }

        return HumanizeIdentifier(key.TrimStart('_'));
    }

    /// <summary>
    /// Format a spawn key with the requested label style. In <see cref="EditorEntityLabelStyle.Both"/> (default),
    /// shows plain English beside the raw key name, e.g. <c>"Wait before closing (wait)"</c>.
    /// </summary>
    public static string FormatKeyDisplay(
        string? rawKey,
        EntityKeyDef? keyDef = null,
        EditorEntityLabelStyle style = EditorEntityLabelStyle.Both)
    {
        string raw = rawKey?.Trim() ?? string.Empty;
        if (raw.Length == 0)
            return string.Empty;

        string plain = TranslateKeyName(raw, keyDef);
        return style switch
        {
            EditorEntityLabelStyle.Plain => plain,
            EditorEntityLabelStyle.Technical => raw,
            _ => $"{plain} ({raw})",
        };
    }

    /// <summary>
    /// Build a grouped, searchable list of map entities ready for the Radiant Entity List tab.
    /// Entries are ordered by category, then plain label, then targetname, then entity id.
    /// </summary>
    public static List<EditorEntityListEntry> BuildEntityList(
        VmapDocument? doc,
        EntityDefs? defs = null,
        string? searchQuery = null,
        EditorEntityCategory? categoryFilter = null,
        EditorEntityLabelStyle labelStyle = EditorEntityLabelStyle.Both,
        bool includeWorldspawn = false)
    {
        var results = new List<EditorEntityListEntry>();
        if (doc is null || doc.Entities.Count == 0)
            return results;

        string[] tokens = SplitQueryTokens(searchQuery);

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity ent = doc.Entities[i];
            if (!includeWorldspawn && string.Equals(ent.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isBrush = ent.IsBrushEntity || (defs?.Get(ent.ClassName)?.IsBrushEntity ?? false);
            EditorEntityCategory category = Categorize(ent.ClassName, isBrush);
            if (categoryFilter.HasValue && category != categoryFilter.Value)
                continue;

            string plain = TranslateClassName(ent.ClassName);
            string display = FormatClassDisplay(ent.ClassName, labelStyle);
            string targetName = ent.Fields.TryGetValue("targetname", out string? tn) ? tn.Trim() : string.Empty;
            string catLabel = CategoryLabel(category);

            if (tokens.Length > 0 && !EntityMatchesTokens(ent, plain, display, catLabel, targetName, tokens))
                continue;

            Vector3 worldPos = ResolveEntityWorldPos(doc, ent, defs);
            Vector3 focusPos = worldPos + new Vector3(-96f, -96f, 64f);
            string rowLabel = targetName.Length > 0
                ? $"{display} · \"{targetName}\""
                : $"{display} #{ent.Id.ToString(CultureInfo.InvariantCulture)}";

            results.Add(new EditorEntityListEntry(
                EntityId: ent.Id,
                ClassName: ent.ClassName,
                PlainClassName: plain,
                DisplayLabel: rowLabel,
                TargetName: targetName,
                Category: category,
                CategoryLabel: catLabel,
                IsBrushEntity: isBrush,
                WorldPos: worldPos,
                FocusTargetPos: focusPos,
                Icon: IconForCategory(category)));
        }

        results.Sort((a, b) =>
        {
            int c = a.Category.CompareTo(b.Category);
            if (c != 0) return c;
            int n = string.Compare(a.PlainClassName, b.PlainClassName, StringComparison.OrdinalIgnoreCase);
            if (n != 0) return n;
            int t = string.Compare(a.TargetName, b.TargetName, StringComparison.OrdinalIgnoreCase);
            if (t != 0) return t;
            return a.EntityId.CompareTo(b.EntityId);
        });

        return results;
    }

    /// <summary>
    /// Build plain-language property and spawnflag rows for the selected entity (or entities),
    /// combining live set keys with documented unset keys from <see cref="EntityDefs"/>.
    /// </summary>
    public static EditorEntityInspectorData BuildEntityInspector(
        VmapDocument? doc,
        IReadOnlyList<int>? entityIds,
        EntityDefs? defs = null,
        EditorEntityLabelStyle labelStyle = EditorEntityLabelStyle.Both)
    {
        if (doc is null || entityIds is null || entityIds.Count == 0)
            return EditorEntityInspectorData.Empty;

        var entities = new List<VmapEntity>(entityIds.Count);
        var liveIds = new List<int>(entityIds.Count);
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is { } found && !liveIds.Contains(found.Id))
            {
                entities.Add(found);
                liveIds.Add(found.Id);
            }
        }

        if (entities.Count == 0)
            return EditorEntityInspectorData.Empty;

        VmapEntity lead = entities[0];
        EntityClassDef def = defs?.GetOrPlaceholder(lead.ClassName)
            ?? new EntityClassDef { Name = lead.ClassName, Category = EntityDefs.CategoryFor(lead.ClassName) };

        var keyDefsByName = new Dictionary<string, EntityKeyDef>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < def.Keys.Count; i++)
            keyDefsByName[def.Keys[i].Key] = def.Keys[i];

        // Gather all keys set across the selected entities (preserving classname & origin at the top).
        var orderedSetKeys = new List<string>();
        void TryAddKey(string k)
        {
            if (!orderedSetKeys.Contains(k, StringComparer.OrdinalIgnoreCase))
                orderedSetKeys.Add(k);
        }

        if (lead.Fields.ContainsKey("classname")) TryAddKey("classname");
        if (lead.Fields.ContainsKey("origin")) TryAddKey("origin");
        if (lead.Fields.ContainsKey("targetname")) TryAddKey("targetname");
        if (lead.Fields.ContainsKey("target")) TryAddKey("target");
        for (int e = 0; e < entities.Count; e++)
        {
            foreach (string k in entities[e].Fields.Keys)
                TryAddKey(k);
        }

        var rows = new List<EditorEntityPropertyRow>(orderedSetKeys.Count + def.Keys.Count);

        // 1. Live set keys
        for (int i = 0; i < orderedSetKeys.Count; i++)
        {
            string rawKey = orderedSetKeys[i];
            keyDefsByName.TryGetValue(rawKey, out EntityKeyDef? kdef);

            ResolveKeyAcrossEntities(entities, rawKey, out string value, out bool isMixed);
            bool isReadOnly = rawKey.Equals("classname", StringComparison.OrdinalIgnoreCase);
            string plain = TranslateKeyName(rawKey, kdef);
            string display = FormatKeyDisplay(rawKey, kdef, labelStyle);

            rows.Add(new EditorEntityPropertyRow(
                RawKey: rawKey,
                PlainLabel: plain,
                DisplayLabel: display,
                Value: value,
                Help: kdef?.Help ?? DefaultKeyHelp(rawKey),
                Kind: kdef?.Kind ?? EntityKeyKind.String,
                IsSet: true,
                IsReadOnly: isReadOnly,
                IsMixed: isMixed));
        }

        // 2. Documented but currently unset keys from entities.ent
        for (int i = 0; i < def.Keys.Count; i++)
        {
            EntityKeyDef kdef = def.Keys[i];
            if (orderedSetKeys.Contains(kdef.Key, StringComparer.OrdinalIgnoreCase))
                continue;

            string plain = TranslateKeyName(kdef.Key, kdef);
            string display = FormatKeyDisplay(kdef.Key, kdef, labelStyle);
            rows.Add(new EditorEntityPropertyRow(
                RawKey: kdef.Key,
                PlainLabel: plain,
                DisplayLabel: display,
                Value: string.Empty,
                Help: kdef.Help,
                Kind: kdef.Kind,
                IsSet: false,
                IsReadOnly: false,
                IsMixed: false));
        }

        // 3. Spawnflag checkboxes
        var flags = new List<EditorEntityFlagRow>(def.Flags.Count);
        for (int i = 0; i < def.Flags.Count; i++)
        {
            EntityFlagDef fdef = def.Flags[i];
            int bitVal = fdef.Value;
            bool firstOn = (ParseSpawnflags(lead) & bitVal) != 0;
            bool mixed = false;
            for (int e = 1; e < entities.Count; e++)
            {
                if (((ParseSpawnflags(entities[e]) & bitVal) != 0) != firstOn)
                {
                    mixed = true;
                    break;
                }
            }

            flags.Add(new EditorEntityFlagRow(
                Name: fdef.Name,
                Bit: fdef.Bit,
                BitValue: bitVal,
                IsEnabled: firstOn,
                IsMixed: mixed,
                Help: fdef.Help));
        }

        string plainClass = TranslateClassName(lead.ClassName);
        string baseHeader = FormatClassDisplay(lead.ClassName, labelStyle);
        string header = entities.Count == 1
            ? $"{baseHeader} #{lead.Id.ToString(CultureInfo.InvariantCulture)}"
            : $"{baseHeader} (+{(entities.Count - 1).ToString(CultureInfo.InvariantCulture)} more)";

        return new EditorEntityInspectorData(
            HasSelection: true,
            EntityCount: entities.Count,
            PrimaryEntityId: lead.Id,
            PrimaryClassName: lead.ClassName,
            PlainClassName: plainClass,
            HeaderDisplay: header,
            Description: def.Description,
            IsBrushEntity: lead.IsBrushEntity || def.IsBrushEntity,
            SelectedEntityIds: liveIds,
            Properties: rows,
            Flags: flags);
    }

    /// <summary>
    /// Build a single undoable op setting <paramref name="key"/> to <paramref name="value"/> across
    /// <paramref name="entityIds"/>. Returns <see cref="SetEntityKeyOp"/> for one entity or a
    /// <see cref="CompositeVmapOp"/> for multiple entities; returns <c>null</c> when nothing would change.
    /// </summary>
    public static IVmapOp? BuildSetEntityKeyOp(
        VmapDocument doc,
        IReadOnlyList<int> entityIds,
        string key,
        string value)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(entityIds);

        string trimmedKey = key?.Trim() ?? string.Empty;
        string cleanVal = value ?? string.Empty;
        if (trimmedKey.Length == 0 || entityIds.Count == 0)
            return null;

        if (cleanVal.Length == 0 && trimmedKey.Equals("classname", StringComparison.OrdinalIgnoreCase))
            return null;

        var ops = new List<IVmapOp>(entityIds.Count);
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is not { } ent)
                continue;

            bool hasExisting = ent.Fields.TryGetValue(trimmedKey, out string? existing);
            if (cleanVal.Length == 0 && !hasExisting)
                continue;
            if (hasExisting && string.Equals(existing, cleanVal, StringComparison.Ordinal))
                continue;

            ops.Add(new SetEntityKeyOp(ent.Id, trimmedKey, cleanVal));
        }

        if (ops.Count == 0)
            return null;
        if (ops.Count == 1)
            return ops[0];
        return new CompositeVmapOp($"Set {trimmedKey} on {ops.Count.ToString(CultureInfo.InvariantCulture)} entities", ops);
    }

    /// <summary>
    /// Build a single undoable op deleting <paramref name="key"/> from <paramref name="entityIds"/>.
    /// Returns <see cref="DeleteEntityKeyOp"/> for one entity or a <see cref="CompositeVmapOp"/> for multiple;
    /// refuses <c>classname</c> and returns <c>null</c> when no target carries the key.
    /// </summary>
    public static IVmapOp? BuildDeleteEntityKeyOp(
        VmapDocument doc,
        IReadOnlyList<int> entityIds,
        string key)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(entityIds);

        string trimmedKey = key?.Trim() ?? string.Empty;
        if (trimmedKey.Length == 0
            || trimmedKey.Equals("classname", StringComparison.OrdinalIgnoreCase)
            || entityIds.Count == 0)
        {
            return null;
        }

        var ops = new List<IVmapOp>(entityIds.Count);
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is not { } ent)
                continue;
            if (!ent.Fields.ContainsKey(trimmedKey))
                continue;
            ops.Add(new DeleteEntityKeyOp(ent.Id, trimmedKey));
        }

        if (ops.Count == 0)
            return null;
        if (ops.Count == 1)
            return ops[0];
        return new CompositeVmapOp($"Delete {trimmedKey} on {ops.Count.ToString(CultureInfo.InvariantCulture)} entities", ops);
    }

    /// <summary>Build a single undoable op toggling a spawnflag bit on all selected entities.</summary>
    public static IVmapOp? BuildToggleSpawnflagOp(
        VmapDocument doc,
        IReadOnlyList<int> entityIds,
        int bitValue)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(entityIds);
        if (bitValue == 0 || entityIds.Count == 0)
            return null;

        VmapEntity? lead = null;
        for (int i = 0; i < entityIds.Count; i++)
        {
            lead = doc.FindEntity(entityIds[i]);
            if (lead is not null)
                break;
        }
        if (lead is null)
            return null;

        bool turnOn = (ParseSpawnflags(lead) & bitValue) == 0;
        var ops = new List<IVmapOp>(entityIds.Count);
        for (int i = 0; i < entityIds.Count; i++)
        {
            if (doc.FindEntity(entityIds[i]) is not { } ent)
                continue;
            int current = ParseSpawnflags(ent);
            int next = turnOn ? (current | bitValue) : (current & ~bitValue);
            if (next == current)
                continue;
            ops.Add(new SetEntityKeyOp(ent.Id, "spawnflags", next.ToString(CultureInfo.InvariantCulture)));
        }

        if (ops.Count == 0)
            return null;
        if (ops.Count == 1)
            return ops[0];
        return new CompositeVmapOp($"Toggle spawnflag on {ops.Count.ToString(CultureInfo.InvariantCulture)} entities", ops);
    }

    /// <summary>
    /// Build a single undoable <see cref="AddObjectsOp"/> spawning a new point entity of
    /// <paramref name="className"/> at <paramref name="origin"/> with optional extra spawn keys.
    /// </summary>
    public static AddObjectsOp? BuildSpawnEntityOp(
        string className,
        Vector3 origin,
        IReadOnlyDictionary<string, string>? extraKeys = null)
    {
        string cls = className?.Trim() ?? string.Empty;
        if (cls.Length == 0)
            return null;
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            return null;

        var entity = new VmapEntity { ClassName = cls };
        entity.Fields["classname"] = cls;
        entity.Fields["origin"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatNumber(origin.X)} {FormatNumber(origin.Y)} {FormatNumber(origin.Z)}");

        if (extraKeys is not null)
        {
            foreach ((string k, string v) in extraKeys)
            {
                string tk = k?.Trim() ?? string.Empty;
                if (tk.Length == 0 || tk.Equals("classname", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(v))
                    entity.Fields[tk] = v;
            }
        }

        return new AddObjectsOp(
            Array.Empty<VmapBrush>(),
            Array.Empty<VmapPatch>(),
            new[] { entity });
    }

    private static string HumanizeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] parts = raw.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return raw;

        var sb = new StringBuilder(raw.Length + 4);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            string p = parts[i];
            sb.Append(char.ToUpperInvariant(p[0]));
            if (p.Length > 1)
                sb.Append(p[1..].ToLowerInvariant());
        }
        return sb.ToString();
    }

    private static bool EntityMatchesTokens(
        VmapEntity ent,
        string plain,
        string display,
        string categoryLabel,
        string targetName,
        string[] tokens)
    {
        for (int t = 0; t < tokens.Length; t++)
        {
            string tok = tokens[t];
            bool hit = ent.ClassName.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || plain.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || display.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || categoryLabel.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || targetName.Contains(tok, StringComparison.OrdinalIgnoreCase);

            if (!hit)
            {
                foreach ((string k, string v) in ent.Fields)
                {
                    if (k.Contains(tok, StringComparison.OrdinalIgnoreCase)
                        || v.Contains(tok, StringComparison.OrdinalIgnoreCase))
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

    private static void ResolveKeyAcrossEntities(
        List<VmapEntity> entities,
        string key,
        out string value,
        out bool isMixed)
    {
        string first = entities[0].Fields.TryGetValue(key, out string? v0) ? v0 : string.Empty;
        isMixed = false;
        for (int i = 1; i < entities.Count; i++)
        {
            string other = entities[i].Fields.TryGetValue(key, out string? vi) ? vi : string.Empty;
            if (!string.Equals(first, other, StringComparison.Ordinal))
            {
                isMixed = true;
                break;
            }
        }
        value = isMixed ? EditorInspectorModel.MixedLabel : first;
    }

    private static Vector3 ResolveEntityWorldPos(VmapDocument doc, VmapEntity ent, EntityDefs? defs)
    {
        if (ent.IsBrushEntity
            && VmapEdit.TryGetSelectionBounds(doc, ent.BrushIds, ent.PatchIds, null, defs, out Vector3 lo, out Vector3 hi))
        {
            return (lo + hi) * 0.5f;
        }
        return ent.Origin();
    }

    private static int ParseSpawnflags(VmapEntity ent)
        => ent.Fields.TryGetValue("spawnflags", out string? raw)
           && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v
            : 0;

    private static EditorIconId IconForCategory(EditorEntityCategory category) => category switch
    {
        EditorEntityCategory.Lights => EditorIconId.ToolLight,
        EditorEntityCategory.TriggersAndJumpPads => EditorIconId.ToolWaypoint,
        EditorEntityCategory.Architecture => EditorIconId.ToolBrush,
        _ => EditorIconId.ToolEntity,
    };

    private static string DefaultKeyHelp(string rawKey) => rawKey.ToLowerInvariant() switch
    {
        "classname" => "Identifies what kind of entity this is (read-only here).",
        "origin" => "World position in Quake units (X Y Z).",
        "angle" => "Horizontal facing direction in degrees (0 = East, 90 = North, 180 = West, 270 = South).",
        "target" => "Links this entity to another entity whose targetname matches.",
        "targetname" => "Name other triggers, lights, or teleporters use to aim at this entity.",
        "light" => "Brightness of a light entity (typical room lights range from 200 to 600).",
        "_color" => "RGB colour tint in 0–1 range (for example \"1 0.85 0.65\" for warm white).",
        "wait" => "Seconds before a door, button, or trigger resets.",
        "speed" => "Movement or launch speed in Quake units per second.",
        _ => string.Empty,
    };

    private static string[] SplitQueryTokens(string? query)
        => string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static string FormatNumber(float value)
        => MathF.Abs(value) < 1e-4f ? "0" : value.ToString("0.##", CultureInfo.InvariantCulture);
}

// =================================================================================================
//  R6 — Docked Surface Panel & Grouped Material Browser Model
// =================================================================================================

/// <summary>Read-only preview of one material layer on the inspected face (backlog R6).</summary>
public sealed record EditorSurfaceLayerSummary(
    int Index,
    string Material,
    VmapBlend Blend,
    int WeightChannel);

/// <summary>
/// Snapshot of the currently selected brush face(s) for the Radiant Surface Panel (backlog R6).
/// Tracks mixed values independently per field so multi-face editing never overwrites unrelated attributes.
/// </summary>
public sealed record EditorSurfaceSnapshot(
    bool HasTargets,
    int FaceCount,
    string Material,
    bool IsMaterialMixed,
    float ShiftX,
    bool IsShiftXMixed,
    float ShiftY,
    bool IsShiftYMixed,
    float ScaleX,
    bool IsScaleXMixed,
    float ScaleY,
    bool IsScaleYMixed,
    float RotationDegrees,
    bool IsRotationMixed,
    bool TextureLock,
    int LayerCount,
    bool IsLayerCountMixed,
    IReadOnlyList<EditorSurfaceLayerSummary> Layers,
    IReadOnlyList<(int BrushId, int FaceIndex)> Targets)
{
    public static readonly EditorSurfaceSnapshot Empty = new(
        HasTargets: false,
        FaceCount: 0,
        Material: string.Empty,
        IsMaterialMixed: false,
        ShiftX: 0f,
        IsShiftXMixed: false,
        ShiftY: 0f,
        IsShiftYMixed: false,
        ScaleX: 64f,
        IsScaleXMixed: false,
        ScaleY: 64f,
        IsScaleYMixed: false,
        RotationDegrees: 0f,
        IsRotationMixed: false,
        TextureLock: true,
        LayerCount: 0,
        IsLayerCountMixed: false,
        Layers: Array.Empty<EditorSurfaceLayerSummary>(),
        Targets: Array.Empty<(int BrushId, int FaceIndex)>());
}

/// <summary>
/// Pure Godot-free model and undoable op builders for the Radiant Surface Panel (backlog R6).
/// </summary>
public static class EditorSurfaceModel
{
    private const float CompareEpsilon = 1e-3f;
    private const float DefaultUnitsPerRepeat = 64f;

    /// <summary>
    /// Collect all distinct <c>(BrushId, FaceIndex)</c> face targets from <paramref name="selection"/>:
    /// selected faces directly plus all faces of selected brushes.
    /// </summary>
    public static List<(int BrushId, int FaceIndex)> CollectTargetFaces(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection)
    {
        var targets = new List<(int BrushId, int FaceIndex)>();
        if (doc is null || selection is null || selection.Count == 0)
            return targets;

        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            if (s.IsEmpty || s.BrushId == 0)
                continue;
            if (doc.FindBrush(s.BrushId) is not { } brush)
                continue;

            if (s.Kind == VmapSelectionKind.Face)
            {
                if (s.FaceIndex >= 0 && s.FaceIndex < brush.Faces.Count && seen.Add((brush.Id, s.FaceIndex)))
                    targets.Add((brush.Id, s.FaceIndex));
            }
            else if (s.Kind == VmapSelectionKind.Brush)
            {
                for (int fi = 0; fi < brush.Faces.Count; fi++)
                {
                    if (seen.Add((brush.Id, fi)))
                        targets.Add((brush.Id, fi));
                }
            }
        }

        return targets;
    }

    /// <summary>Build an <see cref="EditorSurfaceSnapshot"/> from the current selection.</summary>
    public static EditorSurfaceSnapshot BuildSnapshot(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection,
        bool textureLock = true)
    {
        List<(int BrushId, int FaceIndex)> targets = CollectTargetFaces(doc, selection);
        return BuildSnapshot(doc, targets, textureLock);
    }

    /// <summary>Build an <see cref="EditorSurfaceSnapshot"/> from explicit face targets.</summary>
    public static EditorSurfaceSnapshot BuildSnapshot(
        VmapDocument? doc,
        IReadOnlyList<(int BrushId, int FaceIndex)>? targets,
        bool textureLock = true)
    {
        if (doc is null || targets is null || targets.Count == 0)
            return EditorSurfaceSnapshot.Empty with { TextureLock = textureLock };

        var validTargets = new List<(int BrushId, int FaceIndex)>(targets.Count);
        VmapFace? firstFace = null;
        FaceTextureStamp? firstStamp = null;

        bool matMixed = false;
        bool shiftXMixed = false;
        bool shiftYMixed = false;
        bool scaleXMixed = false;
        bool scaleYMixed = false;
        bool rotMixed = false;
        bool layerCountMixed = false;

        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } brush || fi < 0 || fi >= brush.Faces.Count)
                continue;

            VmapFace face = brush.Faces[fi];
            FaceTextureStamp stamp = VmapTexTools.CopyFaceTexture(face);
            validTargets.Add((bid, fi));

            if (firstFace is null)
            {
                firstFace = face;
                firstStamp = stamp;
                continue;
            }

            if (!string.Equals(face.Material, firstFace.Material, StringComparison.OrdinalIgnoreCase))
                matMixed = true;
            if (MathF.Abs(stamp.ShiftX - firstStamp!.ShiftX) > CompareEpsilon)
                shiftXMixed = true;
            if (MathF.Abs(stamp.ShiftY - firstStamp.ShiftY) > CompareEpsilon)
                shiftYMixed = true;
            if (MathF.Abs(stamp.ScaleX - firstStamp.ScaleX) > CompareEpsilon)
                scaleXMixed = true;
            if (MathF.Abs(stamp.ScaleY - firstStamp.ScaleY) > CompareEpsilon)
                scaleYMixed = true;
            if (AngleDeltaDegrees(stamp.RotationDegrees, firstStamp.RotationDegrees) > 0.05f)
                rotMixed = true;
            if (face.Layers.Count != firstFace.Layers.Count)
                layerCountMixed = true;
        }

        if (firstFace is null || firstStamp is null || validTargets.Count == 0)
            return EditorSurfaceSnapshot.Empty with { TextureLock = textureLock };

        var layerSummaries = new List<EditorSurfaceLayerSummary>(firstFace.Layers.Count);
        for (int i = 0; i < firstFace.Layers.Count; i++)
        {
            VmapFaceLayer layer = firstFace.Layers[i];
            layerSummaries.Add(new EditorSurfaceLayerSummary(i, layer.Material, layer.Blend, layer.WeightChannel));
        }

        return new EditorSurfaceSnapshot(
            HasTargets: true,
            FaceCount: validTargets.Count,
            Material: matMixed ? EditorInspectorModel.MixedLabel : firstFace.Material,
            IsMaterialMixed: matMixed,
            ShiftX: firstStamp.ShiftX,
            IsShiftXMixed: shiftXMixed,
            ShiftY: firstStamp.ShiftY,
            IsShiftYMixed: shiftYMixed,
            ScaleX: firstStamp.ScaleX,
            IsScaleXMixed: scaleXMixed,
            ScaleY: firstStamp.ScaleY,
            IsScaleYMixed: scaleYMixed,
            RotationDegrees: firstStamp.RotationDegrees,
            IsRotationMixed: rotMixed,
            TextureLock: textureLock,
            LayerCount: firstFace.Layers.Count,
            IsLayerCountMixed: layerCountMixed,
            Layers: layerSummaries,
            Targets: validTargets);
    }

    /// <summary>Build a single undoable op assigning <paramref name="material"/> to every target face.</summary>
    public static IVmapOp? BuildSetMaterialOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        string material)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);

        string clean = material?.Trim() ?? string.Empty;
        if (clean.Length == 0 || targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            if (string.Equals(b.Faces[fi].Material, clean, StringComparison.Ordinal))
                continue;
            ops.Add(new SetFaceMaterialOp(bid, fi, clean));
        }

        return WrapOps(ops, $"Set material on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>
    /// Build a single undoable op shifting UV offset on target faces (either relative delta via
    /// <see cref="VmapTexAlign.Shift"/> or setting absolute <c>OffsetU</c>/<c>OffsetV</c>).
    /// </summary>
    public static IVmapOp? BuildShiftOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        float shiftX,
        float shiftY,
        bool relative = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (!float.IsFinite(shiftX) || !float.IsFinite(shiftY) || targets.Count == 0)
            return null;
        if (relative && MathF.Abs(shiftX) < 1e-6f && MathF.Abs(shiftY) < 1e-6f)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            VmapTexProjection cur = ValidProjection(face);
            VmapTexProjection next = relative
                ? VmapTexAlign.Shift(cur, shiftX, shiftY)
                : new VmapTexProjection(cur.AxisU, cur.AxisV, shiftX, shiftY);
            if (!next.IsValid)
                continue;
            ops.Add(new SetFaceProjectionOp(bid, fi, next));
        }

        return WrapOps(ops, $"Shift texture on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>
    /// Build a single undoable op scaling textures on target faces. When <paramref name="relative"/> is true,
    /// <paramref name="scaleX"/>/<paramref name="scaleY"/> are scale multipliers; when false, they are target
    /// world units per texture repeat (e.g. 64).
    /// </summary>
    public static IVmapOp? BuildScaleOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        float scaleX,
        float scaleY,
        bool relative = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (!float.IsFinite(scaleX) || !float.IsFinite(scaleY)
            || MathF.Abs(scaleX) < 1e-4f || MathF.Abs(scaleY) < 1e-4f
            || targets.Count == 0)
        {
            return null;
        }

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            VmapTexProjection cur = ValidProjection(face);
            Vector3 anchor = ComputeFaceCenter(b, fi);

            float factorX = scaleX;
            float factorY = scaleY;
            if (!relative)
            {
                Vector2 curScale = VmapTexAlign.ScaleOf(cur);
                float curX = curScale.X > 1e-4f ? curScale.X : DefaultUnitsPerRepeat;
                float curY = curScale.Y > 1e-4f ? curScale.Y : DefaultUnitsPerRepeat;
                factorX = scaleX / curX;
                factorY = scaleY / curY;
            }

            VmapTexProjection next = VmapTexAlign.Scale(cur, factorX, factorY, anchor);
            if (!next.IsValid)
                continue;
            ops.Add(new SetFaceProjectionOp(bid, fi, next));
        }

        return WrapOps(ops, $"Scale texture on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>
    /// Build a single undoable op rotating textures in-plane on target faces.
    /// When <paramref name="relative"/> is false, sets the absolute rotation angle in degrees.
    /// </summary>
    public static IVmapOp? BuildRotateOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        float degrees,
        bool relative = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (!float.IsFinite(degrees) || targets.Count == 0)
            return null;
        if (relative && MathF.Abs(degrees) < 1e-4f)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            VmapTexProjection cur = ValidProjection(face);
            Vector3 anchor = ComputeFaceCenter(b, fi);

            float delta = degrees;
            if (!relative)
            {
                float currentDeg = VmapTexTools.CopyFaceTexture(face).RotationDegrees;
                delta = degrees - currentDeg;
                if (MathF.Abs(delta) < 1e-4f)
                    continue;
            }

            VmapTexProjection next = VmapTexAlign.Rotate(cur, face.Plane.Normal, delta, anchor);
            if (!next.IsValid)
                continue;
            ops.Add(new SetFaceProjectionOp(bid, fi, next));
        }

        return WrapOps(ops, $"Rotate texture on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op fitting <paramref name="tilesU"/> × <paramref name="tilesV"/> tiles to target faces.</summary>
    public static IVmapOp? BuildFitOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        float tilesU = 1f,
        float tilesV = 1f)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (VmapTexTools.BuildFitTextureOp(doc, bid, fi, tilesU, tilesV) is { } op)
                ops.Add(op);
        }

        return WrapOps(ops, $"Fit texture on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op resetting target faces to axial world-grid projection.</summary>
    public static IVmapOp? BuildAxialResetOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        float unitsPerRepeat = DefaultUnitsPerRepeat)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0 || !float.IsFinite(unitsPerRepeat) || unitsPerRepeat <= 1e-4f)
            return null;

        float repeatsPerUnit = 1f / unitsPerRepeat;
        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapTexProjection axial = VmapTexAlign.Axial(b.Faces[fi].Plane.Normal, repeatsPerUnit);
            ops.Add(new SetFaceProjectionOp(bid, fi, axial));
        }

        return WrapOps(ops, $"Reset axial UVs on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op aligning textures cleanly to polygon edge <paramref name="edgeIndex"/>.</summary>
    public static IVmapOp? BuildAlignEdgeOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        int edgeIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (VmapTexTools.BuildAlignTextureToEdgeOp(doc, bid, fi, edgeIndex) is { } op)
                ops.Add(op);
        }

        return WrapOps(ops, $"Align texture to edge on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op hiding completely buried faces across the map as caulk.</summary>
    public static (IVmapOp? Op, int HiddenCount) BuildHideUnseenOp(
        VmapDocument doc,
        string unseenMaterial = "common/caulk")
        => VmapTexTools.BuildHideUnseenFacesOp(doc, unseenMaterial);

    /// <summary>Build a single undoable op appending a new material layer onto target faces.</summary>
    public static IVmapOp? BuildAddLayerOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        string material,
        VmapBlend blend = VmapBlend.Alpha,
        int weightChannel = -1)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);

        string clean = material?.Trim() ?? string.Empty;
        if (clean.Length == 0 || targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            var nextLayers = new List<VmapFaceLayer>(face.Layers.Count + 1);
            for (int l = 0; l < face.Layers.Count; l++)
            {
                VmapFaceLayer cloned = face.Layers[l].Clone();
                if (!cloned.Projection.IsValid)
                    cloned.Projection = VmapTexProjection.AxialFor(face.Plane.Normal);
                nextLayers.Add(cloned);
            }

            nextLayers.Add(new VmapFaceLayer
            {
                Material = clean,
                Projection = ValidProjection(face),
                Blend = blend,
                WeightChannel = blend == VmapBlend.Vertex ? Math.Clamp(weightChannel, 0, 3) : -1,
            });
            ops.Add(new SetFaceLayersOp(bid, fi, nextLayers));
        }

        return WrapOps(ops, $"Add layer on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op updating material or blend mode of layer <paramref name="layerIndex"/>.</summary>
    public static IVmapOp? BuildUpdateLayerOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        int layerIndex,
        string? material = null,
        VmapBlend? blend = null,
        int? weightChannel = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (layerIndex < 0 || targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            if (layerIndex >= face.Layers.Count)
                continue;

            var nextLayers = new List<VmapFaceLayer>(face.Layers.Count);
            for (int l = 0; l < face.Layers.Count; l++)
            {
                VmapFaceLayer cloned = face.Layers[l].Clone();
                if (!cloned.Projection.IsValid)
                    cloned.Projection = VmapTexProjection.AxialFor(face.Plane.Normal);
                nextLayers.Add(cloned);
            }

            VmapFaceLayer target = nextLayers[layerIndex];
            if (!string.IsNullOrWhiteSpace(material))
                target.Material = material.Trim();
            if (blend.HasValue)
                target.Blend = blend.Value;
            if (weightChannel.HasValue)
                target.WeightChannel = target.Blend == VmapBlend.Vertex ? Math.Clamp(weightChannel.Value, 0, 3) : -1;

            ops.Add(new SetFaceLayersOp(bid, fi, nextLayers));
        }

        return WrapOps(ops, $"Update layer {layerIndex.ToString(CultureInfo.InvariantCulture)} on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    /// <summary>Build a single undoable op removing overlay layer <paramref name="layerIndex"/> (base layer 0 cannot be removed).</summary>
    public static IVmapOp? BuildRemoveLayerOp(
        VmapDocument doc,
        IReadOnlyList<(int BrushId, int FaceIndex)> targets,
        int layerIndex)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(targets);
        if (layerIndex <= 0 || targets.Count == 0)
            return null;

        var ops = new List<IVmapOp>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            (int bid, int fi) = targets[i];
            if (doc.FindBrush(bid) is not { } b || fi < 0 || fi >= b.Faces.Count)
                continue;
            VmapFace face = b.Faces[fi];
            if (layerIndex >= face.Layers.Count || face.Layers.Count <= 1)
                continue;

            var nextLayers = new List<VmapFaceLayer>(face.Layers.Count - 1);
            for (int l = 0; l < face.Layers.Count; l++)
            {
                if (l == layerIndex) continue;
                VmapFaceLayer cloned = face.Layers[l].Clone();
                if (!cloned.Projection.IsValid)
                    cloned.Projection = VmapTexProjection.AxialFor(face.Plane.Normal);
                nextLayers.Add(cloned);
            }

            ops.Add(new SetFaceLayersOp(bid, fi, nextLayers));
        }

        return WrapOps(ops, $"Remove layer {layerIndex.ToString(CultureInfo.InvariantCulture)} on {ops.Count.ToString(CultureInfo.InvariantCulture)} faces");
    }

    private static VmapTexProjection ValidProjection(VmapFace face)
        => face.Projection.IsValid ? face.Projection : VmapTexProjection.AxialFor(face.Plane.Normal);

    private static Vector3 ComputeFaceCenter(VmapBrush brush, int faceIndex)
    {
        Vector3[] winding = VmapWinding.BuildFaceWinding(brush, faceIndex);
        if (winding.Length == 0)
            return Vector3.Zero;
        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < winding.Length; i++)
            sum += winding[i];
        return sum / winding.Length;
    }

    private static float AngleDeltaDegrees(float a, float b)
    {
        float diff = (a - b) % 360f;
        if (diff > 180f) diff -= 360f;
        if (diff < -180f) diff += 360f;
        return MathF.Abs(diff);
    }

    private static IVmapOp? WrapOps(List<IVmapOp> ops, string description)
    {
        if (ops.Count == 0) return null;
        if (ops.Count == 1) return ops[0];
        return new CompositeVmapOp(description, ops);
    }
}

/// <summary>One material group entry in the Radiant Texture Browser group list (backlog R6).</summary>
public sealed record EditorMaterialGroupInfo(string GroupId, string Label, int Count);

/// <summary>One material tile entry returned by <see cref="EditorMaterialBrowserModel.Filter"/> (backlog R6).</summary>
public sealed record EditorMaterialEntry(
    string MaterialPath,
    string LeafName,
    string Group,
    bool IsFavorite,
    bool IsRecent,
    bool IsToolMaterial);

/// <summary>
/// Pure Godot-free searchable, directory-grouped material browser model supporting directory sets
/// (<c>trak5x</c>, <c>phillipk2x</c>, <c>exx</c>, <c>common</c>, …), favorites, and MRU recents (backlog R6).
/// </summary>
public sealed class EditorMaterialBrowserModel
{
    public const string AllGroupId = "__all__";
    public const string FavoritesGroupId = "__favorites__";
    public const string RecentGroupId = "__recent__";
    public const int DefaultMaxRecent = 32;

    private readonly List<string> _materials = new();
    private readonly HashSet<string> _materialSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favorites = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _recent = new();

    public int MaxRecent { get; set; } = DefaultMaxRecent;

    /// <summary>All registered materials sorted deterministically.</summary>
    public IReadOnlyList<string> AllMaterials => _materials;

    /// <summary>Recently applied or inspected materials, most recent first.</summary>
    public IReadOnlyList<string> RecentMaterials => _recent;

    /// <summary>Total count of favorite materials.</summary>
    public int FavoriteCount => _favorites.Count;

    /// <summary>Replace the catalog of available materials (deduplicated and sorted).</summary>
    public void SetMaterials(IEnumerable<string> materialNames)
    {
        ArgumentNullException.ThrowIfNull(materialNames);
        _materials.Clear();
        _materialSet.Clear();

        foreach (string raw in materialNames)
        {
            string trimmed = raw?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
                continue;
            if (_materialSet.Add(trimmed))
                _materials.Add(trimmed);
        }

        _materials.Sort(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Extract the directory group from a material path (e.g. <c>textures/trak5x/base1</c> → <c>trak5x</c>).</summary>
    public static string GroupOf(string? materialPath)
    {
        if (string.IsNullOrWhiteSpace(materialPath))
            return "other";

        string trimmed = materialPath.Trim().Trim('/');
        string[] parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return parts[^2].ToLowerInvariant();
        return "other";
    }

    /// <summary>Extract the leaf name of a material path (e.g. <c>textures/exx/floor01</c> → <c>floor01</c>).</summary>
    public static string LeafOf(string? materialPath)
    {
        if (string.IsNullOrWhiteSpace(materialPath))
            return string.Empty;
        string trimmed = materialPath.Trim().Trim('/');
        int slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;
    }

    /// <summary>Toggle whether <paramref name="material"/> is starred as a favorite.</summary>
    public bool ToggleFavorite(string material)
    {
        string trimmed = material?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return false;

        if (_favorites.Contains(trimmed))
        {
            _favorites.Remove(trimmed);
            return false;
        }

        _favorites.Add(trimmed);
        return true;
    }

    /// <summary>True when <paramref name="material"/> is in the favorites set.</summary>
    public bool IsFavorite(string? material)
        => !string.IsNullOrWhiteSpace(material) && _favorites.Contains(material.Trim());

    /// <summary>Record <paramref name="material"/> as the most recently used material.</summary>
    public void RecordRecent(string material)
    {
        string trimmed = material?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return;

        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_recent[i], trimmed, StringComparison.OrdinalIgnoreCase))
                _recent.RemoveAt(i);
        }

        _recent.Insert(0, trimmed);
        int cap = Math.Max(1, MaxRecent);
        if (_recent.Count > cap)
            _recent.RemoveRange(cap, _recent.Count - cap);
    }

    /// <summary>Build the list of virtual groups (<c>All</c>, <c>Favorites</c>, <c>Recent</c>) plus alphabetical directory groups.</summary>
    public List<EditorMaterialGroupInfo> BuildGroups(bool includeToolMaterials = false)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalVisible = 0;
        int favVisible = 0;

        for (int i = 0; i < _materials.Count; i++)
        {
            string m = _materials[i];
            if (!includeToolMaterials && VmapBrush.IsToolMaterial(m))
                continue;

            totalVisible++;
            if (_favorites.Contains(m))
                favVisible++;

            string grp = GroupOf(m);
            counts[grp] = counts.TryGetValue(grp, out int c) ? c + 1 : 1;
        }

        int recentVisible = 0;
        for (int i = 0; i < _recent.Count; i++)
        {
            string m = _recent[i];
            if (!includeToolMaterials && VmapBrush.IsToolMaterial(m))
                continue;
            if (_materialSet.Count == 0 || _materialSet.Contains(m))
                recentVisible++;
        }

        var groups = new List<EditorMaterialGroupInfo>(counts.Count + 3)
        {
            new(AllGroupId, "All", totalVisible),
            new(FavoritesGroupId, "Favorites", favVisible),
            new(RecentGroupId, "Recent", recentVisible),
        };

        foreach ((string grp, int count) in counts)
            groups.Add(new EditorMaterialGroupInfo(grp, grp, count));

        return groups;
    }

    /// <summary>
    /// Filter materials by optional search <paramref name="query"/> (multi-token AND) and optional
    /// <paramref name="groupId"/> (<see cref="AllGroupId"/>, <see cref="FavoritesGroupId"/>,
    /// <see cref="RecentGroupId"/>, or a directory group such as <c>"trak5x"</c> or <c>"common"</c>).
    /// </summary>
    public List<EditorMaterialEntry> Filter(
        string? query = null,
        string? groupId = null,
        bool includeToolMaterials = false)
    {
        string activeGroup = string.IsNullOrWhiteSpace(groupId) ? AllGroupId : groupId.Trim();
        string[] tokens = string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var recentSet = new HashSet<string>(_recent, StringComparer.OrdinalIgnoreCase);
        var results = new List<EditorMaterialEntry>();

        // Recent view preserves MRU ordering rather than alphabetical ordering.
        if (string.Equals(activeGroup, RecentGroupId, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < _recent.Count; i++)
            {
                string mat = _recent[i];
                if (_materialSet.Count > 0 && !_materialSet.Contains(mat))
                    continue;
                bool isTool = VmapBrush.IsToolMaterial(mat);
                if (!includeToolMaterials && isTool)
                    continue;
                string grp = GroupOf(mat);
                string leaf = LeafOf(mat);
                if (MatchesTokens(mat, leaf, grp, tokens))
                    results.Add(new EditorMaterialEntry(mat, leaf, grp, _favorites.Contains(mat), true, isTool));
            }
            return results;
        }

        bool onlyFavorites = string.Equals(activeGroup, FavoritesGroupId, StringComparison.OrdinalIgnoreCase);
        bool filterByDir = !onlyFavorites && !string.Equals(activeGroup, AllGroupId, StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < _materials.Count; i++)
        {
            string mat = _materials[i];
            bool isTool = VmapBrush.IsToolMaterial(mat);
            if (!includeToolMaterials && isTool && !(filterByDir && string.Equals(activeGroup, "common", StringComparison.OrdinalIgnoreCase)))
                continue;

            bool isFav = _favorites.Contains(mat);
            if (onlyFavorites && !isFav)
                continue;

            string grp = GroupOf(mat);
            if (filterByDir && !string.Equals(grp, activeGroup, StringComparison.OrdinalIgnoreCase))
                continue;

            string leaf = LeafOf(mat);
            if (!MatchesTokens(mat, leaf, grp, tokens))
                continue;

            results.Add(new EditorMaterialEntry(mat, leaf, grp, isFav, recentSet.Contains(mat), isTool));
        }

        return results;
    }

    private static bool MatchesTokens(string path, string leaf, string group, string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (!path.Contains(tok, StringComparison.OrdinalIgnoreCase)
                && !leaf.Contains(tok, StringComparison.OrdinalIgnoreCase)
                && !group.Contains(tok, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }
}

// =================================================================================================
//  R7 — Self-Explaining Radiant Status Line Model
// =================================================================================================

/// <summary>Live inputs driving the Radiant workspace's self-explaining status line (backlog R7).</summary>
public readonly record struct EditorRadiantStatusState
{
    public EditorRadiantStatusState()
    {
    }

    /// <summary>Highest-priority refusal reason explaining why an action cannot run right now.</summary>
    public string? RefusalReason { get; init; }

    /// <summary>Hovered menu item or toolbar button label.</summary>
    public string? HoveredLabel { get; init; }

    /// <summary>Plain-English explanation of the hovered control.</summary>
    public string? HoveredExplanation { get; init; }

    /// <summary>Optional shortcut hint shown alongside the hovered control label.</summary>
    public string? HoveredShortcut { get; init; }

    /// <summary>Active tool and mode.</summary>
    public EditorTool ActiveTool { get; init; } = EditorTool.Select;
    public ToolMode ActiveMode { get; init; } = ToolMode.Object;

    /// <summary>Active drag state.</summary>
    public bool IsDragging { get; init; }
    public ToolMode DragMode { get; init; } = ToolMode.None;
    public Vector3 DragDelta { get; init; }
    public float DragAngle { get; init; }
    public Vector3 DragScale { get; init; } = Vector3.One;
    public bool DragSnapped { get; init; }

    /// <summary>Selection summary.</summary>
    public int SelectionCount { get; init; }
    public VmapSelectionKind SelectionKind { get; init; } = VmapSelectionKind.None;
    public string SelectionSummary { get; init; } = "No selection";

    /// <summary>Grid and preset indicators.</summary>
    public float AlignGridSize { get; init; } = 16f;
    public bool GridSnapEnabled { get; init; } = true;
    public EditorKeyPreset EffectivePreset { get; init; } = EditorKeyPreset.NetRadiantClassic;
    public bool HasCustomOverrides { get; init; }
}

/// <summary>Resolved plain-English status line output for <c>EditorRadiantStatusBar</c> (backlog R7).</summary>
public readonly record struct EditorRadiantStatusMessage(
    string Text,
    EditorStatusTone Tone,
    EditorIconId Icon);

/// <summary>
/// Pure Godot-free generator for the Radiant workspace's self-explaining bottom status line (backlog R7).
/// Guarantees every hover button, active tool, drag gesture, and refusal produces a clear, single-line
/// plain-English explanation.
/// </summary>
public static class EditorRadiantStatusModel
{
    /// <summary>Format a consistent hover explanation sentence for any menu item or toolbar button.</summary>
    public static string FormatHoverExplanation(string label, string explanation, string? shortcut = null)
    {
        string cleanLabel = label?.Trim() ?? string.Empty;
        string cleanExp = explanation?.Trim() ?? string.Empty;
        string cleanKey = shortcut?.Trim() ?? string.Empty;

        if (cleanLabel.Length == 0)
            return cleanExp;
        if (cleanExp.Length == 0)
            return cleanKey.Length > 0 ? $"Hovered: {cleanLabel} ({cleanKey})" : $"Hovered: {cleanLabel}";

        return cleanKey.Length > 0
            ? $"Hovered: {cleanLabel} ({cleanKey}) — {cleanExp}"
            : $"Hovered: {cleanLabel} — {cleanExp}";
    }

    /// <summary>
    /// Resolve the single plain-English sentence shown in the Radiant status bar using strict priority:
    /// refusal reason → hover explanation → live drag explanation → resting tool/selection explanation.
    /// </summary>
    public static EditorRadiantStatusMessage Resolve(in EditorRadiantStatusState state)
    {
        // 1. Refusal reason always wins so the mapper knows immediately why an action did not run.
        if (!string.IsNullOrWhiteSpace(state.RefusalReason))
            return new EditorRadiantStatusMessage(state.RefusalReason.Trim(), EditorStatusTone.Warn, EditorIconId.StatusWarning);

        // 2. Hovered menu item or toolbar button explanation.
        if (!string.IsNullOrWhiteSpace(state.HoveredLabel) || !string.IsNullOrWhiteSpace(state.HoveredExplanation))
        {
            string hoverText = FormatHoverExplanation(
                state.HoveredLabel ?? string.Empty,
                state.HoveredExplanation ?? string.Empty,
                state.HoveredShortcut);
            return new EditorRadiantStatusMessage(hoverText, EditorStatusTone.Info, EditorIconId.ActionSearch);
        }

        // 3. Active drag gesture readout.
        if (state.IsDragging)
        {
            string snapHint = state.DragSnapped ? " (snapped — hold Ctrl to bypass)" : " (free — release Ctrl to snap)";
            if (state.DragMode == ToolMode.Rotate)
            {
                string text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Rotating selection by {state.DragAngle:+0.#;-0.#;0}°{snapHint}.");
                return new EditorRadiantStatusMessage(text, EditorStatusTone.Good, EditorIconId.ModeRotate);
            }

            if (state.DragMode == ToolMode.Scale)
            {
                string text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Scaling selection ({state.DragScale.X:0.##}×, {state.DragScale.Y:0.##}×, {state.DragScale.Z:0.##}×){snapHint}.");
                return new EditorRadiantStatusMessage(text, EditorStatusTone.Good, EditorIconId.ModeScale);
            }

            string moveText = string.Create(
                CultureInfo.InvariantCulture,
                $"Moving selection by Δ({state.DragDelta.X:+0.#;-0.#;0}, {state.DragDelta.Y:+0.#;-0.#;0}, {state.DragDelta.Z:+0.#;-0.#;0})u{snapHint}.");
            return new EditorRadiantStatusMessage(moveText, EditorStatusTone.Good, EditorIconId.ModeMove);
        }

        // 4. Resting tool / mode / selection explanation.
        return new EditorRadiantStatusMessage(
            ExplainToolState(state.ActiveTool, state.ActiveMode, state.SelectionCount, state.SelectionKind),
            EditorStatusTone.Neutral,
            EditorIconCatalog.ForTool(state.ActiveTool));
    }

    /// <summary>Format the preset badge chip shown on the right of the Radiant status bar.</summary>
    public static string FormatPresetChip(EditorKeyPreset preset, bool hasCustomOverrides)
    {
        string baseLabel = EditorKeyPresets.Label(preset);
        return hasCustomOverrides ? $"{baseLabel} (custom)" : baseLabel;
    }

    /// <summary>
    /// Produce a plain-English refusal sentence explaining what selection an action requires,
    /// or <c>null</c> when the action's preconditions are satisfied.
    /// </summary>
    public static string? ExplainRefusal(
        string actionId,
        int brushCount,
        int faceCount,
        int patchCount,
        int entityCount)
    {
        int totalObjects = brushCount + faceCount + patchCount + entityCount;
        string normalized = actionId?.Trim().ToLowerInvariant() ?? string.Empty;

        return normalized switch
        {
            "hollow" or "editor_csg hollow" or "room" or "editor_csg room"
                when brushCount < 1 => "Select a brush first to run Hollow.",
            "subtract" or "editor_csg subtract"
                when brushCount < 1 => "Select a cutting brush first to run CSG Subtract.",
            "merge" or "editor_csg merge"
                when brushCount < 2 => "Select at least two brushes to run CSG Merge.",
            "mirror" or "mirror_x" or "mirror_y" or "mirror_z" or "editor_mirror"
                when totalObjects < 1 => "Select at least one brush, patch, or entity to Mirror.",
            "turn90" or "editor_turn90"
                when totalObjects < 1 => "Select at least one object first to Turn 90°.",
            "drop_floor" or "editor_drop_floor"
                when totalObjects < 1 => "Select at least one object first to Drop to Floor.",
            "align" or "editor_align"
                when totalObjects < 2 => "Select at least two objects to Align them.",
            "distribute" or "editor_distribute"
                when totalObjects < 3 => "Select at least three objects to Distribute them evenly.",
            "fit" or "editor_tex_fit"
                when brushCount < 1 && faceCount < 1 => "Select a brush or face first to Fit its texture.",
            "align_edge" or "editor_tex_align_edge"
                when brushCount < 1 && faceCount < 1 => "Select a brush or face first to Align its texture to an edge.",
            "connect" or "editor_entity connect"
                when entityCount < 2 => "Select two entities (source then target) to Connect them.",
            "delete" or "editor_select delete"
                when totalObjects < 1 => "Nothing selected to Delete.",
            "duplicate" or "editor_select duplicate"
                when totalObjects < 1 => "Select an object first to Clone / Duplicate it.",
            "modify_patch" or "editor_patch modify"
                when patchCount < 1 => "Select a curve patch first to modify its grid.",
            _ => null,
        };
    }

    private static string ExplainToolState(EditorTool tool, ToolMode mode, int selectionCount, VmapSelectionKind kind)
    {
        if (tool == EditorTool.Clip)
            return selectionCount > 0
                ? "Clip tool: click two points in a flat view to place a cut line, then press Enter to slice."
                : "Clip tool: select a brush first, then click two points in a flat view to slice it.";

        if (tool == EditorTool.Vertex)
            return "Vertex tool: drag any brush corner dot in a flat or 3D view to reshape adjacent planes.";

        if (tool == EditorTool.Edge)
            return "Edge tool: drag a brush edge midpoint to tilt faces, or run Bevel to chamfer it.";

        if (tool == EditorTool.Face)
            return "Face tool: click a face to push it along its normal, extrude it, or adjust its texture.";

        if (tool == EditorTool.Shader)
            return "Texture tool: click a face to sample or apply materials, or adjust UV alignment in the Surface panel.";

        if (tool == EditorTool.Entity)
            return "Entity tool: click an entity to edit its plain-language keys in the Entity panel, or place a new one.";

        if (tool == EditorTool.Light)
            return "Light tool: click to place or select a light, then tune brightness, colour, and aim target.";

        if (tool == EditorTool.Patch)
            return "Curve tool: drag bezier patch control points to sculpt arches, bevels, and domes.";

        if (tool == EditorTool.Measure)
            return "Measure tool: click two points to measure distance, height, and jump reachability.";

        if (mode == ToolMode.Rotate)
            return selectionCount > 0
                ? "Rotate mode: drag in any view to turn the selection around its center, or press Esc to deselect."
                : "Rotate mode: click an object to select it before rotating.";

        if (mode == ToolMode.Scale)
            return selectionCount > 0
                ? "Scale mode: drag handles to resize the selection cleanly on the alignment grid."
                : "Scale mode: click an object to select it before scaling.";

        if (selectionCount > 0)
        {
            string kindNote = kind == VmapSelectionKind.Entity ? "entity" : "selection";
            return $"Drag inside the {kindNote} to move, drag outside a side to stretch, press Space to clone, or Esc to deselect.";
        }

        return "Click an object to select it, drag in empty space to draw a new box brush, or right-drag a flat view to pan.";
    }
}
