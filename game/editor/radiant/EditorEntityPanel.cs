using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Docked Radiant workspace Entity List and Plain-Language Entity Inspector panel (backlog R5).
///
/// Combines two views inside one compact collapsible panel:
/// <list type="bullet">
///   <item><b>Entity List</b>: searchable, category-grouped list of map entities (<c>Spawns</c>,
///         <c>Items &amp; Weapons</c>, <c>Lights</c>, <c>Triggers &amp; Jump Pads</c>,
///         <c>Architecture / Brush Entities</c>, <c>Other</c>); clicking any row selects and flies to it.</item>
///   <item><b>Properties</b>: plain-language key/value editor displaying <c>"Plain name (raw_key)"</c>
///         beside every field, entity description from <see cref="EntityDefs"/>, spawnflag toggles, key
///         removal (<see cref="DeleteEntityKeyOp"/>), and an Add Key row (<see cref="SetEntityKeyOp"/>).</item>
/// </list>
/// Event/sync driven with zero <c>_Process</c> nodes and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorEntityPanel : EditorHudPanel
{
    public const float BaseWidthPx = 236f;

    private const string TabList = "list";
    private const string TabInspector = "inspector";
    private const int MaxDisplayedListRows = 256;

    private readonly bool _initialized;
    private readonly EditorSegmentedControl _tabStrip;

    // ---- Entity List tab ----
    private readonly VBoxContainer _listTab;
    private readonly LineEdit _searchInput;
    private readonly HBoxContainer _filterRow;
    private readonly OptionButton _categoryDropdown;
    private readonly Label _countLabel;
    private readonly ScrollContainer _listScroll;
    private readonly VBoxContainer _listRows;
    private readonly Label _listEmptyLabel;

    // ---- Plain-language Inspector tab ----
    private readonly VBoxContainer _inspectorTab;
    private readonly Label _entTitleLabel;
    private readonly Label _entDescLabel;
    private readonly ScrollContainer _propsScroll;
    private readonly VBoxContainer _propsContainer;
    private readonly HSeparator _addKeySep;
    private readonly Label _addKeyCaption;
    private readonly HBoxContainer _addKeyRow;
    private readonly LineEdit _newKeyInput;
    private readonly LineEdit _newValInput;
    private readonly EditorHudButton _addKeyBtn;

    private readonly List<LineEdit> _livePropertyInputs = new();

    private string _activeTab = TabList;
    private VmapDocument? _doc;
    private EntityDefs? _defs;
    private EditorEntityLabelStyle _labelStyle = EditorEntityLabelStyle.Both;
    private EditorEntityInspectorData _inspectorData = EditorEntityInspectorData.Empty;
    private int _lastGeomVersion = -1;
    private int _lastSelHash;
    private int _lastEntityCount = -1;
    private EditorEntityLabelStyle _lastLabelStyle = EditorEntityLabelStyle.Both;
    private bool _hasCache;

    public EditorEntityPanel() : this(null, null, null)
    {
    }

    public EditorEntityPanel(
        Func<IVmapOp, bool>? applyOpSink,
        Action<EditorEntityListEntry>? entitySelected,
        Action<string>? commandSink = null)
    {
        ApplyOpSink = applyOpSink;
        EntitySelected = entitySelected;
        CommandSink = commandSink;

        PanelId = "radiant.entity";
        Name = "EditorEntityPanel";

        _tabStrip = new EditorSegmentedControl
        {
            Name = "EntityTabStrip",
            ItemRole = EditorButtonRole.UnderlineTab,
        };
        _tabStrip.SetItems(new[]
        {
            new EditorSegmentItem(TabList, "Entity List", EditorIconId.ActionSearch, Tooltip: "Browse and jump to entities grouped by category"),
            new EditorSegmentItem(TabInspector, "Properties", EditorIconId.ToolEntity, Tooltip: "Inspect and edit plain-language entity keys"),
        });
        _tabStrip.Select(TabList, notify: false);
        _tabStrip.SelectionChanged += SelectTab;
        Body.AddChild(_tabStrip);

        // =========================================================================
        //  Tab 1: Grouped Searchable Entity List
        // =========================================================================
        _listTab = new VBoxContainer
        {
            Name = "EntityListTab",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_listTab);

        _searchInput = new LineEdit
        {
            Name = "EntitySearchInput",
            PlaceholderText = "Search spawns, weapons, lights, targetnames…",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _searchInput.TextChanged += _ => RebuildEntityList();
        _listTab.AddChild(_searchInput);

        _filterRow = new HBoxContainer
        {
            Name = "FilterRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _listTab.AddChild(_filterRow);

        _categoryDropdown = new OptionButton
        {
            Name = "CategoryDropdown",
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _categoryDropdown.AddItem("All categories", 0);
        for (int i = 0; i < EditorEntityCatalogModel.AllCategories.Count; i++)
        {
            EditorEntityCategory cat = EditorEntityCatalogModel.AllCategories[i];
            _categoryDropdown.AddItem(EditorEntityCatalogModel.CategoryLabel(cat), i + 1);
        }
        _categoryDropdown.ItemSelected += _ => RebuildEntityList();
        _filterRow.AddChild(_categoryDropdown);

        _countLabel = new Label
        {
            Name = "CountLabel",
            Text = "0",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _filterRow.AddChild(_countLabel);

        _listScroll = new ScrollContainer
        {
            Name = "EntityListScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _listTab.AddChild(_listScroll);

        _listRows = new VBoxContainer
        {
            Name = "EntityListRows",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _listScroll.AddChild(_listRows);

        _listEmptyLabel = new Label
        {
            Name = "EmptyLabel",
            Text = "No matching entities",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _listRows.AddChild(_listEmptyLabel);

        // =========================================================================
        //  Tab 2: Plain-Language Entity Inspector
        // =========================================================================
        _inspectorTab = new VBoxContainer
        {
            Name = "EntityInspectorTab",
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_inspectorTab);

        _entTitleLabel = new Label
        {
            Name = "EntityHeaderLabel",
            Text = "No entity selected",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorTab.AddChild(_entTitleLabel);

        _entDescLabel = new Label
        {
            Name = "EntityDescLabel",
            Text = EditorEntityInspectorData.Empty.Description,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorTab.AddChild(_entDescLabel);

        _propsScroll = new ScrollContainer
        {
            Name = "PropsScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _inspectorTab.AddChild(_propsScroll);

        _propsContainer = new VBoxContainer
        {
            Name = "PropsContainer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _propsScroll.AddChild(_propsContainer);

        _addKeySep = new HSeparator { Name = "AddKeySep", MouseFilter = MouseFilterEnum.Ignore };
        _inspectorTab.AddChild(_addKeySep);

        _addKeyCaption = new Label
        {
            Name = "AddKeyCaption",
            Text = "Add custom key",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorTab.AddChild(_addKeyCaption);

        _addKeyRow = new HBoxContainer
        {
            Name = "AddKeyRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorTab.AddChild(_addKeyRow);

        _newKeyInput = new LineEdit
        {
            Name = "NewKeyInput",
            PlaceholderText = "key",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _newKeyInput.TextSubmitted += _ => OnAddKeyPressed();
        _addKeyRow.AddChild(_newKeyInput);

        _newValInput = new LineEdit
        {
            Name = "NewValueInput",
            PlaceholderText = "value",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _newValInput.TextSubmitted += _ => OnAddKeyPressed();
        _addKeyRow.AddChild(_newValInput);

        _addKeyBtn = new EditorHudButton("Add", EditorIconId.ModeCreate, compact: true, scale: HudScale)
        {
            Name = "AddKeyButton",
            TooltipText = "Add or update this spawn key on the selected entity",
        };
        _addKeyBtn.Pressed += OnAddKeyPressed;
        _addKeyBtn.MouseEntered += () => EmitHover("Add Key", "Adds a new spawn key and value to the selected entity as one undoable edit.");
        _addKeyBtn.MouseExited += ClearHover;
        _addKeyRow.AddChild(_addKeyBtn);

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Undoable op sink wired to <c>EditorController.CommitOp</c> + world refresh.</summary>
    public Func<IVmapOp, bool>? ApplyOpSink { get; set; }

    /// <summary>Optional console command sink for entity placement helpers.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Invoked when the user clicks an entity in the list (host selects it and flies the camera there).</summary>
    public Action<EditorEntityListEntry>? EntitySelected { get; set; }

    /// <summary>Hover explanation signal mirrored into the Radiant status bar.</summary>
    public event Action<string>? HoverExplanationChanged;

    /// <summary>True while any text input in this panel owns keyboard focus.</summary>
    public bool HasTextInputFocus
    {
        get
        {
            if (_searchInput.HasFocus() || _newKeyInput.HasFocus() || _newValInput.HasFocus())
                return true;
            for (int i = 0; i < _livePropertyInputs.Count; i++)
            {
                if (GodotObject.IsInstanceValid(_livePropertyInputs[i]) && _livePropertyInputs[i].HasFocus())
                    return true;
            }
            return false;
        }
    }

    /// <summary>Switch directly to the Entity List tab (<c>L</c> shortcut).</summary>
    public void ShowEntityList()
    {
        SetCollapsed(false);
        SelectTab(TabList);
    }

    /// <summary>Switch directly to the Plain-Language Properties tab (<c>N</c> shortcut).</summary>
    public void ShowInspector()
    {
        SetCollapsed(false);
        SelectTab(TabInspector);
    }

    /// <summary>
    /// Incrementally synchronize entity list and inspector views from the live document and selection.
    /// Change-gated on document reference, geometry version, selection hash, and label style.
    /// </summary>
    public void Sync(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection,
        EntityDefs? defs = null,
        int geometryVersion = 0,
        EditorEntityLabelStyle labelStyle = EditorEntityLabelStyle.Both)
    {
        int selHash = ComputeEntitySelectionHash(selection);
        int entCount = doc?.Entities.Count ?? -1;
        if (_hasCache
            && ReferenceEquals(doc, _doc)
            && ReferenceEquals(defs, _defs)
            && geometryVersion == _lastGeomVersion
            && selHash == _lastSelHash
            && entCount == _lastEntityCount
            && labelStyle == _lastLabelStyle)
        {
            return;
        }

        _hasCache = true;
        _doc = doc;
        _defs = defs;
        _labelStyle = labelStyle;
        _lastGeomVersion = geometryVersion;
        _lastSelHash = selHash;
        _lastEntityCount = entCount;
        _lastLabelStyle = labelStyle;

        List<int> selectedIds = ExtractSelectedEntityIds(doc, selection);
        _inspectorData = EditorEntityCatalogModel.BuildEntityInspector(doc, selectedIds, defs, labelStyle);

        RebuildEntityList();
        if (!HasInspectorFieldFocus())
            RebuildInspectorRows();
    }

    /// <summary>Spawn a new point entity at <paramref name="origin"/> through <see cref="ApplyOpSink"/>.</summary>
    public bool SpawnEntity(string className, NVec3 origin, IReadOnlyDictionary<string, string>? extraKeys = null)
    {
        AddObjectsOp? op = EditorEntityCatalogModel.BuildSpawnEntityOp(className, origin, extraKeys);
        if (op is null)
            return false;
        bool ok = ApplyOpSink?.Invoke(op) == true;
        if (ok)
            _hasCache = false;
        return ok;
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        var sideBox = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceSolid,
            BorderColor = EditorHudPalette.Border,
            BorderWidthRight = 1,
            BorderWidthLeft = 0,
            BorderWidthTop = 0,
            BorderWidthBottom = 0,
            AntiAliasing = false,
        };
        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, sideBox);
        SetBodyPadding(EditorHudStyle.Px(10, s), EditorHudStyle.Px(8, s));
        CustomMinimumSize = new Vector2(EditorHudStyle.Px(BaseWidthPx, s), 0f);
        _tabStrip.HudScale = s;
        _addKeyBtn.HudScale = s;

        int sep = EditorHudStyle.Px(6, s);
        _listTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _inspectorTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _filterRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _listRows.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _propsContainer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _addKeyRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);

        _countLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _countLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _listEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _listEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _entTitleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _entTitleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _entTitleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _entDescLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _entDescLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _addKeyCaption.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _addKeyCaption.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        int scrollMinH = EditorHudStyle.Px(180, s);
        _listScroll.CustomMinimumSize = new Vector2(0f, scrollMinH);
        _propsScroll.CustomMinimumSize = new Vector2(0f, scrollMinH);
    }

    private void SelectTab(string tabId)
    {
        _activeTab = string.Equals(tabId, TabInspector, StringComparison.Ordinal) ? TabInspector : TabList;
        _tabStrip.Select(_activeTab, notify: false);
        _listTab.Visible = _activeTab == TabList;
        _inspectorTab.Visible = _activeTab == TabInspector;
    }

    private void RebuildEntityList()
    {
        ClearChildrenExcept(_listRows, _listEmptyLabel);

        EditorEntityCategory? catFilter = null;
        int catIdx = _categoryDropdown.Selected;
        if (catIdx > 0 && catIdx - 1 < EditorEntityCatalogModel.AllCategories.Count)
            catFilter = EditorEntityCatalogModel.AllCategories[catIdx - 1];

        List<EditorEntityListEntry> entries = EditorEntityCatalogModel.BuildEntityList(
            _doc, _defs, _searchInput.Text, catFilter, _labelStyle);

        _countLabel.Text = entries.Count.ToString(CultureInfo.InvariantCulture);
        _listEmptyLabel.Visible = entries.Count == 0;
        if (entries.Count == 0)
            return;

        float s = HudScale;
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int shown = Math.Min(entries.Count, MaxDisplayedListRows);

        EditorEntityCategory? lastCat = null;
        for (int i = 0; i < shown; i++)
        {
            EditorEntityListEntry entry = entries[i];
            if (!lastCat.HasValue || lastCat.Value != entry.Category)
            {
                lastCat = entry.Category;
                var heading = new Label
                {
                    Text = entry.CategoryLabel.ToUpperInvariant(),
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                heading.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
                heading.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
                if (EditorHudStyle.BoldFont is { } bold)
                    heading.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
                _listRows.AddChild(heading);
            }

            bool isSelected = _inspectorData.SelectedEntityIds.Contains(entry.EntityId);
            var btn = new EditorHudButton(entry.DisplayLabel, entry.Icon, compact: true, scale: s)
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ContentAlignment = BoxContainer.AlignmentMode.Begin,
                Role = EditorButtonRole.Flat,
                IsActive = isSelected,
                TooltipText = $"Click to select {entry.DisplayLabel} and fly camera to ({entry.WorldPos.X:0}, {entry.WorldPos.Y:0}, {entry.WorldPos.Z:0})",
            };
            btn.Pressed += () =>
            {
                EntitySelected?.Invoke(entry);
                ShowInspector();
            };
            btn.MouseEntered += () => EmitHover(
                entry.PlainClassName,
                $"Click to select {entry.ClassName} #{entry.EntityId} and focus it in the camera.");
            btn.MouseExited += ClearHover;
            _listRows.AddChild(btn);
        }

        if (entries.Count > shown)
        {
            var more = new Label
            {
                Text = $"Showing first {shown} of {entries.Count} — narrow your search to see the rest.",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            more.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            more.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            _listRows.AddChild(more);
        }

        SyncInteractivity();
    }

    private void RebuildInspectorRows()
    {
        _livePropertyInputs.Clear();
        ClearChildren(_propsContainer);

        _entTitleLabel.Text = _inspectorData.HeaderDisplay;
        _entDescLabel.Text = string.IsNullOrWhiteSpace(_inspectorData.Description)
            ? "No class description in entities.ent."
            : _inspectorData.Description;

        bool hasSel = _inspectorData.HasSelection;
        _newKeyInput.Editable = hasSel;
        _newValInput.Editable = hasSel;
        _addKeyBtn.Disabled = !hasSel;

        if (!hasSel)
            return;

        float s = HudScale;
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        bool addedAvailableHeading = false;

        for (int i = 0; i < _inspectorData.Properties.Count; i++)
        {
            EditorEntityPropertyRow row = _inspectorData.Properties[i];
            if (!row.IsSet && !addedAvailableHeading)
            {
                addedAvailableHeading = true;
                _propsContainer.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
                var availHeader = new Label
                {
                    Text = "AVAILABLE KEYS (FROM ENTITIES.ENT)",
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                availHeader.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
                availHeader.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
                _propsContainer.AddChild(availHeader);
            }

            var block = new VBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            block.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));

            var labelRow = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            var lbl = new Label
            {
                Text = row.DisplayLabel,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ClipText = true,
                TooltipText = string.IsNullOrWhiteSpace(row.Help) ? row.DisplayLabel : $"{row.DisplayLabel}\n{row.Help}",
                MouseFilter = MouseFilterEnum.Pass,
            };
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, row.IsSet ? EditorHudPalette.Text : EditorHudPalette.DimText);
            lbl.MouseEntered += () => EmitHover(row.DisplayLabel, string.IsNullOrWhiteSpace(row.Help) ? $"Edit spawn key '{row.RawKey}'." : row.Help);
            lbl.MouseExited += ClearHover;
            labelRow.AddChild(lbl);

            if (row.IsSet && !row.IsReadOnly)
            {
                string keyToDelete = row.RawKey;
                var delBtn = new EditorHudButton(label: null, icon: EditorIconId.Close, compact: true, scale: s)
                {
                    TooltipText = $"Remove '{row.RawKey}' key",
                };
                delBtn.Pressed += () => CommitDeleteKey(keyToDelete);
                delBtn.MouseEntered += () => EmitHover($"Remove {row.RawKey}", $"Deletes '{row.RawKey}' from the selected entity in one undoable step.");
                delBtn.MouseExited += ClearHover;
                labelRow.AddChild(delBtn);
            }
            block.AddChild(labelRow);

            var input = new LineEdit
            {
                Text = row.IsMixed ? string.Empty : row.Value,
                PlaceholderText = row.IsMixed ? EditorInspectorModel.MixedLabel : (row.IsSet ? string.Empty : $"({row.Kind})"),
                Editable = !row.IsReadOnly,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TooltipText = row.Help,
            };
            string rawKey = row.RawKey;
            string initialText = input.Text;
            if (!row.IsReadOnly)
            {
                input.TextSubmitted += txt => CommitSetKey(rawKey, txt);
                input.FocusExited += () =>
                {
                    if (!string.Equals(input.Text, initialText, StringComparison.Ordinal))
                        CommitSetKey(rawKey, input.Text);
                };
            }
            _livePropertyInputs.Add(input);
            block.AddChild(input);

            _propsContainer.AddChild(block);
        }

        if (_inspectorData.Flags.Count > 0)
        {
            _propsContainer.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
            var flagsHeader = new Label
            {
                Text = "OPTION FLAGS (SPAWNFLAGS)",
                MouseFilter = MouseFilterEnum.Ignore,
            };
            flagsHeader.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
            flagsHeader.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
            _propsContainer.AddChild(flagsHeader);

            for (int i = 0; i < _inspectorData.Flags.Count; i++)
            {
                EditorEntityFlagRow flag = _inspectorData.Flags[i];
                int bitValue = flag.BitValue;
                var cb = new CheckBox
                {
                    Text = flag.IsMixed ? $"{flag.Name} (mixed)" : flag.Name,
                    ButtonPressed = flag.IsEnabled,
                    FocusMode = FocusModeEnum.None,
                    TooltipText = string.IsNullOrWhiteSpace(flag.Help) ? $"Bit {flag.Bit} (value {flag.BitValue})" : flag.Help,
                };
                cb.Pressed += () => CommitToggleFlag(bitValue);
                cb.MouseEntered += () => EmitHover(flag.Name, string.IsNullOrWhiteSpace(flag.Help) ? $"Toggles spawnflags bit {flag.Bit}." : flag.Help);
                cb.MouseExited += ClearHover;
                _propsContainer.AddChild(cb);
            }
        }

        SyncInteractivity();
    }

    private void CommitSetKey(string rawKey, string newValue)
    {
        if (_doc is null || _inspectorData.SelectedEntityIds.Count == 0)
            return;

        IVmapOp? op = EditorEntityCatalogModel.BuildSetEntityKeyOp(_doc, _inspectorData.SelectedEntityIds, rawKey, newValue);
        if (op is not null && ApplyOpSink?.Invoke(op) == true)
        {
            _hasCache = false;
            _inspectorData = EditorEntityCatalogModel.BuildEntityInspector(_doc, _inspectorData.SelectedEntityIds, _defs, _labelStyle);
            RebuildInspectorRows();
        }
    }

    private void CommitDeleteKey(string rawKey)
    {
        if (_doc is null || _inspectorData.SelectedEntityIds.Count == 0)
            return;

        IVmapOp? op = EditorEntityCatalogModel.BuildDeleteEntityKeyOp(_doc, _inspectorData.SelectedEntityIds, rawKey);
        if (op is not null && ApplyOpSink?.Invoke(op) == true)
        {
            _hasCache = false;
            _inspectorData = EditorEntityCatalogModel.BuildEntityInspector(_doc, _inspectorData.SelectedEntityIds, _defs, _labelStyle);
            RebuildInspectorRows();
        }
    }

    private void CommitToggleFlag(int bitValue)
    {
        if (_doc is null || _inspectorData.SelectedEntityIds.Count == 0)
            return;

        IVmapOp? op = EditorEntityCatalogModel.BuildToggleSpawnflagOp(_doc, _inspectorData.SelectedEntityIds, bitValue);
        if (op is not null && ApplyOpSink?.Invoke(op) == true)
        {
            _hasCache = false;
            _inspectorData = EditorEntityCatalogModel.BuildEntityInspector(_doc, _inspectorData.SelectedEntityIds, _defs, _labelStyle);
            RebuildInspectorRows();
        }
    }

    private void OnAddKeyPressed()
    {
        string key = _newKeyInput.Text?.Trim() ?? string.Empty;
        string val = _newValInput.Text ?? string.Empty;
        if (key.Length == 0 || val.Length == 0)
            return;

        CommitSetKey(key, val);
        _newKeyInput.Text = string.Empty;
        _newValInput.Text = string.Empty;
    }

    private bool HasInspectorFieldFocus()
    {
        for (int i = 0; i < _livePropertyInputs.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_livePropertyInputs[i]) && _livePropertyInputs[i].HasFocus())
                return true;
        }
        return false;
    }

    private void EmitHover(string label, string explanation)
        => HoverExplanationChanged?.Invoke(EditorRadiantStatusModel.FormatHoverExplanation(label, explanation));

    private void ClearHover()
        => HoverExplanationChanged?.Invoke(string.Empty);

    private static List<int> ExtractSelectedEntityIds(VmapDocument? doc, IReadOnlyList<VmapSelection>? selection)
    {
        var ids = new List<int>();
        if (doc is null || selection is null)
            return ids;

        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            if (s.Kind == VmapSelectionKind.Entity && s.EntityId != 0 && !ids.Contains(s.EntityId))
            {
                ids.Add(s.EntityId);
            }
            else if (s.Kind is VmapSelectionKind.Brush or VmapSelectionKind.Face && s.BrushId != 0)
            {
                if (doc.OwnerOfBrush(s.BrushId) is { } owner && !ids.Contains(owner.Id))
                    ids.Add(owner.Id);
            }
        }
        return ids;
    }

    private static int ComputeEntitySelectionHash(IReadOnlyList<VmapSelection>? selection)
    {
        if (selection is null || selection.Count == 0)
            return 0;
        var hc = new HashCode();
        hc.Add(selection.Count);
        for (int i = 0; i < selection.Count; i++)
        {
            hc.Add(selection[i].Kind);
            hc.Add(selection[i].EntityId);
            hc.Add(selection[i].BrushId);
        }
        return hc.ToHashCode();
    }

    private static void ClearChildren(Node parent)
    {
        while (parent.GetChildCount() > 0)
        {
            Node child = parent.GetChild(0);
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static void ClearChildrenExcept(Node parent, Node keep)
    {
        for (int i = parent.GetChildCount() - 1; i >= 0; i--)
        {
            Node child = parent.GetChild(i);
            if (ReferenceEquals(child, keep))
                continue;
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }
}
