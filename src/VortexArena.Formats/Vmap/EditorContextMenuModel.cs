using System.Globalization;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One row or separator inside the map editor's cascading right-click context menu (backlog H7, O6-B).
/// Godot-free so context adaptation, cascading submenus, digit-hint assignment, and command preservation
/// stay unit-tested cleanly without a Godot runtime.
/// </summary>
public sealed class EditorContextMenuItem
{
    /// <summary>Primary row text shown beside the icon.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Vector icon drawn on the left side of the row.</summary>
    public EditorIconId Icon { get; init; } = EditorIconId.ToolNone;

    /// <summary>Console command executed when activated (empty for separators and cascading submenus).</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>
    /// Optional <c>EditorBinds</c> command name whose live bound key is displayed in an <c>EditorKeyCap</c>
    /// badge on the right side of the row (e.g. <c>"editor_grid"</c>, <c>"editor_tool Brush"</c>).
    /// </summary>
    public string? ShortcutCommand { get; init; }

    /// <summary>Optional static shortcut glyph spec when not backed by <c>EditorBinds</c> (e.g. <c>"Del"</c>, <c>"Ctrl+Z"</c>).</summary>
    public string? StaticShortcut { get; init; }

    /// <summary>Optional compact state/value text on the right (e.g. <c>"16u"</c>, <c>"UNSAVED CHANGES"</c>).</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>Fast keyboard selection digit (<c>1</c>–<c>9</c>), or <c>0</c> for separators and items past slot 9.</summary>
    public int DigitHint { get; set; }

    /// <summary>True when this entry renders as a hairline horizontal separator.</summary>
    public bool IsSeparator { get; init; }

    /// <summary>False draws the row dimmed and refuses activation.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Human-readable explanation shown when <see cref="Enabled"/> is false.</summary>
    public string? DisabledReason { get; init; }

    /// <summary>Toggle checkbox state for cvar/mode toggles (<c>null</c> for non-toggle rows).</summary>
    public bool? Checked { get; init; }

    /// <summary>True to keep the menu open and refresh live values after executing (toggles / steppers).</summary>
    public bool KeepOpen { get; init; }

    /// <summary>True to tint destructive verbs (such as Delete) in coral red.</summary>
    public bool IsDestructive { get; init; }

    /// <summary>Child rows for a cascading submenu opening beside this row (null or empty for leaf items).</summary>
    public IReadOnlyList<EditorContextMenuItem>? Children { get; init; }

    /// <summary>True when this row opens a cascading submenu.</summary>
    public bool HasChildren => Children is { Count: > 0 };

    /// <summary>Create a horizontal hairline separator.</summary>
    public static EditorContextMenuItem Separator() => new() { IsSeparator = true, Enabled = false };
}

/// <summary>
/// Root output of <see cref="EditorContextMenuModel.Build"/>: header metadata naming the acted-upon
/// selection or hovered object plus the cascading <see cref="Items"/> tree.
/// </summary>
public sealed class EditorContextMenuTree
{
    public string Title { get; init; } = "Map Editor";
    public string Subtitle { get; init; } = string.Empty;
    public EditorIconId HeaderIcon { get; init; } = EditorIconId.ToolSelect;
    public IReadOnlyList<EditorContextMenuItem> Items { get; init; } = Array.Empty<EditorContextMenuItem>();
}

/// <summary>
/// Live snapshot of editor selection, hover, tool, grid, lighting, and view state consumed by
/// <see cref="EditorContextMenuModel.Build"/> so the context menu shows only applicable actions and
/// live toggle states.
/// </summary>
public readonly record struct EditorContextMenuContext
{
    public EditorContextMenuContext()
    {
    }

    // ---- Active tool & mode ----
    public EditorTool ActiveTool { get; init; } = EditorTool.Select;
    public ToolMode ActiveMode { get; init; } = ToolMode.Object;
    public ClipKeep ClipKeep { get; init; } = ClipKeep.Back;

    // ---- Selection ----
    public int SelectionCount { get; init; }
    public int SelectedBrushCount { get; init; }
    public int SelectedFaceCount { get; init; }
    public int SelectedPatchCount { get; init; }
    public int SelectedEntityCount { get; init; }
    public bool SelectionIsLight { get; init; }
    public string SelectionTitle { get; init; } = string.Empty;
    public string SelectionSubtitle { get; init; } = string.Empty;

    // ---- Hover (under crosshair / cursor) ----
    public bool HoverHit { get; init; }
    public VmapSelectionKind HoverKind { get; init; } = VmapSelectionKind.None;
    public string HoverLabel { get; init; } = string.Empty;

    // ---- Clipboard & picked surface ----
    public bool ClipboardHasContent { get; init; }
    public string ClipboardDescription { get; init; } = string.Empty;
    public bool HasPickedShader { get; init; }
    public string PickedShader { get; init; } = string.Empty;

    // ---- Visibility & region ----
    public int HiddenCount { get; init; }
    public bool HasRegion { get; init; }

    // ---- History & map state ----
    public bool CanUndo { get; init; }
    public string UndoLabel { get; init; } = string.Empty;
    public bool CanRedo { get; init; }
    public string RedoLabel { get; init; } = string.Empty;
    public bool IsDirty { get; init; }

    // ---- View / ortho / grid / snap ----
    public bool OrthoOpen { get; init; }
    public float FlySpeed { get; init; } = 1f;
    public bool GridDrawn { get; init; } = true;
    public float GridSize { get; init; } = 64f;
    public bool GridSnapEnabled { get; init; } = true;
    public float GridSnapSize { get; init; } = 16f;
    public bool GeometrySnapEnabled { get; init; } = true;
    public float GeometrySnapRadius { get; init; } = 16f;

    // ---- Overlays ----
    public bool ShowVertices { get; init; }
    public bool ShowCollision { get; init; }
    public bool ShowToolBrushes { get; init; }
    public float OverlayRange { get; init; } = 1024f;

    // ---- Lighting & visual toggles ----
    public bool LightingEnabled { get; init; } = true;
    public bool BakeShadows { get; init; } = true;
    public bool BakeBounce { get; init; } = true;
    public int BakeBounces { get; init; } = 8;
    public bool AmbientOcclusion { get; init; } = true;
    public bool ShowOriginalBsp { get; init; }
    public bool EntityOcclusion { get; init; } = true;
    public bool BrowserThumbnails { get; init; } = true;
}

/// <summary>
/// Builds the context-aware cascading right-click menu for the map editor (backlog H7, replacing legacy
/// <c>EditorMenuPanel</c> per O6-B).
///
/// Adapts the top-level items to the current selection, hover target, and clipboard while keeping every
/// legacy <c>EditorMenuPanel</c> command reachable in cleanly organized cascading submenus.
/// </summary>
public static class EditorContextMenuModel
{
    /// <summary>Build a live context menu tree for <paramref name="ctx"/> with clean <c>1</c>–<c>9</c> digit hints at every level.</summary>
    public static EditorContextMenuTree Build(in EditorContextMenuContext ctx)
    {
        bool hasSelection = ctx.SelectionCount > 0;
        bool hasBrushes = ctx.SelectedBrushCount > 0;
        bool hasFaces = ctx.SelectedFaceCount > 0;
        bool hasPatches = ctx.SelectedPatchCount > 0;
        bool hasEntities = ctx.SelectedEntityCount > 0;
        bool surfaceRelevant = hasBrushes || hasFaces
            || (ctx.HoverHit && ctx.HoverKind is VmapSelectionKind.Brush or VmapSelectionKind.Face);

        var root = new List<EditorContextMenuItem>(14);

        if (hasSelection)
        {
            // ---- Selection-specific contextual actions at top ----
            if (hasEntities && !hasBrushes && !hasFaces)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = ctx.SelectionIsLight ? "Light" : "Entity",
                    Icon = ctx.SelectionIsLight ? EditorIconId.ToolLight : EditorIconId.ToolEntity,
                    Children = BuildEntitySubmenu(in ctx),
                });
            }
            else if (hasPatches && !hasBrushes && !hasFaces)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Curve / Patch",
                    Icon = EditorIconId.ToolPatch,
                    Children = BuildPatchSubmenu(),
                });
            }

            if (surfaceRelevant)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Surface / Texture",
                    Icon = EditorIconId.ToolShader,
                    Children = BuildSurfaceSubmenu(in ctx),
                });
            }

            if (hasBrushes)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "CSG",
                    Icon = EditorIconId.ToolBrush,
                    Children = BuildCsgSubmenu(in ctx),
                });
            }

            root.Add(new EditorContextMenuItem
            {
                Label = "Duplicate",
                Icon = EditorIconId.ActionCopy,
                Command = "editor_select duplicate",
                ShortcutCommand = "editor_select duplicate",
            });

            if (ctx.ClipboardHasContent)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Paste",
                    Icon = EditorIconId.ModePaste,
                    Command = "editor_select paste",
                    ShortcutCommand = "editor_select paste",
                    Detail = ctx.ClipboardDescription,
                });
            }

            root.Add(new EditorContextMenuItem
            {
                Label = "Selection",
                Icon = EditorIconId.ToolSelect,
                Detail = $"{ctx.SelectionCount.ToString(CultureInfo.InvariantCulture)} selected",
                Children = BuildSelectionSubmenu(in ctx),
            });

            root.Add(new EditorContextMenuItem
            {
                Label = "Hide / Region",
                Icon = EditorIconId.ActionHide,
                Children = BuildRegionSubmenu(in ctx),
            });

            root.Add(new EditorContextMenuItem
            {
                Label = "Delete",
                Icon = EditorIconId.ActionDelete,
                Command = "editor_select delete",
                ShortcutCommand = "editor_select delete",
                StaticShortcut = "Del",
                IsDestructive = true,
            });
        }
        else
        {
            // ---- Empty-selection / world-hover contextual actions ----
            if (ctx.ClipboardHasContent)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Paste",
                    Icon = EditorIconId.ModePaste,
                    Command = "editor_select paste",
                    ShortcutCommand = "editor_select paste",
                    Detail = ctx.ClipboardDescription,
                });
            }

            root.Add(new EditorContextMenuItem
            {
                Label = "Create",
                Icon = EditorIconId.ModeCreate,
                Children = BuildCreateSubmenu(in ctx),
            });

            if (surfaceRelevant)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Surface / Texture",
                    Icon = EditorIconId.ToolShader,
                    Children = BuildSurfaceSubmenu(in ctx),
                });
            }

            if (ctx.HiddenCount > 0 || ctx.HasRegion)
            {
                root.Add(new EditorContextMenuItem
                {
                    Label = "Hide / Region",
                    Icon = EditorIconId.ActionShowAll,
                    Detail = ctx.HasRegion
                        ? "region active"
                        : $"{ctx.HiddenCount.ToString(CultureInfo.InvariantCulture)} hidden",
                    Children = BuildRegionSubmenu(in ctx),
                });
            }
        }

        root.Add(EditorContextMenuItem.Separator());

        // ---- Tools & active mode ----
        EditorToolMeta activeMeta = EditorToolRailModel.GetMeta(ctx.ActiveTool);
        root.Add(new EditorContextMenuItem
        {
            Label = "Tool",
            Icon = activeMeta.Icon,
            Detail = activeMeta.DisplayName,
            Children = BuildToolsSubmenu(ctx.ActiveTool),
        });

        IReadOnlyList<ToolMode> activeModes = EditorTools.ModesFor(ctx.ActiveTool);
        if (activeModes.Count > 0)
        {
            root.Add(new EditorContextMenuItem
            {
                Label = "Mode",
                Icon = EditorIconCatalog.ForMode(ctx.ActiveMode),
                Detail = EditorTools.Label(ctx.ActiveMode),
                ShortcutCommand = "editor_mode",
                Children = BuildModesSubmenu(in ctx, activeModes),
            });
        }

        // ---- View / Grid / Lighting ----
        root.Add(new EditorContextMenuItem
        {
            Label = "View & Grid",
            Icon = EditorIconId.ActionGrid,
            Children = BuildViewSubmenu(in ctx),
        });

        root.Add(new EditorContextMenuItem
        {
            Label = "Lighting",
            Icon = EditorIconId.ToolLight,
            Children = BuildLightingSubmenu(in ctx),
        });

        // ---- Map / Undo / Create / Save / Playtest ----
        root.Add(new EditorContextMenuItem
        {
            Label = "Map",
            Icon = EditorIconId.ActionSave,
            Detail = ctx.IsDirty ? "UNSAVED" : "saved",
            Children = BuildMapSubmenu(in ctx),
        });

        root.Add(EditorContextMenuItem.Separator());

        // ---- Universal escape hatch to H8 Command Finder (mockup 3A) ----
        root.Add(new EditorContextMenuItem
        {
            Label = "Everything else…",
            Icon = EditorIconId.ActionSearch,
            Command = "editor_find",
            ShortcutCommand = "editor_find",
        });

        AssignDigitHints(root);

        (string title, string subtitle, EditorIconId headerIcon) = BuildHeader(in ctx);
        return new EditorContextMenuTree
        {
            Title = title,
            Subtitle = subtitle,
            HeaderIcon = headerIcon,
            Items = root,
        };
    }

    private static (string Title, string Subtitle, EditorIconId Icon) BuildHeader(in EditorContextMenuContext ctx)
    {
        EditorToolMeta toolMeta = EditorToolRailModel.GetMeta(ctx.ActiveTool);
        string modeSuffix = ctx.ActiveMode != ToolMode.None
            ? $"{toolMeta.DisplayName} · {EditorTools.Label(ctx.ActiveMode)}"
            : toolMeta.DisplayName;

        if (ctx.SelectionCount > 0)
        {
            EditorIconId icon = ctx.SelectedEntityCount > 0 && ctx.SelectedBrushCount == 0
                ? (ctx.SelectionIsLight ? EditorIconId.ToolLight : EditorIconId.ToolEntity)
                : ctx.SelectedPatchCount > 0 && ctx.SelectedBrushCount == 0
                    ? EditorIconId.ToolPatch
                    : ctx.SelectedFaceCount > 0 && ctx.SelectedBrushCount == 0
                        ? EditorIconId.ToolFace
                        : EditorIconId.ToolBrush;

            string title = !string.IsNullOrWhiteSpace(ctx.SelectionTitle)
                ? ctx.SelectionTitle
                : ctx.SelectionCount == 1
                    ? "1 item selected"
                    : $"{ctx.SelectionCount.ToString(CultureInfo.InvariantCulture)} items selected";
            string sub = !string.IsNullOrWhiteSpace(ctx.SelectionSubtitle)
                ? ctx.SelectionSubtitle
                : modeSuffix;
            return (title, sub, icon);
        }

        if (ctx.HoverHit && !string.IsNullOrWhiteSpace(ctx.HoverLabel))
        {
            EditorIconId icon = ctx.HoverKind switch
            {
                VmapSelectionKind.Face => EditorIconId.ToolFace,
                VmapSelectionKind.Edge => EditorIconId.ToolEdge,
                VmapSelectionKind.Vertex => EditorIconId.ToolVertex,
                VmapSelectionKind.Patch => EditorIconId.ToolPatch,
                VmapSelectionKind.Entity => EditorIconId.ToolEntity,
                _ => EditorIconId.ToolBrush,
            };
            return (ctx.HoverLabel, $"Under crosshair · {modeSuffix}", icon);
        }

        return ("Map Editor", modeSuffix, toolMeta.Icon);
    }

    private static List<EditorContextMenuItem> BuildCreateSubmenu(in EditorContextMenuContext ctx)
    {
        var items = new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "New Brush",
                Icon = EditorIconId.ToolBrush,
                Command = "editor_brush_create",
                ShortcutCommand = "editor_brush_create",
            },
            new()
            {
                Label = "Place Entity…",
                Icon = EditorIconId.ToolEntity,
                Command = "editor_entity palette",
                ShortcutCommand = "editor_entity palette",
            },
            new()
            {
                Label = "Place Light",
                Icon = EditorIconId.ToolLight,
                Command = "editor_light create",
                ShortcutCommand = "editor_light create",
            },
            new()
            {
                Label = "Create Curve / Patch…",
                Icon = EditorIconId.ToolPatch,
                Command = "editor_patch palette",
                ShortcutCommand = "editor_patch palette",
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Prefabs",
                Icon = EditorIconId.WorkspaceBlocks,
                Children = BuildPrefabsSubmenu(ctx.SelectionCount > 0),
            },
        };
        return items;
    }

    private static List<EditorContextMenuItem> BuildEntitySubmenu(in EditorContextMenuContext ctx)
    {
        var items = new List<EditorContextMenuItem>();
        if (ctx.SelectionIsLight)
        {
            items.Add(new EditorContextMenuItem
            {
                Label = "Light Properties…",
                Icon = EditorIconId.ToolLight,
                Command = "editor_light dialog",
                ShortcutCommand = "editor_light dialog",
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Aim Light at Crosshair",
                Icon = EditorIconId.ToolMeasure,
                Command = "editor_light aim",
                ShortcutCommand = "editor_light aim",
            });
        }
        else
        {
            items.Add(new EditorContextMenuItem
            {
                Label = "Entity Properties…",
                Icon = EditorIconId.ActionSettings,
                Command = "editor_entity keys",
                ShortcutCommand = "editor_entity keys",
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Dissolve Brush Entity",
                Icon = EditorIconId.ToolBrush,
                Command = "editor_entity dissolve",
            });
        }

        items.Add(EditorContextMenuItem.Separator());
        items.Add(new EditorContextMenuItem
        {
            Label = "Place Entity…",
            Icon = EditorIconId.ToolEntity,
            Command = "editor_entity palette",
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "Place Light",
            Icon = EditorIconId.ToolLight,
            Command = "editor_light create",
        });
        return items;
    }

    private static List<EditorContextMenuItem> BuildPatchSubmenu() => new()
    {
        new()
        {
            Label = "Modify Curve…",
            Icon = EditorIconId.ActionSettings,
            Command = "editor_patch modify",
            ShortcutCommand = "editor_patch modify",
        },
        new()
        {
            Label = "Edit Control Points",
            Icon = EditorIconId.ModeMove,
            Command = "editor_mode ControlPoints",
        },
        EditorContextMenuItem.Separator(),
        new()
        {
            Label = "Create Curve / Patch…",
            Icon = EditorIconId.ModeCreate,
            Command = "editor_patch palette",
        },
    };

    private static List<EditorContextMenuItem> BuildSurfaceSubmenu(in EditorContextMenuContext ctx)
    {
        var items = new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Pick Texture",
                Icon = EditorIconId.ToolShader,
                Command = "editor_shader pick",
                ShortcutCommand = "editor_shader pick",
            },
            new()
            {
                Label = "Apply Picked Texture",
                Icon = EditorIconId.ModePaste,
                Command = "editor_shader apply",
                ShortcutCommand = "editor_shader apply",
                Detail = ctx.HasPickedShader ? EditorStatusFormatter.FormatShortMaterial(ctx.PickedShader) : string.Empty,
                Enabled = ctx.HasPickedShader,
                DisabledReason = ctx.HasPickedShader ? null : "Pick a texture first",
            },
            new()
            {
                Label = "Browse Textures…",
                Icon = EditorIconId.ActionSearch,
                Command = "editor_shader browse",
                ShortcutCommand = "editor_shader browse",
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Fit Texture to Face",
                Icon = EditorIconId.ModeScale,
                Command = "editor_shader fit",
            },
            new()
            {
                Label = "Natural Scale",
                Icon = EditorIconId.ToolFace,
                Command = "editor_shader natural",
            },
            new()
            {
                Label = "Axial Projection",
                Icon = EditorIconId.ActionGrid,
                Command = "editor_shader axial",
            },
            new()
            {
                Label = "UV Adjust",
                Icon = EditorIconId.ModeRotate,
                Children = new List<EditorContextMenuItem>
                {
                    new() { Label = "Shift UV (+0.25)", Icon = EditorIconId.ModeMove, Command = "editor_shader shift 0.25 0", KeepOpen = true },
                    new() { Label = "Scale UV (2x)", Icon = EditorIconId.ModeScale, Command = "editor_shader scale 2 2", KeepOpen = true },
                    new() { Label = "Rotate UV (+15°)", Icon = EditorIconId.ModeRotate, Command = "editor_shader rotate 15", KeepOpen = true },
                },
            },
            new()
            {
                Label = "Surface Flags…",
                Icon = EditorIconId.ActionSettings,
                Command = "editor_shader flags",
            },
        };

        if (ctx.SelectedFaceCount > 0)
        {
            items.Add(EditorContextMenuItem.Separator());
            items.Add(new EditorContextMenuItem
            {
                Label = "Extrude Face",
                Icon = EditorIconId.ToolFace,
                Command = "editor_extrude",
                ShortcutCommand = "editor_extrude",
            });
        }

        return items;
    }

    private static List<EditorContextMenuItem> BuildCsgSubmenu(in EditorContextMenuContext ctx)
    {
        int brushes = ctx.SelectedBrushCount;
        string grid = MathF.Max(1f, ctx.GridSnapSize).ToString("0.##", CultureInfo.InvariantCulture);

        return new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Subtract",
                Icon = EditorIconId.ToolClip,
                Command = "editor_csg subtract",
                ShortcutCommand = "editor_csg subtract",
                Detail = brushes > 0 ? "carve overlapping solids" : string.Empty,
                Enabled = brushes > 0,
                DisabledReason = brushes > 0 ? null : "Select a cutter brush",
            },
            new()
            {
                Label = "Hollow",
                Icon = EditorIconId.ToolBrush,
                Command = "editor_csg hollow",
                ShortcutCommand = "editor_csg hollow",
                Detail = brushes > 0 ? $"walls inside, {grid}u thick" : string.Empty,
                Enabled = brushes > 0,
                DisabledReason = brushes > 0 ? null : "Select a brush",
            },
            new()
            {
                Label = "Make Room",
                Icon = EditorIconId.WorkspaceBlocks,
                Command = "editor_csg room",
                ShortcutCommand = "editor_csg room",
                Detail = brushes > 0 ? $"walls outside, {grid}u thick" : string.Empty,
                Enabled = brushes > 0,
                DisabledReason = brushes > 0 ? null : "Select a brush",
            },
            new()
            {
                Label = "Merge",
                Icon = EditorIconId.ModeCreate,
                Command = "editor_csg merge",
                ShortcutCommand = "editor_csg merge",
                Detail = brushes >= 2 ? "fuse convex union" : string.Empty,
                Enabled = brushes >= 2,
                DisabledReason = brushes >= 2 ? null : "Select at least two brushes",
            },
        };
    }

    private static List<EditorContextMenuItem> BuildSelectionSubmenu(in EditorContextMenuContext ctx)
    {
        bool any = ctx.SelectionCount > 0;
        bool clip = ctx.ClipboardHasContent;

        return new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Copy",
                Icon = EditorIconId.ActionCopy,
                Command = "editor_select copy",
                ShortcutCommand = "editor_select copy",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            new()
            {
                Label = "Paste",
                Icon = EditorIconId.ModePaste,
                Command = "editor_select paste",
                ShortcutCommand = "editor_select paste",
                Detail = clip ? ctx.ClipboardDescription : string.Empty,
                Enabled = clip,
                DisabledReason = clip ? null : "Clipboard empty",
            },
            new()
            {
                Label = "Duplicate",
                Icon = EditorIconId.ActionCopy,
                Command = "editor_select duplicate",
                ShortcutCommand = "editor_select duplicate",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Deselect",
                Icon = EditorIconId.Close,
                Command = "editor_select deselect",
                ShortcutCommand = "editor_select deselect",
                Detail = any ? $"{ctx.SelectionCount.ToString(CultureInfo.InvariantCulture)} selected" : string.Empty,
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            new()
            {
                Label = "Invert Selection",
                Icon = EditorIconId.ToolSelect,
                Command = "editor_select invert",
                ShortcutCommand = "editor_select invert",
            },
            new()
            {
                Label = "Select All of Texture",
                Icon = EditorIconId.ToolShader,
                Command = "editor_select all_shader",
                Enabled = any,
                DisabledReason = any ? null : "Select a brush or face first",
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Frame Selection",
                Icon = EditorIconId.CursorLook,
                Command = "editor_camera frame",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            new()
            {
                Label = "Group Selection",
                Icon = EditorIconId.WorkspaceBlocks,
                Command = "editor_group group1",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            new()
            {
                Label = "Ungroup Selection",
                Icon = EditorIconId.Close,
                Command = "editor_group off",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
            new()
            {
                Label = "Save Selection as Prefab…",
                Icon = EditorIconId.ActionSave,
                Command = "editor_prefab save prefab1",
                Enabled = any,
                DisabledReason = any ? null : "Nothing selected",
            },
        };
    }

    private static List<EditorContextMenuItem> BuildRegionSubmenu(in EditorContextMenuContext ctx)
    {
        bool any = ctx.SelectionCount > 0;
        bool hasHidden = ctx.HiddenCount > 0;

        var items = new List<EditorContextMenuItem>();
        if (any)
        {
            items.Add(new EditorContextMenuItem
            {
                Label = "Hide Selection",
                Icon = EditorIconId.ActionHide,
                Command = "editor_hide",
                ShortcutCommand = "editor_hide",
                Detail = $"{ctx.SelectionCount.ToString(CultureInfo.InvariantCulture)} selected",
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Isolate Selection",
                Icon = EditorIconId.ActionHide,
                Command = "editor_hide unselected",
                Detail = "hide everything else",
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Region to Selection",
                Icon = EditorIconId.ToolClip,
                Command = "editor_region",
                Detail = "clip view to bounds",
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Ungroup Selection",
                Icon = EditorIconId.Close,
                Command = "editor_group off",
            });
            items.Add(EditorContextMenuItem.Separator());
        }

        items.Add(new EditorContextMenuItem
        {
            Label = "Show All Hidden",
            Icon = EditorIconId.ActionShowAll,
            Command = "editor_hide show",
            ShortcutCommand = "editor_hide show",
            Detail = hasHidden ? $"{ctx.HiddenCount.ToString(CultureInfo.InvariantCulture)} hidden" : string.Empty,
            Enabled = hasHidden,
            DisabledReason = hasHidden ? null : "Nothing is hidden",
            KeepOpen = true,
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "Region Off",
            Icon = EditorIconId.ActionShowAll,
            Command = "editor_region off",
            Detail = ctx.HasRegion ? "show whole map" : string.Empty,
            Enabled = ctx.HasRegion,
            DisabledReason = ctx.HasRegion ? null : "No region set",
            KeepOpen = true,
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "List Groups",
            Icon = EditorIconId.ActionSearch,
            Command = "editor_group list",
            Detail = "to console",
            KeepOpen = true,
        });

        return items;
    }

    private static List<EditorContextMenuItem> BuildToolsSubmenu(EditorTool current)
    {
        IReadOnlyList<EditorToolMeta> all = EditorToolRailModel.All;
        var items = new List<EditorContextMenuItem>(all.Count + 1);
        bool addedDivider = false;

        for (int i = 0; i < all.Count; i++)
        {
            EditorToolMeta meta = all[i];
            if (!meta.IsPrimary && !addedDivider)
            {
                items.Add(EditorContextMenuItem.Separator());
                addedDivider = true;
            }

            items.Add(new EditorContextMenuItem
            {
                Label = meta.DisplayName,
                Icon = meta.Icon,
                Command = meta.Command,
                ShortcutCommand = meta.Command,
                Checked = meta.Tool == current,
            });
        }
        return items;
    }

    private static List<EditorContextMenuItem> BuildModesSubmenu(
        in EditorContextMenuContext ctx,
        IReadOnlyList<ToolMode> modes)
    {
        var items = new List<EditorContextMenuItem>(modes.Count + 2);
        for (int i = 0; i < modes.Count; i++)
        {
            ToolMode mode = modes[i];
            items.Add(new EditorContextMenuItem
            {
                Label = EditorTools.Label(mode),
                Icon = EditorIconCatalog.ForMode(mode),
                Command = EditorToolWheelModel.CommandForMode(ctx.ActiveTool, mode),
                Checked = mode == ctx.ActiveMode,
            });
        }

        if (ctx.ActiveTool == EditorTool.Clip)
        {
            items.Add(EditorContextMenuItem.Separator());
            items.Add(new EditorContextMenuItem
            {
                Label = "Clip Keeps",
                Icon = EditorIconId.ToolClip,
                Detail = ctx.ClipKeep.ToString().ToLowerInvariant(),
                Command = "editor_clip keep",
                KeepOpen = true,
            });
        }

        return items;
    }

    private static List<EditorContextMenuItem> BuildViewSubmenu(in EditorContextMenuContext ctx)
    {
        var items = new List<EditorContextMenuItem>
        {
            new()
            {
                Label = ctx.OrthoOpen ? "Switch to Free-fly" : "Switch to Ortho",
                Icon = ctx.OrthoOpen ? EditorIconId.WorkspaceFly : EditorIconId.WorkspaceRadiant,
                Command = "editor_ortho",
                ShortcutCommand = "editor_ortho",
            },
        };

        if (ctx.OrthoOpen)
        {
            items.Add(new EditorContextMenuItem
            {
                Label = "Cycle Ortho Axis",
                Icon = EditorIconId.ModeRotate,
                Command = "editor_ortho_axis",
                ShortcutCommand = "editor_ortho_axis",
                KeepOpen = true,
            });
            items.Add(new EditorContextMenuItem
            {
                Label = "Fly Camera to Pointer",
                Icon = EditorIconId.CursorLook,
                Command = "editor_camera here",
            });
        }

        items.Add(EditorContextMenuItem.Separator());
        items.Add(new EditorContextMenuItem
        {
            Label = "Grid & Snap",
            Icon = EditorIconId.ActionGrid,
            Detail = $"{FmtNum(ctx.GridSnapSize)}u",
            Children = BuildGridSubmenu(in ctx),
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "Free-fly",
            Icon = EditorIconId.WorkspaceFly,
            Detail = $"x{ctx.FlySpeed.ToString("0.#", CultureInfo.InvariantCulture)}",
            Children = BuildFreeFlySubmenu(in ctx),
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "Overlays",
            Icon = EditorIconId.ToolNone,
            Children = BuildOverlaysSubmenu(in ctx),
        });
        items.Add(new EditorContextMenuItem
        {
            Label = "Camera",
            Icon = EditorIconId.CursorLook,
            Children = BuildCameraSubmenu(),
        });

        return items;
    }

    private static List<EditorContextMenuItem> BuildGridSubmenu(in EditorContextMenuContext ctx)
    {
        string gridSize = $"{FmtNum(ctx.GridSize)}u";
        string snapSize = $"{FmtNum(ctx.GridSnapSize)}u";
        string geomDist = $"{ctx.GeometrySnapRadius.ToString("0.#", CultureInfo.InvariantCulture)}u";

        return new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Show Grid",
                Icon = EditorIconId.ActionGrid,
                Command = "editor_grid",
                ShortcutCommand = "editor_grid",
                Checked = ctx.GridDrawn,
                KeepOpen = true,
            },
            new()
            {
                Label = "Drawn Grid Up",
                Icon = EditorIconId.ActionGrid,
                Detail = gridSize,
                Command = "editor_grid_size +",
                KeepOpen = true,
            },
            new()
            {
                Label = "Drawn Grid Down",
                Icon = EditorIconId.ActionGrid,
                Detail = gridSize,
                Command = "editor_grid_size -",
                KeepOpen = true,
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Align to Grid",
                Icon = EditorIconId.ActionSnap,
                Command = "editor_grid_snap",
                ShortcutCommand = "editor_grid_snap",
                Checked = ctx.GridSnapEnabled,
                KeepOpen = true,
            },
            new()
            {
                Label = "Align Size Up",
                Icon = EditorIconId.ActionSnap,
                Detail = snapSize,
                Command = "editor_grid_snap_size +",
                KeepOpen = true,
            },
            new()
            {
                Label = "Align Size Down",
                Icon = EditorIconId.ActionSnap,
                Detail = snapSize,
                Command = "editor_grid_snap_size -",
                KeepOpen = true,
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Geometry Snap",
                Icon = EditorIconId.ActionSnap,
                Detail = "vertices · edges · faces",
                Command = "editor_snap",
                Checked = ctx.GeometrySnapEnabled,
                KeepOpen = true,
            },
            new()
            {
                Label = "Snap Distance Up",
                Icon = EditorIconId.ActionSnap,
                Detail = geomDist,
                Command = "editor_snap_dist +",
                KeepOpen = true,
            },
            new()
            {
                Label = "Snap Distance Down",
                Icon = EditorIconId.ActionSnap,
                Detail = geomDist,
                Command = "editor_snap_dist -",
                KeepOpen = true,
            },
        };
    }

    private static List<EditorContextMenuItem> BuildFreeFlySubmenu(in EditorContextMenuContext ctx)
    {
        string speed = $"x{ctx.FlySpeed.ToString("0.#", CultureInfo.InvariantCulture)}";
        return new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Camera Speed Up",
                Icon = EditorIconId.WorkspaceFly,
                Detail = speed,
                Command = "editor_flyspeed +",
                KeepOpen = true,
            },
            new()
            {
                Label = "Camera Speed Down",
                Icon = EditorIconId.WorkspaceFly,
                Detail = speed,
                Command = "editor_flyspeed -",
                KeepOpen = true,
            },
            new()
            {
                Label = "Show Tool Brushes",
                Icon = EditorIconId.ToolBrush,
                Detail = "hint/clip/caulk",
                Command = "toggle cl_editor_show_tool_brushes",
                Checked = ctx.ShowToolBrushes,
                KeepOpen = true,
            },
        };
    }

    private static List<EditorContextMenuItem> BuildOverlaysSubmenu(in EditorContextMenuContext ctx) => new()
    {
        new()
        {
            Label = "Vertices",
            Icon = EditorIconId.ToolVertex,
            Detail = "brush corners",
            Command = "toggle cl_editor_show_vertices",
            Checked = ctx.ShowVertices,
            KeepOpen = true,
        },
        new()
        {
            Label = "Collision",
            Icon = EditorIconId.ToolBrush,
            Detail = "invisible clips",
            Command = "toggle cl_editor_show_collision",
            Checked = ctx.ShowCollision,
            KeepOpen = true,
        },
        new()
        {
            Label = "Wireframe",
            Icon = EditorIconId.ActionGrid,
            Command = "editor_wire",
            ShortcutCommand = "editor_wire",
            KeepOpen = true,
        },
        new()
        {
            Label = "Overlay Range",
            Icon = EditorIconId.ToolMeasure,
            Detail = $"{ctx.OverlayRange.ToString("0", CultureInfo.InvariantCulture)}u",
            Command = "toggle cl_editor_overlay_range 512 1024 2048 4096",
            KeepOpen = true,
        },
    };

    private static List<EditorContextMenuItem> BuildCameraSubmenu() => new()
    {
        new() { Label = "Frame Selection", Icon = EditorIconId.CursorLook, Command = "editor_camera frame" },
        EditorContextMenuItem.Separator(),
        new() { Label = "Save to Slot 1", Icon = EditorIconId.ActionSave, Command = "editor_camera save 1", KeepOpen = true },
        new() { Label = "Save to Slot 2", Icon = EditorIconId.ActionSave, Command = "editor_camera save 2", KeepOpen = true },
        new() { Label = "Go to Slot 1", Icon = EditorIconId.WorkspaceFly, Command = "editor_camera go 1" },
        new() { Label = "Go to Slot 2", Icon = EditorIconId.WorkspaceFly, Command = "editor_camera go 2" },
    };

    private static List<EditorContextMenuItem> BuildLightingSubmenu(in EditorContextMenuContext ctx) => new()
    {
        new()
        {
            Label = "Recompute Lightmaps",
            Icon = EditorIconId.ToolLight,
            Command = "editor_rebake",
            ShortcutCommand = "editor_rebake",
        },
        new()
        {
            Label = "Lighting Preview",
            Icon = EditorIconId.ToolLight,
            Command = "toggle cl_editor_lighting",
            Checked = ctx.LightingEnabled,
            KeepOpen = true,
        },
        new()
        {
            Label = "Traced Shadows in Bake",
            Icon = EditorIconId.ToolLight,
            Command = "toggle cl_editor_bake_shadows",
            Checked = ctx.BakeShadows,
            KeepOpen = true,
        },
        new()
        {
            Label = "Bounce Light",
            Icon = EditorIconId.ToolLight,
            Detail = $"{ctx.BakeBounces.ToString(CultureInfo.InvariantCulture)} bounces",
            Command = "toggle cl_editor_bake_bounce",
            Checked = ctx.BakeBounce,
            KeepOpen = true,
        },
        new()
        {
            Label = "Ambient Occlusion",
            Icon = EditorIconId.ToolLight,
            Command = "toggle cl_editor_ssao",
            Checked = ctx.AmbientOcclusion,
            KeepOpen = true,
        },
        EditorContextMenuItem.Separator(),
        new()
        {
            Label = "Compare Original BSP",
            Icon = EditorIconId.StatusWarning,
            Command = "editor_show_bsp",
            ShortcutCommand = "editor_show_bsp",
            Checked = ctx.ShowOriginalBsp,
            KeepOpen = true,
        },
        new()
        {
            Label = "Hide Entities Behind Walls",
            Icon = EditorIconId.ActionHide,
            Command = "toggle cl_editor_entity_occlusion",
            Checked = ctx.EntityOcclusion,
            KeepOpen = true,
        },
        new()
        {
            Label = "Texture Browser Thumbnails",
            Icon = EditorIconId.ToolShader,
            Command = "toggle cl_editor_thumbnails",
            Checked = ctx.BrowserThumbnails,
            KeepOpen = true,
        },
    };

    private static List<EditorContextMenuItem> BuildPrefabsSubmenu(bool hasSelection) => new()
    {
        new()
        {
            Label = "Save Selection as Prefab…",
            Icon = EditorIconId.ActionSave,
            Command = "editor_prefab save prefab1",
            Enabled = hasSelection,
            DisabledReason = hasSelection ? null : "Nothing selected",
        },
        new()
        {
            Label = "Place Prefab…",
            Icon = EditorIconId.ModePaste,
            Command = "editor_prefab place prefab1",
        },
        new()
        {
            Label = "List Prefabs",
            Icon = EditorIconId.ActionSearch,
            Command = "editor_prefab list",
            KeepOpen = true,
        },
    };

    private static List<EditorContextMenuItem> BuildMapSubmenu(in EditorContextMenuContext ctx)
    {
        var items = new List<EditorContextMenuItem>
        {
            new()
            {
                Label = "Save Map",
                Icon = EditorIconId.ActionSave,
                Detail = ctx.IsDirty ? "UNSAVED CHANGES" : "saved",
                Command = "editor_save",
                ShortcutCommand = "editor_save",
            },
            new()
            {
                Label = "Playtest",
                Icon = EditorIconId.WorkspacePlay,
                Command = "editor_playtest",
                ShortcutCommand = "editor_workspace play",
            },
            new()
            {
                Label = "Bots in Playtest",
                Icon = EditorIconId.ToolWaypoint,
                Detail = "2 bots",
                Command = "editor_bots 2",
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Undo",
                Icon = EditorIconId.ActionUndo,
                Detail = ctx.CanUndo ? ctx.UndoLabel : string.Empty,
                Command = "editor_undo",
                StaticShortcut = "Ctrl+Z",
                Enabled = ctx.CanUndo,
                DisabledReason = ctx.CanUndo ? null : "Nothing to undo",
            },
            new()
            {
                Label = "Redo",
                Icon = EditorIconId.ActionRedo,
                Detail = ctx.CanRedo ? ctx.RedoLabel : string.Empty,
                Command = "editor_redo",
                StaticShortcut = "Ctrl+Y",
                Enabled = ctx.CanRedo,
                DisabledReason = ctx.CanRedo ? null : "Nothing to redo",
            },
            new()
            {
                Label = "History (to console)",
                Icon = EditorIconId.ActionUndo,
                Command = "editor_history",
                KeepOpen = true,
            },
            EditorContextMenuItem.Separator(),
            new()
            {
                Label = "Create",
                Icon = EditorIconId.ModeCreate,
                Children = BuildCreateSubmenu(in ctx),
            },
            new()
            {
                Label = "Prefabs",
                Icon = EditorIconId.WorkspaceBlocks,
                Children = BuildPrefabsSubmenu(ctx.SelectionCount > 0),
            },
            new()
            {
                Label = "Map Info",
                Icon = EditorIconId.ActionSettings,
                Command = "editor_mapinfo",
                KeepOpen = true,
            },
        };
        return items;
    }

    private static void AssignDigitHints(IReadOnlyList<EditorContextMenuItem> items)
    {
        int digit = 1;
        for (int i = 0; i < items.Count; i++)
        {
            EditorContextMenuItem item = items[i];
            if (item.IsSeparator)
            {
                item.DigitHint = 0;
                continue;
            }

            item.DigitHint = digit <= 9 ? digit++ : 0;
            if (item.Children is { Count: > 0 } children)
                AssignDigitHints(children);
        }
    }

    private static string FmtNum(float value)
        => float.IsFinite(value) ? value.ToString("0.###", CultureInfo.InvariantCulture) : "0";
}
