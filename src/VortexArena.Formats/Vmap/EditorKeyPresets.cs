using System;
using System.Collections.Generic;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Ready-made keyboard layouts for the map editor (overhaul plan §6–§8 &amp; §10, mockup 11, backlog S3).
/// </summary>
public enum EditorKeyPreset
{
    /// <summary>Fly like Vortex Arena: WASD + mouse, tools on 1–6, Q wheel, Tab cursor.</summary>
    Vortex,

    /// <summary>Twenty-year NetRadiant muscle memory: W/R/Q/G/X/V/E/F/Space/Backspace/H/[/]/S/N/T/L.</summary>
    NetRadiantClassic,

    /// <summary>Minecraft-style block building: 1–9 hotbar, R rotate, F fly, Z undo, E palette.</summary>
    BlockBuilder,
}

/// <summary>How to resolve a keybind collision when rebinding a key already used in that workspace.</summary>
public enum EditorBindConflictResolution
{
    /// <summary>Abort the rebind and leave existing bindings untouched.</summary>
    Cancel,

    /// <summary>Assign the key to the new command and explicitly unbind the displaced command.</summary>
    Replace,

    /// <summary>
    /// Swap keys between the new command and the displaced command (if the new command had no previous
    /// key to swap into, the displaced command becomes unbound and is explicitly reported).
    /// </summary>
    Swap,
}

/// <summary>Display metadata describing one <see cref="EditorKeyPreset"/> card.</summary>
public sealed record EditorKeyPresetDescriptor(
    EditorKeyPreset Preset,
    string Token,
    string Label,
    string Description,
    EditorIconId Icon,
    IReadOnlyList<string> PreviewKeys);

/// <summary>One bindable editor command shown in the Settings keybind table.</summary>
public sealed record EditorBindActionSpec(
    string Command,
    string Label,
    string Category,
    string Description,
    EditorIconId Icon);

/// <summary>
/// Describes a key collision inside one <see cref="EditorWorkspace"/> before a rebind is committed (backlog S3).
/// </summary>
public readonly record struct EditorBindConflict(
    EditorWorkspace Workspace,
    string Key,
    string ExistingCommand,
    string NewCommand,
    string? PreviousKeyForNewCommand)
{
    /// <summary>Human-readable explanation shown in the conflict banner and console.</summary>
    public string Describe()
    {
        string ws = EditorWorkspaceInfo.Label(Workspace);
        string keyLabel = EditorGlyphParser.FormatKeyLabel(Key);
        string existingLabel = EditorKeyPresets.DescribeCommand(ExistingCommand);
        string newLabel = EditorKeyPresets.DescribeCommand(NewCommand);
        return $"[{keyLabel}] is already bound to {existingLabel} ({ExistingCommand}) in {ws}. Choose Swap or Replace to bind {newLabel}.";
    }
}

/// <summary>
/// Explicit audit outcome of a rebind operation — reports every command that moved or became unbound so
/// nothing is ever silently dropped (backlog S3).
/// </summary>
public readonly record struct EditorRebindResult(
    bool Applied,
    EditorWorkspace Workspace,
    string Key,
    string Command,
    EditorBindConflict? Conflict,
    string? DisplacedCommand,
    string? DisplacedMovedToKey,
    bool DisplacedUnbound,
    string Summary);

/// <summary>
/// Godot-free keybind presets, per-workspace bind layers, action catalog, conflict detection, and
/// non-silent conflict resolution (backlog S3, overhaul plan §6–§8 &amp; §10).
/// </summary>
public static class EditorKeyPresets
{
    private static readonly EditorKeyPresetDescriptor[] PresetDescriptors =
    {
        new(
            EditorKeyPreset.Vortex,
            "vortex",
            "Vortex",
            "Fly like the game, tools on number keys, everything else on the wheel.",
            EditorIconId.WorkspaceFly,
            new[] { "1", "2", "3", "Q", "Tab", "F1" }),
        new(
            EditorKeyPreset.NetRadiantClassic,
            "radiant",
            "NetRadiant classic",
            "The keys mappers have used for twenty years. Free cursor by default in Radiant.",
            EditorIconId.WorkspaceRadiant,
            new[] { "W", "R", "X", "V", "E", "F", "Space" }),
        new(
            EditorKeyPreset.BlockBuilder,
            "blocks",
            "Block builder",
            "Left breaks, right places, 1–9 pick slots, E opens the palette. No surprises.",
            EditorIconId.WorkspaceBlocks,
            new[] { "LMB", "RMB", "E", "R", "Z" }),
    };

    private static readonly EditorBindActionSpec[] ActionCatalog =
    {
        // ---- Tools & modes ----
        new("editor_tool Select", "Select tool", "Tools", "Pick brushes, faces, patches, or entities.", EditorIconId.ToolSelect),
        new("editor_tool Brush", "Brush tool", "Tools", "Create, move, scale, and shape solid brushes.", EditorIconId.ToolBrush),
        new("editor_tool Face", "Face tool", "Tools", "Select, extrude, and texture individual faces.", EditorIconId.ToolFace),
        new("editor_tool Edge", "Edge tool", "Tools", "Drag and bevel brush edges.", EditorIconId.ToolEdge),
        new("editor_tool Vertex", "Vertex tool", "Tools", "Edit individual brush corner vertices.", EditorIconId.ToolVertex),
        new("editor_tool Patch", "Curve / Patch tool", "Tools", "Edit bezier curve patch control points.", EditorIconId.ToolPatch),
        new("editor_tool Shader", "Texture / Shader tool", "Tools", "Pick, apply, and align surface materials.", EditorIconId.ToolShader),
        new("editor_tool Clip", "Cut / Clip tool", "Tools", "Slice selected brushes along a cut plane.", EditorIconId.ToolClip),
        new("editor_mode", "Cycle tool mode", "Tools", "Step through the active tool's sub-modes.", EditorIconId.ActionSettings),
        new("editor_mode Move", "Move mode", "Tools", "Translate the current selection.", EditorIconId.ModeMove),
        new("editor_mode Rotate", "Rotate mode", "Tools", "Rotate the current selection.", EditorIconId.ModeRotate),
        new("editor_mode Scale", "Scale mode", "Tools", "Scale the current selection.", EditorIconId.ModeScale),
        new("editor_wheel", "Tool wheel", "Tools", "Hold to flick toward any tool or mode.", EditorIconId.CursorLook),

        // ---- Editing actions ----
        new("editor_select duplicate", "Duplicate", "Edit", "Clone the current selection in place.", EditorIconId.ActionCopy),
        new("editor_select delete", "Delete", "Edit", "Remove the current selection.", EditorIconId.ActionDelete),
        new("editor_select deselect", "Deselect", "Edit", "Clear the current selection.", EditorIconId.Close),
        new("editor_select invert", "Invert selection", "Edit", "Select everything not currently selected.", EditorIconId.ToolSelect),
        new("editor_undo", "Undo", "Edit", "Revert the last map edit.", EditorIconId.ActionUndo),
        new("editor_redo", "Redo", "Edit", "Re-apply an undone map edit.", EditorIconId.ActionRedo),
        new("editor_save", "Save map", "Edit", "Write the current .vmap document to disk.", EditorIconId.ActionSave),
        new("editor_csg subtract", "CSG Subtract", "Edit", "Carve the selected brush out of intersecting brushes.", EditorIconId.ToolClip),
        new("editor_csg merge", "CSG Merge", "Edit", "Combine selected convex brushes into one.", EditorIconId.ToolBrush),
        new("editor_entity connect", "Connect entities", "Edit", "Link selected trigger/target entities.", EditorIconId.ToolWaypoint),

        // ---- View, grid & panels ----
        new("editor_grid", "Toggle world grid", "Grid & View", "Show or hide the world-space alignment grid.", EditorIconId.ActionGrid),
        new("editor_grid_snap", "Toggle grid snap", "Grid & View", "Enable or disable snapping to the alignment grid.", EditorIconId.ActionSnap),
        new("editor_grid_snap_size -", "Halve grid step", "Grid & View", "Step the alignment grid down one power of two.", EditorIconId.ActionGrid),
        new("editor_grid_snap_size +", "Double grid step", "Grid & View", "Step the alignment grid up one power of two.", EditorIconId.ActionGrid),
        new("editor_ortho", "Toggle flat ortho view", "Grid & View", "Switch between 3D perspective and flat ortho view.", EditorIconId.WorkspaceRadiant),
        new("editor_ortho_axis", "Cycle flat ortho view", "Grid & View", "Cycle the orthographic flat view between Top (XY), Front (XZ), and Side (YZ).", EditorIconId.WorkspaceRadiant),
        new("editor_show_bsp", "Compare original BSP", "Grid & View", "Toggle the original compiled BSP view.", EditorIconId.ToolNone),
        new("editor_hide", "Hide selected", "Grid & View", "Temporarily hide the current selection.", EditorIconId.ActionHide),
        new("editor_hide show", "Show all hidden", "Grid & View", "Unhide all hidden brushes and groups.", EditorIconId.ActionShowAll),
        new("editor_shader", "Surface inspector", "Panels", "Open surface texture and UV alignment controls.", EditorIconId.ToolShader),
        new("editor_shader browse", "Texture browser", "Panels", "Browse available map textures and shaders.", EditorIconId.ToolShader),
        new("editor_entity", "Entity inspector", "Panels", "Edit keys and values on selected entities.", EditorIconId.ToolEntity),
        new("editor_entity list", "Entity list", "Panels", "List and jump to entities across the map.", EditorIconId.ToolEntity),

        // ---- Blocks & Decorate actions ----
        new("editor_block_palette", "Block palette", "Blocks", "Open the block material, shape, and gameplay piece palette.", EditorIconId.WorkspaceBlocks),
        new("editor_block_rotate", "Turn block piece", "Blocks", "Rotate the block ghost 90 degrees.", EditorIconId.ModeRotate),
        new("editor_block_fly", "Toggle block fly", "Blocks", "Switch between walking and flying in Blocks.", EditorIconId.WorkspaceFly),
        new("editor_decor_compare", "Compare original vs decorated", "Decorate", "Hold to preview the undecorated geometry.", EditorIconId.WorkspaceDecorate),
        new("editor_decor_reroll", "Re-roll style seed", "Decorate", "Try a new deterministic seed roll for the active style.", EditorIconId.WorkspaceDecorate),
        new("editor_decor_pin", "Pin selected decorations", "Decorate", "Keep the selected decorations across re-rolls.", EditorIconId.ActionSnap),

        // ---- Navigation & shell ----
        new("editor_cursor", "Free / capture cursor", "Navigation", "Toggle or hold cursor mode to click HUD panels.", EditorIconId.CursorFree),
        new("editor_find", "Command finder", "Navigation", "Search tools, commands, and settings.", EditorIconId.ActionSearch),
        new("editor_settings", "Editor settings", "Navigation", "Open the Map Editor Settings dialog.", EditorIconId.ActionSettings),
        new("editor_workspace blocks", "Workspace: Blocks", "Workspaces", "Switch to the Blocks workspace.", EditorIconId.WorkspaceBlocks),
        new("editor_workspace fly", "Workspace: Fly", "Workspaces", "Switch to the Fly workspace.", EditorIconId.WorkspaceFly),
        new("editor_workspace radiant", "Workspace: Radiant", "Workspaces", "Switch to the Radiant workspace.", EditorIconId.WorkspaceRadiant),
        new("editor_workspace decorate", "Workspace: Decorate", "Workspaces", "Switch to the Decorate workspace.", EditorIconId.WorkspaceDecorate),
        new("editor_workspace play", "Workspace: Play", "Workspaces", "Drop into playtest and return to edit.", EditorIconId.WorkspacePlay),
    };

    private static readonly Dictionary<string, EditorBindActionSpec> ActionByCommand = BuildActionLookup();

    /// <summary>All three key layout presets in display order.</summary>
    public static IReadOnlyList<EditorKeyPresetDescriptor> Presets => PresetDescriptors;

    /// <summary>All standard bindable editor actions for the Settings key table.</summary>
    public static IReadOnlyList<EditorBindActionSpec> Actions => ActionCatalog;

    /// <summary>Look up descriptor metadata for <paramref name="preset"/>.</summary>
    public static EditorKeyPresetDescriptor GetDescriptor(EditorKeyPreset preset)
    {
        int idx = (int)preset;
        return idx >= 0 && idx < PresetDescriptors.Length ? PresetDescriptors[idx] : PresetDescriptors[0];
    }

    /// <summary>Lowercase console/cvar token (<c>vortex</c>, <c>radiant</c>, or <c>blocks</c>).</summary>
    public static string Token(EditorKeyPreset preset) => GetDescriptor(preset).Token;

    /// <summary>Human-readable preset name.</summary>
    public static string Label(EditorKeyPreset preset) => GetDescriptor(preset).Label;

    /// <summary>Parse a preset token case-insensitively.</summary>
    public static bool TryParse(string? text, out EditorKeyPreset preset)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            preset = EditorKeyPreset.Vortex;
            return false;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "vortex" or "default" or "fly":
                preset = EditorKeyPreset.Vortex;
                return true;
            case "radiant" or "netradiant" or "netradiantclassic" or "classic":
                preset = EditorKeyPreset.NetRadiantClassic;
                return true;
            case "blocks" or "block" or "blockbuilder" or "sandbox":
                preset = EditorKeyPreset.BlockBuilder;
                return true;
            default:
                preset = EditorKeyPreset.Vortex;
                return false;
        }
    }

    /// <summary>Friendly action label for a console command, falling back to the raw command string.</summary>
    public static string DescribeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "(unbound)";

        string trimmed = command.Trim();
        if (ActionByCommand.TryGetValue(trimmed, out EditorBindActionSpec? spec))
            return spec.Label;

        if (trimmed.StartsWith("editor_block_slot ", StringComparison.OrdinalIgnoreCase))
            return $"Block hotbar slot {trimmed["editor_block_slot ".Length..].Trim()}";

        if (trimmed.StartsWith("editor_grid_snap_size ", StringComparison.OrdinalIgnoreCase))
        {
            string arg = trimmed["editor_grid_snap_size ".Length..].Trim();
            if (arg is not ("+" or "-"))
                return $"Grid size {arg}u";
        }

        return trimmed;
    }

    /// <summary>
    /// Normalize a key or modifier+key string (e.g. <c>"F10"</c>, <c>"Ctrl+D"</c>, <c>"BracketLeft"</c>,
    /// <c>"[g]"</c>) into canonical lowercase form used as dictionary keys across <c>EditorBinds</c>.
    /// </summary>
    public static string NormalizeKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            return string.Empty;

        string s = rawKey.Trim();
        while (s.Length >= 2 && s[0] == '[' && s[^1] == ']')
            s = s[1..^1].Trim();
        if (s.Length == 0)
            return string.Empty;

        if (s == "+")
            return "+";

        bool hasCtrl = false;
        bool hasAlt = false;
        bool hasShift = false;
        string main = string.Empty;

        var parts = SplitKeyCombo(s);
        for (int i = 0; i < parts.Count; i++)
        {
            string part = parts[i].Trim();
            if (part.Length == 0)
                continue;

            string lower = part.ToLowerInvariant();
            bool isLast = i == parts.Count - 1;
            if (!isLast && lower is "ctrl" or "control" or "lctrl" or "rctrl")
            {
                hasCtrl = true;
                continue;
            }
            if (!isLast && lower is "alt" or "lalt" or "ralt")
            {
                hasAlt = true;
                continue;
            }
            if (!isLast && lower is "shift" or "lshift" or "rshift")
            {
                hasShift = true;
                continue;
            }

            main = NormalizeSingleKey(lower);
        }

        if (main.Length == 0)
            return string.Empty;

        if (!hasCtrl && !hasAlt && !hasShift)
            return main;

        var sb = new StringBuilder(24);
        if (hasCtrl) sb.Append("ctrl+");
        if (hasAlt) sb.Append("alt+");
        if (hasShift) sb.Append("shift+");
        sb.Append(main);
        return sb.ToString();
    }

    /// <summary>
    /// Build a fresh per-workspace keybind map for <paramref name="preset"/> covering every
    /// <see cref="EditorWorkspace"/>. Keys are normalized lowercase with ordinal case-insensitive lookup.
    /// </summary>
    public static Dictionary<EditorWorkspace, Dictionary<string, string>> BuildLayers(EditorKeyPreset preset)
    {
        var layers = new Dictionary<EditorWorkspace, Dictionary<string, string>>(EditorWorkspaceInfo.All.Count);

        switch (preset)
        {
            case EditorKeyPreset.Vortex:
                layers[EditorWorkspace.Fly] = BuildVortexFlyLayer();
                layers[EditorWorkspace.Radiant] = BuildRadiantClassicLayer();
                layers[EditorWorkspace.Blocks] = BuildBlockBuilderLayer();
                layers[EditorWorkspace.Decorate] = BuildDecorateLayer();
                layers[EditorWorkspace.Play] = BuildPlayLayer();
                break;

            case EditorKeyPreset.NetRadiantClassic:
                // Plan §7: the NetRadiant preset can be applied to Fly as well for first-person mappers.
                layers[EditorWorkspace.Fly] = BuildRadiantClassicLayer();
                layers[EditorWorkspace.Radiant] = BuildRadiantClassicLayer();
                layers[EditorWorkspace.Blocks] = BuildBlockBuilderLayer();
                layers[EditorWorkspace.Decorate] = BuildDecorateLayer();
                layers[EditorWorkspace.Play] = BuildPlayLayer();
                break;

            case EditorKeyPreset.BlockBuilder:
                layers[EditorWorkspace.Fly] = BuildBlockBuilderFlyLayer();
                layers[EditorWorkspace.Radiant] = BuildRadiantClassicLayer();
                layers[EditorWorkspace.Blocks] = BuildBlockBuilderLayer();
                layers[EditorWorkspace.Decorate] = BuildDecorateLayer();
                layers[EditorWorkspace.Play] = BuildPlayLayer();
                break;

            default:
                goto case EditorKeyPreset.Vortex;
        }

        return layers;
    }

    /// <summary>Return a single workspace's default keybind table for <paramref name="preset"/>.</summary>
    public static Dictionary<string, string> BuildWorkspaceLayer(EditorKeyPreset preset, EditorWorkspace workspace)
    {
        Dictionary<EditorWorkspace, Dictionary<string, string>> all = BuildLayers(preset);
        return all.TryGetValue(workspace, out Dictionary<string, string>? layer)
            ? layer
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolve which key layout preset effectively governs <paramref name="workspace"/>.
    /// Entering <see cref="EditorWorkspace.Radiant"/> always activates <see cref="EditorKeyPreset.NetRadiantClassic"/>
    /// semantics while preserving any user overrides recorded for that workspace (backlog R7).
    /// </summary>
    public static EditorKeyPreset EffectivePresetForWorkspace(EditorWorkspace workspace, EditorKeyPreset globalPreset)
        => workspace == EditorWorkspace.Radiant
            ? EditorKeyPreset.NetRadiantClassic
            : globalPreset;

    /// <summary>
    /// Ensure <see cref="EditorWorkspace.Radiant"/> carries the complete <see cref="EditorKeyPreset.NetRadiantClassic"/>
    /// binding set while respecting every user override (custom rebinds and explicit unbinds stored as empty/null).
    /// Returns the merged layer for <see cref="EditorWorkspace.Radiant"/>.
    /// </summary>
    public static Dictionary<string, string> ActivateRadiantPresetPreservingOverrides(
        IDictionary<EditorWorkspace, Dictionary<string, string>> layers,
        IReadOnlyDictionary<string, string?>? userOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(layers);

        Dictionary<string, string> merged = BuildRadiantClassicLayer();

        // Preserve any non-default bindings already present in the Radiant layer if no explicit override map was passed.
        if (userOverrides is not null && userOverrides.Count > 0)
        {
            foreach ((string rawKey, string? overrideCmd) in userOverrides)
            {
                string nk = NormalizeKey(rawKey);
                if (nk.Length == 0)
                    continue;

                if (string.IsNullOrWhiteSpace(overrideCmd))
                {
                    merged.Remove(nk);
                }
                else
                {
                    string trimmed = overrideCmd.Trim();
                    // Avoid silently leaving the same command duplicated on its default key when the user moved it.
                    string? defaultKey = FindKeyForCommand(merged, trimmed, excludeKey: nk);
                    if (!string.IsNullOrEmpty(defaultKey) && !userOverrides.ContainsKey(defaultKey))
                        merged.Remove(defaultKey);
                    merged[nk] = trimmed;
                }
            }
        }
        else if (layers.TryGetValue(EditorWorkspace.Radiant, out Dictionary<string, string>? existing) && existing is not null)
        {
            // Keep existing keys intact and only backfill missing classic defaults that do not collide with user choices.
            foreach ((string rawKey, string rawCmd) in existing)
            {
                string nk = NormalizeKey(rawKey);
                if (nk.Length > 0 && !string.IsNullOrWhiteSpace(rawCmd))
                    merged[nk] = rawCmd.Trim();
            }
        }

        layers[EditorWorkspace.Radiant] = merged;
        return merged;
    }

    /// <summary>
    /// Inspect whether binding <paramref name="key"/> to <paramref name="newCommand"/> in
    /// <paramref name="workspace"/> conflicts with a different command already bound to that key.
    /// </summary>
    public static EditorBindConflict? FindConflict(
        IReadOnlyDictionary<EditorWorkspace, Dictionary<string, string>> layers,
        EditorWorkspace workspace,
        string key,
        string newCommand)
    {
        ArgumentNullException.ThrowIfNull(layers);

        string normKey = NormalizeKey(key);
        string trimmedCmd = newCommand?.Trim() ?? string.Empty;
        if (normKey.Length == 0 || trimmedCmd.Length == 0)
            return null;

        if (!layers.TryGetValue(workspace, out Dictionary<string, string>? table))
            return null;

        if (!table.TryGetValue(normKey, out string? existing) || string.IsNullOrWhiteSpace(existing))
            return null;

        if (string.Equals(existing.Trim(), trimmedCmd, StringComparison.OrdinalIgnoreCase))
            return null;

        string? prevKey = FindKeyForCommand(table, trimmedCmd, excludeKey: normKey);
        return new EditorBindConflict(workspace, normKey, existing.Trim(), trimmedCmd, prevKey);
    }

    /// <summary>
    /// Rebind <paramref name="key"/> to <paramref name="command"/> in <paramref name="workspace"/> using an
    /// explicit conflict resolution policy (<paramref name="swapOrReplace"/>: <c>true</c> = Swap,
    /// <c>false</c> = Replace). Never drops an existing bind without reporting what moved or became unbound.
    /// </summary>
    public static EditorRebindResult RebindWithConflictResolution(
        IDictionary<EditorWorkspace, Dictionary<string, string>> layers,
        EditorWorkspace workspace,
        string key,
        string command,
        bool swapOrReplace)
        => RebindWithConflictResolution(
            layers,
            workspace,
            key,
            command,
            swapOrReplace ? EditorBindConflictResolution.Swap : EditorBindConflictResolution.Replace);

    /// <summary>
    /// Rebind <paramref name="key"/> to <paramref name="command"/> in <paramref name="workspace"/> with
    /// explicit <see cref="EditorBindConflictResolution"/>. Always returns an <see cref="EditorRebindResult"/>
    /// detailing every displaced, swapped, or unbound command.
    /// </summary>
    public static EditorRebindResult RebindWithConflictResolution(
        IDictionary<EditorWorkspace, Dictionary<string, string>> layers,
        EditorWorkspace workspace,
        string key,
        string command,
        EditorBindConflictResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(layers);

        string normKey = NormalizeKey(key);
        string trimmedCmd = command?.Trim() ?? string.Empty;
        string wsLabel = EditorWorkspaceInfo.Label(workspace);

        if (!layers.TryGetValue(workspace, out Dictionary<string, string>? table))
        {
            table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            layers[workspace] = table;
        }

        if (normKey.Length == 0)
        {
            return new EditorRebindResult(
                Applied: false,
                Workspace: workspace,
                Key: string.Empty,
                Command: trimmedCmd,
                Conflict: null,
                DisplacedCommand: null,
                DisplacedMovedToKey: null,
                DisplacedUnbound: false,
                Summary: "No key specified.");
        }

        // Empty command = explicit unbind.
        if (trimmedCmd.Length == 0)
        {
            if (table.Remove(normKey, out string? removed))
            {
                return new EditorRebindResult(
                    Applied: true,
                    Workspace: workspace,
                    Key: normKey,
                    Command: string.Empty,
                    Conflict: null,
                    DisplacedCommand: removed,
                    DisplacedMovedToKey: null,
                    DisplacedUnbound: true,
                    Summary: $"Unbound [{EditorGlyphParser.FormatKeyLabel(normKey)}] ({DescribeCommand(removed)}) in {wsLabel}.");
            }

            return new EditorRebindResult(
                Applied: true,
                Workspace: workspace,
                Key: normKey,
                Command: string.Empty,
                Conflict: null,
                DisplacedCommand: null,
                DisplacedMovedToKey: null,
                DisplacedUnbound: false,
                Summary: $"[{EditorGlyphParser.FormatKeyLabel(normKey)}] was already unbound in {wsLabel}.");
        }

        string? previousKeyForNew = FindKeyForCommand(table, trimmedCmd, excludeKey: normKey);
        EditorBindConflict? conflict = null;
        if (table.TryGetValue(normKey, out string? existing)
            && !string.IsNullOrWhiteSpace(existing)
            && !string.Equals(existing.Trim(), trimmedCmd, StringComparison.OrdinalIgnoreCase))
        {
            conflict = new EditorBindConflict(workspace, normKey, existing.Trim(), trimmedCmd, previousKeyForNew);
        }

        string keyPretty = EditorGlyphParser.FormatKeyLabel(normKey);
        string cmdLabel = DescribeCommand(trimmedCmd);

        if (conflict is { } c)
        {
            if (resolution == EditorBindConflictResolution.Cancel)
            {
                return new EditorRebindResult(
                    Applied: false,
                    Workspace: workspace,
                    Key: normKey,
                    Command: trimmedCmd,
                    Conflict: c,
                    DisplacedCommand: null,
                    DisplacedMovedToKey: null,
                    DisplacedUnbound: false,
                    Summary: $"Cancelled rebind: [{keyPretty}] remains bound to {DescribeCommand(c.ExistingCommand)} in {wsLabel}.");
            }

            if (resolution == EditorBindConflictResolution.Swap && !string.IsNullOrEmpty(previousKeyForNew))
            {
                table[normKey] = trimmedCmd;
                table[previousKeyForNew] = c.ExistingCommand;
                string prevPretty = EditorGlyphParser.FormatKeyLabel(previousKeyForNew);
                return new EditorRebindResult(
                    Applied: true,
                    Workspace: workspace,
                    Key: normKey,
                    Command: trimmedCmd,
                    Conflict: c,
                    DisplacedCommand: c.ExistingCommand,
                    DisplacedMovedToKey: previousKeyForNew,
                    DisplacedUnbound: false,
                    Summary: $"Swapped in {wsLabel}: [{keyPretty}] -> {cmdLabel}, [{prevPretty}] -> {DescribeCommand(c.ExistingCommand)}.");
            }

            // Replace (or Swap when the new command had no previous key to swap into): explicitly report unbinding.
            if (!string.IsNullOrEmpty(previousKeyForNew))
                table.Remove(previousKeyForNew);
            table[normKey] = trimmedCmd;

            return new EditorRebindResult(
                Applied: true,
                Workspace: workspace,
                Key: normKey,
                Command: trimmedCmd,
                Conflict: c,
                DisplacedCommand: c.ExistingCommand,
                DisplacedMovedToKey: null,
                DisplacedUnbound: true,
                Summary: $"Bound [{keyPretty}] -> {cmdLabel} in {wsLabel}; unbound {DescribeCommand(c.ExistingCommand)} ({c.ExistingCommand}).");
        }

        // No conflict on target key: move from previous key if this command was bound elsewhere in this workspace.
        if (!string.IsNullOrEmpty(previousKeyForNew))
            table.Remove(previousKeyForNew);
        table[normKey] = trimmedCmd;

        string summary = !string.IsNullOrEmpty(previousKeyForNew)
            ? $"Moved {cmdLabel} from [{EditorGlyphParser.FormatKeyLabel(previousKeyForNew)}] to [{keyPretty}] in {wsLabel}."
            : $"Bound [{keyPretty}] -> {cmdLabel} in {wsLabel}.";

        return new EditorRebindResult(
            Applied: true,
            Workspace: workspace,
            Key: normKey,
            Command: trimmedCmd,
            Conflict: null,
            DisplacedCommand: null,
            DisplacedMovedToKey: null,
            DisplacedUnbound: false,
            Summary: summary);
    }

    /// <summary>
    /// Audit all workspace layers for duplicate command bindings or keys that collide with reserved shell
    /// or Fly WASD movement keys. Used by <c>editor_bind conflicts</c>.
    /// </summary>
    public static IReadOnlyList<string> AuditConflicts(
        IReadOnlyDictionary<EditorWorkspace, Dictionary<string, string>> layers,
        EditorKeyPreset preset = EditorKeyPreset.Vortex)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var issues = new List<string>();

        foreach (EditorWorkspace ws in EditorWorkspaceInfo.All)
        {
            if (!layers.TryGetValue(ws, out Dictionary<string, string>? table))
                continue;

            string wsLabel = EditorWorkspaceInfo.Label(ws);
            var byCommand = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach ((string key, string cmd) in table)
            {
                if (string.IsNullOrWhiteSpace(cmd))
                    continue;
                string trimmed = cmd.Trim();
                if (!byCommand.TryGetValue(trimmed, out List<string>? keys))
                {
                    keys = new List<string>(2);
                    byCommand[trimmed] = keys;
                }
                keys.Add(key);

                // Warn when WASD movement keys are bound in Fly while using a first-person movement preset.
                if (ws == EditorWorkspace.Fly && preset != EditorKeyPreset.NetRadiantClassic
                    && key is "w" or "a" or "s" or "d")
                {
                    issues.Add($"{wsLabel}: [{EditorGlyphParser.FormatKeyLabel(key)}] ({DescribeCommand(trimmed)}) collides with Fly movement.");
                }
            }

            foreach ((string cmd, List<string> keys) in byCommand)
            {
                if (keys.Count > 1)
                {
                    keys.Sort(StringComparer.OrdinalIgnoreCase);
                    issues.Add($"{wsLabel}: {DescribeCommand(cmd)} ({cmd}) has duplicate keys: {string.Join(", ", keys)}.");
                }
            }
        }

        return issues;
    }

    /// <summary>Find the first key currently bound to <paramref name="command"/> in <paramref name="table"/>.</summary>
    public static string? FindKeyForCommand(
        IReadOnlyDictionary<string, string> table,
        string command,
        string? excludeKey = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        string target = command.Trim();
        foreach ((string k, string v) in table)
        {
            if (excludeKey is not null && string.Equals(k, excludeKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(v.Trim(), target, StringComparison.OrdinalIgnoreCase))
                return k;
        }
        return null;
    }

    private static Dictionary<string, string> BuildVortexFlyLayer()
    {
        var map = CreateShellLayer();
        // Existing shipped Fly defaults (100% backward compatible with EditorBinds)
        map["1"] = "editor_tool Select";
        map["2"] = "editor_tool Brush";
        map["3"] = "editor_tool Face";
        map["4"] = "editor_tool Edge";
        map["5"] = "editor_tool Vertex";
        map["6"] = "editor_tool Patch";
        map["7"] = "editor_mode";
        map["8"] = "editor_ortho";
        map["9"] = "editor_grid_snap";
        map["0"] = "editor_show_bsp";
        map["g"] = "editor_grid";
        // Overhaul plan §6 Fly additions
        map["q"] = "editor_wheel";
        map["ctrl+d"] = "editor_select duplicate";
        map["r"] = "editor_mode Rotate";
        map["h"] = "editor_hide";
        map["shift+h"] = "editor_hide show";
        map["delete"] = "editor_select delete";
        map["["] = "editor_grid_snap_size -";
        map["]"] = "editor_grid_snap_size +";
        map["ctrl+z"] = "editor_undo";
        map["ctrl+y"] = "editor_redo";
        map["ctrl+s"] = "editor_save";
        return map;
    }

    private static Dictionary<string, string> BuildRadiantClassicLayer()
    {
        var map = CreateShellLayer();
        // Overhaul plan §7 & R7 NetRadiant classic keys
        map["w"] = "editor_mode Move";
        map["r"] = "editor_mode Rotate";
        map["q"] = "editor_mode Scale";
        map["g"] = "editor_tool Shader";
        map["x"] = "editor_tool Clip";
        map["v"] = "editor_tool Vertex";
        map["e"] = "editor_tool Edge";
        map["f"] = "editor_tool Face";
        map["shift+lmb"] = "editor_tool Select";
        map["ctrl+tab"] = "editor_ortho_axis";
        map["space"] = "editor_select duplicate";
        map["backspace"] = "editor_select delete";
        map["escape"] = "editor_select deselect";
        map["i"] = "editor_select invert";
        map["h"] = "editor_hide";
        map["shift+h"] = "editor_hide show";
        map["["] = "editor_grid_snap_size -";
        map["]"] = "editor_grid_snap_size +";
        // Classic NetRadiant power-of-two grid sizes on digits 1-9 (1u through 256u).
        map["1"] = "editor_grid_snap_size 1";
        map["2"] = "editor_grid_snap_size 2";
        map["3"] = "editor_grid_snap_size 4";
        map["4"] = "editor_grid_snap_size 8";
        map["5"] = "editor_grid_snap_size 16";
        map["6"] = "editor_grid_snap_size 32";
        map["7"] = "editor_grid_snap_size 64";
        map["8"] = "editor_grid_snap_size 128";
        map["9"] = "editor_grid_snap_size 256";
        map["s"] = "editor_shader";
        map["n"] = "editor_entity";
        map["t"] = "editor_shader browse";
        map["l"] = "editor_entity list";
        map["shift+u"] = "editor_csg subtract";
        map["ctrl+u"] = "editor_csg merge";
        map["ctrl+k"] = "editor_entity connect";
        map["ctrl+z"] = "editor_undo";
        map["ctrl+y"] = "editor_redo";
        map["ctrl+s"] = "editor_save";
        return map;
    }

    private static Dictionary<string, string> BuildBlockBuilderLayer()
    {
        var map = CreateShellLayer();
        // Overhaul plan §8 Blocks workspace keys
        for (int slot = 1; slot <= 9; slot++)
            map[slot.ToString(System.Globalization.CultureInfo.InvariantCulture)] = $"editor_block_slot {slot}";
        map["r"] = "editor_block_rotate";
        map["f"] = "editor_block_fly";
        map["z"] = "editor_undo";
        map["shift+z"] = "editor_redo";
        map["e"] = "editor_block_palette";
        map["g"] = "editor_grid";
        map["["] = "editor_grid_snap_size -";
        map["]"] = "editor_grid_snap_size +";
        map["ctrl+s"] = "editor_save";
        return map;
    }

    private static Dictionary<string, string> BuildBlockBuilderFlyLayer()
    {
        var map = CreateShellLayer();
        map["1"] = "editor_tool Select";
        map["2"] = "editor_tool Brush";
        map["3"] = "editor_tool Face";
        map["4"] = "editor_tool Edge";
        map["5"] = "editor_tool Vertex";
        map["6"] = "editor_tool Patch";
        map["7"] = "editor_mode";
        map["8"] = "editor_ortho";
        map["9"] = "editor_grid_snap";
        map["0"] = "editor_show_bsp";
        map["g"] = "editor_grid";
        map["r"] = "editor_mode Rotate";
        map["e"] = "editor_shader browse";
        map["z"] = "editor_undo";
        map["shift+z"] = "editor_redo";
        map["["] = "editor_grid_snap_size -";
        map["]"] = "editor_grid_snap_size +";
        map["delete"] = "editor_select delete";
        map["ctrl+d"] = "editor_select duplicate";
        map["ctrl+s"] = "editor_save";
        return map;
    }

    private static Dictionary<string, string> BuildDecorateLayer()
    {
        var map = CreateShellLayer();
        map["c"] = "editor_decor_compare";
        map["r"] = "editor_decor_reroll";
        map["p"] = "editor_decor_pin";
        map["ctrl+z"] = "editor_undo";
        map["ctrl+y"] = "editor_redo";
        map["ctrl+s"] = "editor_save";
        return map;
    }

    private static Dictionary<string, string> BuildPlayLayer()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["f5"] = "editor_workspace blocks",
            ["f6"] = "editor_workspace fly",
            ["f7"] = "editor_workspace radiant",
            ["f8"] = "editor_workspace decorate",
            ["f9"] = "editor_workspace play",
            ["f10"] = "editor_settings",
        };
    }

    private static Dictionary<string, string> CreateShellLayer()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tab"] = "editor_cursor",
            ["f1"] = "editor_find",
            ["f5"] = "editor_workspace blocks",
            ["f6"] = "editor_workspace fly",
            ["f7"] = "editor_workspace radiant",
            ["f8"] = "editor_workspace decorate",
            ["f9"] = "editor_workspace play",
            ["f10"] = "editor_settings",
        };
    }

    private static Dictionary<string, EditorBindActionSpec> BuildActionLookup()
    {
        var map = new Dictionary<string, EditorBindActionSpec>(ActionCatalog.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ActionCatalog.Length; i++)
            map[ActionCatalog[i].Command] = ActionCatalog[i];
        return map;
    }

    private static List<string> SplitKeyCombo(string spec)
    {
        var parts = new List<string>(4);
        int start = 0;
        for (int i = 0; i < spec.Length; i++)
        {
            if (spec[i] != '+')
                continue;
            if (i == start)
                continue;
            string seg = spec[start..i].Trim();
            if (seg.Length > 0)
                parts.Add(seg);
            start = i + 1;
        }
        if (start < spec.Length)
        {
            string tail = spec[start..].Trim();
            if (tail.Length > 0)
                parts.Add(tail);
        }
        return parts;
    }

    private static string NormalizeSingleKey(string lower) => lower switch
    {
        "esc" => "escape",
        "del" => "delete",
        "bksp" => "backspace",
        "spacebar" => "space",
        "return" => "enter",
        "bracketleft" => "[",
        "bracketright" => "]",
        "minus" => "-",
        "equal" => "=",
        "quoteleft" or "grave" or "tilde" => "`",
        "uparrow" => "up",
        "downarrow" => "down",
        "leftarrow" => "left",
        "rightarrow" => "right",
        "pgup" => "pageup",
        "pgdn" => "pagedown",
        "ins" => "insert",
        _ => lower,
    };
}
