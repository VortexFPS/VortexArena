using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Floating Control-based Find &amp; Replace dialog for the map editor (backlog T8, overhaul plan §9).
///
/// Hosts two tabs built on <see cref="EditorHudStyle"/> and <see cref="EditorHudWidgets"/>:
/// <list type="bullet">
///   <item><b>Textures</b>: live-counted Find / Replace material fields, Scope selector
///         (<c>Whole Map</c> / <c>Selection</c> / <c>Visible</c>), exact-match &amp; patch options,
///         <c>Select Matches</c>, and single-op undoable <c>Replace All</c>.</item>
///   <item><b>Entities</b>: live-filtered Classname / Key / Value inputs, scrollable result rows that fly
///         the camera directly to the entity and select it on click, and <c>Select All Matches</c>.</item>
/// </list>
/// Completely event-driven: zero <c>_Process</c> nodes and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorFindReplaceDialog : Control
{
    private const float BaseWidth = 480f;
    private const float BaseMaxEntityListHeight = 240f;
    private const float TopOffsetPx = 56f;
    private const float RightMarginPx = 16f;
    private const int MaxDisplayedEntities = 128;

    private const string TabTextures = "textures";
    private const string TabEntities = "entities";

    private const string ScopeMap = "map";
    private const string ScopeSelection = "selection";
    private const string ScopeVisible = "visible";

    private readonly PanelContainer _window;
    private readonly VBoxContainer _outer;

    // Header
    private readonly PanelContainer _headerBar;
    private readonly HBoxContainer _headerRow;
    private readonly EditorIconRect _headerIcon;
    private readonly Label _headerTitle;
    private readonly EditorHudButton _closeButton;

    // Body
    private readonly MarginContainer _bodyMargin;
    private readonly VBoxContainer _body;
    private readonly EditorSegmentedControl _tabStrip;

    // ---- Texture tab ----
    private readonly VBoxContainer _textureTab;
    private readonly Label _findMatCaption;
    private readonly HBoxContainer _findMatRow;
    private readonly LineEdit _findMatInput;
    private readonly EditorHudButton _pickCurrentMatBtn;
    private readonly Label _replaceMatCaption;
    private readonly LineEdit _replaceMatInput;
    private readonly HBoxContainer _scopeRow;
    private readonly Label _scopeCaption;
    private readonly EditorSegmentedControl _scopeStrip;
    private readonly HBoxContainer _texOptionsRow;
    private readonly CheckBox _exactMatchCheck;
    private readonly CheckBox _includePatchesCheck;
    private readonly PanelContainer _previewBar;
    private readonly Label _previewLabel;
    private readonly HBoxContainer _texActionsRow;
    private readonly EditorHudButton _selectTexMatchesBtn;
    private readonly EditorHudButton _replaceAllBtn;

    // ---- Entity tab ----
    private readonly VBoxContainer _entityTab;
    private readonly Label _clsCaption;
    private readonly LineEdit _clsInput;
    private readonly HBoxContainer _kvRow;
    private readonly VBoxContainer _keyCol;
    private readonly Label _keyCaption;
    private readonly LineEdit _keyInput;
    private readonly VBoxContainer _valCol;
    private readonly Label _valCaption;
    private readonly LineEdit _valInput;
    private readonly HBoxContainer _entMetaRow;
    private readonly Label _entCountLabel;
    private readonly EditorHudButton _selectAllEntsBtn;
    private readonly ScrollContainer _entScroll;
    private readonly VBoxContainer _entList;
    private readonly Label _entEmptyLabel;

    private readonly List<EntityRowView> _entityRows = new();

    private TextureReplacePreview _currentTexPreview = TextureReplacePreview.Empty;
    private IReadOnlyList<EntityFindResult> _currentEntityMatches = Array.Empty<EntityFindResult>();
    private string _activeTab = TabTextures;
    private FindReplaceScope _scope = FindReplaceScope.Map;
    private float _hudScale = 1f;

    public EditorFindReplaceDialog()
    {
        Name = "EditorFindReplaceDialog";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _window = new PanelContainer
        {
            Name = "FindReplaceWindow",
            MouseFilter = MouseFilterEnum.Stop,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            GrowHorizontal = GrowDirection.Both,
            GrowVertical = GrowDirection.End,
        };
        AddChild(_window);

        _outer = new VBoxContainer { Name = "Outer", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _window.AddChild(_outer);

        // ---- Header ----
        _headerBar = new PanelContainer { Name = "HeaderBar", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddChild(_headerBar);

        _headerRow = new HBoxContainer { Name = "HeaderRow", MouseFilter = MouseFilterEnum.Ignore };
        _headerBar.AddChild(_headerRow);

        _headerIcon = new EditorIconRect(EditorIconId.ActionSearch, 14f, EditorHudPalette.Accent);
        _headerRow.AddChild(_headerIcon);

        _headerTitle = new Label
        {
            Name = "Title",
            Text = "Find & Replace",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_headerTitle);

        _closeButton = new EditorHudButton(label: null, icon: EditorIconId.Close, compact: true, scale: _hudScale)
        {
            Name = "CloseButton",
            TooltipText = "Close Find & Replace (Esc)",
        };
        _closeButton.Pressed += Close;
        _headerRow.AddChild(_closeButton);

        // ---- Body ----
        _bodyMargin = new MarginContainer { Name = "BodyMargin", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddChild(_bodyMargin);

        _body = new VBoxContainer { Name = "Body", MouseFilter = MouseFilterEnum.Ignore };
        _bodyMargin.AddChild(_body);

        _tabStrip = new EditorSegmentedControl { Name = "TabStrip" };
        _tabStrip.SetItems(new[]
        {
            new EditorSegmentItem(TabTextures, "Textures", EditorIconId.ToolShader, Tooltip: "Find and replace face & patch materials"),
            new EditorSegmentItem(TabEntities, "Entities", EditorIconId.ToolEntity, Tooltip: "Find entities by classname, key, or value"),
        });
        _tabStrip.Select(TabTextures, notify: false);
        _tabStrip.SelectionChanged += OnTabChanged;
        _body.AddChild(_tabStrip);

        // =========================================================================
        //  Textures Tab
        // =========================================================================
        _textureTab = new VBoxContainer { Name = "TextureTab", MouseFilter = MouseFilterEnum.Ignore };
        _body.AddChild(_textureTab);

        _findMatCaption = MakeCaption("Find material");
        _textureTab.AddChild(_findMatCaption);

        _findMatRow = new HBoxContainer { Name = "FindMatRow", MouseFilter = MouseFilterEnum.Ignore };
        _textureTab.AddChild(_findMatRow);

        _findMatInput = new LineEdit
        {
            Name = "FindMaterialInput",
            PlaceholderText = "e.g. textures/exx/wall01 or wall",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _findMatInput.TextChanged += _ => RefreshTexturePreview();
        _findMatInput.TextSubmitted += _ => OnReplaceAllPressed();
        _findMatRow.AddChild(_findMatInput);

        _pickCurrentMatBtn = new EditorHudButton(label: "From sel", icon: EditorIconId.ToolShader, compact: true, scale: _hudScale)
        {
            Name = "UseSelectedMaterialBtn",
            TooltipText = "Copy material from the selected face or picked shader",
        };
        _pickCurrentMatBtn.Pressed += OnFillFromSelection;
        _findMatRow.AddChild(_pickCurrentMatBtn);

        _replaceMatCaption = MakeCaption("Replace with");
        _textureTab.AddChild(_replaceMatCaption);

        _replaceMatInput = new LineEdit
        {
            Name = "ReplaceMaterialInput",
            PlaceholderText = "e.g. textures/exx/floor02",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _replaceMatInput.TextChanged += _ => UpdateTextureActionButtons();
        _replaceMatInput.TextSubmitted += _ => OnReplaceAllPressed();
        _textureTab.AddChild(_replaceMatInput);

        _scopeRow = new HBoxContainer { Name = "ScopeRow", MouseFilter = MouseFilterEnum.Ignore };
        _textureTab.AddChild(_scopeRow);

        _scopeCaption = MakeCaption("Scope");
        _scopeCaption.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        _scopeRow.AddChild(_scopeCaption);

        _scopeStrip = new EditorSegmentedControl { Name = "ScopeStrip" };
        _scopeStrip.SetItems(new[]
        {
            new EditorSegmentItem(ScopeMap, "Whole Map", Tooltip: "Search every brush and patch in the map"),
            new EditorSegmentItem(ScopeSelection, "Selection", Tooltip: "Search only within the current selection"),
            new EditorSegmentItem(ScopeVisible, "Visible", Tooltip: "Search only visible (unhidden / in-region) geometry"),
        });
        _scopeStrip.Select(ScopeMap, notify: false);
        _scopeStrip.SelectionChanged += OnScopeChanged;
        _scopeRow.AddChild(_scopeStrip);

        _texOptionsRow = new HBoxContainer { Name = "TexOptionsRow", MouseFilter = MouseFilterEnum.Ignore };
        _textureTab.AddChild(_texOptionsRow);

        _exactMatchCheck = new CheckBox
        {
            Name = "ExactMatchCheck",
            Text = "Exact path match",
            ButtonPressed = false,
            FocusMode = FocusModeEnum.None,
        };
        _exactMatchCheck.Toggled += _ => RefreshTexturePreview();
        _texOptionsRow.AddChild(_exactMatchCheck);

        _includePatchesCheck = new CheckBox
        {
            Name = "IncludePatchesCheck",
            Text = "Include patches",
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
        };
        _includePatchesCheck.Toggled += _ => RefreshTexturePreview();
        _texOptionsRow.AddChild(_includePatchesCheck);

        _previewBar = new PanelContainer { Name = "PreviewBar", MouseFilter = MouseFilterEnum.Ignore };
        _textureTab.AddChild(_previewBar);

        _previewLabel = new Label
        {
            Name = "PreviewLabel",
            Text = "Enter a material name to preview matches",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _previewBar.AddChild(_previewLabel);

        _texActionsRow = new HBoxContainer { Name = "TexActionsRow", MouseFilter = MouseFilterEnum.Ignore };
        _textureTab.AddChild(_texActionsRow);

        _selectTexMatchesBtn = new EditorHudButton(label: "Select Matches", icon: EditorIconId.ToolSelect, compact: false, scale: _hudScale)
        {
            Name = "SelectMatchesButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Select every matched brush face and patch",
        };
        _selectTexMatchesBtn.Pressed += OnSelectTextureMatchesPressed;
        _texActionsRow.AddChild(_selectTexMatchesBtn);

        _replaceAllBtn = new EditorHudButton(label: "Replace All", icon: EditorIconId.StatusOk, compact: false, scale: _hudScale)
        {
            Name = "ReplaceAllButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            IsActive = true,
            TooltipText = "Replace all matched materials in one undoable step",
        };
        _replaceAllBtn.Pressed += OnReplaceAllPressed;
        _texActionsRow.AddChild(_replaceAllBtn);

        // =========================================================================
        //  Entities Tab
        // =========================================================================
        _entityTab = new VBoxContainer { Name = "EntityTab", Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _body.AddChild(_entityTab);

        _clsCaption = MakeCaption("Classname filter");
        _entityTab.AddChild(_clsCaption);

        _clsInput = new LineEdit
        {
            Name = "ClassnameInput",
            PlaceholderText = "e.g. info_player, weapon_, light, trigger_push",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _clsInput.TextChanged += _ => RefreshEntityMatches();
        _entityTab.AddChild(_clsInput);

        _kvRow = new HBoxContainer { Name = "KeyValueRow", MouseFilter = MouseFilterEnum.Ignore };
        _entityTab.AddChild(_kvRow);

        _keyCol = new VBoxContainer
        {
            Name = "KeyColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _kvRow.AddChild(_keyCol);

        _keyCaption = MakeCaption("Key filter");
        _keyCol.AddChild(_keyCaption);

        _keyInput = new LineEdit
        {
            Name = "KeyInput",
            PlaceholderText = "e.g. target, targetname",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _keyInput.TextChanged += _ => RefreshEntityMatches();
        _keyCol.AddChild(_keyInput);

        _valCol = new VBoxContainer
        {
            Name = "ValueColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _kvRow.AddChild(_valCol);

        _valCaption = MakeCaption("Value filter");
        _valCol.AddChild(_valCaption);

        _valInput = new LineEdit
        {
            Name = "ValueInput",
            PlaceholderText = "e.g. pad_mid, 300",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _valInput.TextChanged += _ => RefreshEntityMatches();
        _valCol.AddChild(_valInput);

        _entMetaRow = new HBoxContainer { Name = "EntityMetaRow", MouseFilter = MouseFilterEnum.Ignore };
        _entityTab.AddChild(_entMetaRow);

        _entCountLabel = new Label
        {
            Name = "EntityCountLabel",
            Text = "0 entities",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _entMetaRow.AddChild(_entCountLabel);

        _selectAllEntsBtn = new EditorHudButton(label: "Select All Matches", icon: EditorIconId.ToolSelect, compact: true, scale: _hudScale)
        {
            Name = "SelectAllEntitiesButton",
            TooltipText = "Select every matching entity in the list",
        };
        _selectAllEntsBtn.Pressed += OnSelectAllEntitiesPressed;
        _entMetaRow.AddChild(_selectAllEntsBtn);

        _entScroll = new ScrollContainer
        {
            Name = "EntityScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _entityTab.AddChild(_entScroll);

        _entList = new VBoxContainer
        {
            Name = "EntityList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _entScroll.AddChild(_entList);

        _entEmptyLabel = new Label
        {
            Name = "EntityEmptyLabel",
            Text = "No matching entities",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _entList.AddChild(_entEmptyLabel);

        ApplyStyle();
    }

    /// <summary>True while the Find &amp; Replace dialog is open.</summary>
    public bool IsOpen => Visible;

    /// <summary>True when one of the dialog's text inputs currently owns keyboard focus.</summary>
    public bool HasTextInputFocus =>
        IsOpen && (_findMatInput.HasFocus()
                   || _replaceMatInput.HasFocus()
                   || _clsInput.HasFocus()
                   || _keyInput.HasFocus()
                   || _valInput.HasFocus());

    /// <summary>Provider returning the active <see cref="EditorController"/>.</summary>
    public Func<EditorController?>? ControllerProvider { get; set; }

    /// <summary>Sink committing an undoable <see cref="IVmapOp"/> and refreshing the live editor world.</summary>
    public Func<IVmapOp, bool>? ApplyOpSink { get; set; }

    /// <summary>Callback flying the camera to <c>(focusPos, lookAtPos)</c>.</summary>
    public Action<NVec3, NVec3>? FlyToCallback { get; set; }

    /// <summary>Optional confirmation toast callback.</summary>
    public Action<string, EditorTone>? ToastCallback { get; set; }

    /// <summary>Raised whenever the dialog opens or closes.</summary>
    public event Action? StateChanged;

    /// <summary>Open the dialog (optionally switching directly to <c>"textures"</c> or <c>"entities"</c>).</summary>
    public void Open(string? initialTab = null)
    {
        if (!string.IsNullOrWhiteSpace(initialTab))
        {
            string tok = initialTab.Trim().ToLowerInvariant();
            if (tok is "ent" or "entity" or "entities")
                SelectTab(TabEntities);
            else if (tok is "tex" or "texture" or "textures" or "mat" or "material")
                SelectTab(TabTextures);
        }

        if (_activeTab == TabTextures && string.IsNullOrWhiteSpace(_findMatInput.Text))
            TrySeedFindMaterialFromController();

        bool wasOpen = Visible;
        Visible = true;
        RefreshLive();

        if (_activeTab == TabTextures)
        {
            _findMatInput.GrabFocus();
            _findMatInput.SelectAll();
        }
        else
        {
            _clsInput.GrabFocus();
            _clsInput.SelectAll();
        }

        if (!wasOpen)
            StateChanged?.Invoke();
    }

    /// <summary>Close the dialog.</summary>
    public void Close()
    {
        if (!Visible)
            return;
        Visible = false;
        StateChanged?.Invoke();
    }

    /// <summary>Toggle the dialog open or closed.</summary>
    public void Toggle(string? initialTab = null)
    {
        if (Visible && string.IsNullOrWhiteSpace(initialTab))
            Close();
        else
            Open(initialTab);
    }

    /// <summary>Re-run the active tab's live query against the current document and selection.</summary>
    public void RefreshLive()
    {
        if (!Visible)
            return;
        if (_activeTab == TabTextures)
            RefreshTexturePreview();
        else
            RefreshEntityMatches();
    }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        ApplyStyle();
    }

    // ---- Tab & Scope switching ----

    private void OnTabChanged(string id) => SelectTab(id);

    private void SelectTab(string tabId)
    {
        _activeTab = string.Equals(tabId, TabEntities, StringComparison.Ordinal) ? TabEntities : TabTextures;
        _tabStrip.Select(_activeTab, notify: false);
        _textureTab.Visible = _activeTab == TabTextures;
        _entityTab.Visible = _activeTab == TabEntities;

        if (Visible)
        {
            RefreshLive();
            if (_activeTab == TabTextures)
                _findMatInput.GrabFocus();
            else
                _clsInput.GrabFocus();
        }
    }

    private void OnScopeChanged(string id)
    {
        _scope = id switch
        {
            ScopeSelection => FindReplaceScope.Selection,
            ScopeVisible => FindReplaceScope.Visible,
            _ => FindReplaceScope.Map,
        };
        RefreshTexturePreview();
    }

    // ---- Texture tab logic ----

    private void TrySeedFindMaterialFromController()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        if (ctrl is null)
            return;

        string? seed = ResolveSelectedOrPickedMaterial(ctrl);
        if (!string.IsNullOrWhiteSpace(seed))
            _findMatInput.Text = seed;
    }

    private void OnFillFromSelection()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        if (ctrl is null)
            return;

        string? seed = ResolveSelectedOrPickedMaterial(ctrl);
        if (string.IsNullOrWhiteSpace(seed))
        {
            ToastCallback?.Invoke("No face material selected or picked", EditorTone.Warn);
            return;
        }

        _findMatInput.Text = seed;
        RefreshTexturePreview();
    }

    private static string? ResolveSelectedOrPickedMaterial(EditorController ctrl)
    {
        if (ctrl.Document is { } doc && ctrl.Session is { Selection.Count: > 0 } session)
        {
            for (int i = 0; i < session.Selection.Count; i++)
            {
                VmapSelection s = session.Selection[i];
                if (s.Kind == VmapSelectionKind.Face
                    && doc.FindBrush(s.BrushId) is { } fb
                    && s.FaceIndex >= 0 && s.FaceIndex < fb.Faces.Count
                    && !string.IsNullOrWhiteSpace(fb.Faces[s.FaceIndex].Material))
                {
                    return fb.Faces[s.FaceIndex].Material;
                }
                if (s.Kind == VmapSelectionKind.Brush
                    && doc.FindBrush(s.BrushId) is { Faces.Count: > 0 } bb)
                {
                    for (int f = 0; f < bb.Faces.Count; f++)
                    {
                        if (!string.IsNullOrWhiteSpace(bb.Faces[f].Material)
                            && !VmapBrush.IsToolMaterial(bb.Faces[f].Material))
                        {
                            return bb.Faces[f].Material;
                        }
                    }
                }
                if (s.Kind == VmapSelectionKind.Patch
                    && doc.FindPatch(s.PatchId) is { } p
                    && !string.IsNullOrWhiteSpace(p.Material))
                {
                    return p.Material;
                }
            }
        }

        return !string.IsNullOrWhiteSpace(ctrl.PickedMaterial) ? ctrl.PickedMaterial : null;
    }

    private void RefreshTexturePreview()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        string find = _findMatInput.Text?.Trim() ?? string.Empty;

        if (ctrl?.Document is not { } doc || find.Length == 0)
        {
            _currentTexPreview = TextureReplacePreview.Empty;
            _previewLabel.Text = find.Length == 0
                ? "Enter a material name to preview matches"
                : "No document open";
            _previewLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            UpdateTextureActionButtons();
            return;
        }

        _currentTexPreview = VmapFindReplace.PreviewTextureReplace(
            doc,
            find,
            _scope,
            ctrl.Session?.Selection,
            ctrl.Visibility,
            exactMatch: _exactMatchCheck.ButtonPressed,
            includePatches: _includePatchesCheck.ButtonPressed);

        _previewLabel.Text = _currentTexPreview.FormatSummary();
        _previewLabel.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _currentTexPreview.TotalCount > 0 ? EditorHudPalette.Good : EditorHudPalette.Warn);
        UpdateTextureActionButtons();
    }

    private void UpdateTextureActionButtons()
    {
        bool hasMatches = _currentTexPreview.TotalCount > 0;
        bool hasReplace = !string.IsNullOrWhiteSpace(_replaceMatInput.Text);
        _selectTexMatchesBtn.Disabled = !hasMatches;
        _replaceAllBtn.Disabled = !hasMatches || !hasReplace;
    }

    private void OnSelectTextureMatchesPressed()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        if (ctrl is null || _currentTexPreview.TotalCount == 0)
            return;

        var selections = new List<VmapSelection>(_currentTexPreview.Matches.Count);
        for (int i = 0; i < _currentTexPreview.Matches.Count; i++)
            selections.Add(_currentTexPreview.Matches[i].ToSelection());

        if (ctrl.SetSelection(selections, "Find: select texture matches"))
            ToastCallback?.Invoke($"Selected {selections.Count} matching surface{(selections.Count == 1 ? "" : "s")}", EditorTone.Info);
    }

    private void OnReplaceAllPressed()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        string replace = _replaceMatInput.Text?.Trim() ?? string.Empty;
        if (ctrl?.Document is null || replace.Length == 0 || _currentTexPreview.TotalCount == 0)
            return;

        IVmapOp? op = VmapFindReplace.BuildTextureReplaceOp(_currentTexPreview, replace);
        if (op is null)
        {
            ToastCallback?.Invoke("All matched surfaces already use that material", EditorTone.Info);
            return;
        }

        bool applied = ApplyOpSink is not null
            ? ApplyOpSink(op)
            : ctrl.CommitOp(op);

        if (!applied)
        {
            ToastCallback?.Invoke("Texture replacement refused", EditorTone.Warn);
            return;
        }

        ToastCallback?.Invoke(op.Describe(), EditorTone.Good);
        RefreshTexturePreview();
    }

    // ---- Entity tab logic ----

    private void RefreshEntityMatches()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        if (ctrl?.Document is not { } doc)
        {
            _currentEntityMatches = Array.Empty<EntityFindResult>();
            RebuildEntityRows();
            return;
        }

        _currentEntityMatches = VmapFindReplace.FindEntities(
            doc,
            _clsInput.Text,
            _keyInput.Text,
            _valInput.Text);
        RebuildEntityRows();
    }

    private void RebuildEntityRows()
    {
        for (int i = 0; i < _entityRows.Count; i++)
        {
            _entList.RemoveChild(_entityRows[i].Button);
            _entityRows[i].Button.QueueFree();
        }
        _entityRows.Clear();

        int total = _currentEntityMatches.Count;
        _selectAllEntsBtn.Disabled = total == 0;
        _entEmptyLabel.Visible = total == 0;

        if (total == 0)
        {
            _entCountLabel.Text = "No matching entities";
            return;
        }

        int shown = Math.Min(total, MaxDisplayedEntities);
        _entCountLabel.Text = shown < total
            ? string.Create(CultureInfo.InvariantCulture, $"Showing {shown} of {total} entities")
            : string.Create(CultureInfo.InvariantCulture, $"{total} {(total == 1 ? "entity" : "entities")}");

        int fontPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        for (int i = 0; i < shown; i++)
        {
            EntityFindResult item = _currentEntityMatches[i];
            var btn = new Button
            {
                Text = item.Summary,
                Alignment = HorizontalAlignment.Left,
                ClipText = true,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TooltipText = $"Click to fly to {item.ClassName} #{item.EntityId} and select it",
            };
            btn.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            btn.Pressed += () => OnEntityRowClicked(item);
            _entList.AddChild(btn);
            _entityRows.Add(new EntityRowView(btn));
        }
    }

    private void OnEntityRowClicked(EntityFindResult item)
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        ctrl?.SetSelection(new[] { VmapSelection.OfEntity(item.EntityId) }, $"Find: {item.ClassName}");
        FlyToCallback?.Invoke(item.FocusTargetPos, item.WorldPos);
        ToastCallback?.Invoke($"Focused {item.ClassName} #{item.EntityId}", EditorTone.Info);
    }

    private void OnSelectAllEntitiesPressed()
    {
        EditorController? ctrl = ControllerProvider?.Invoke();
        if (ctrl is null || _currentEntityMatches.Count == 0)
            return;

        var selections = new List<VmapSelection>(_currentEntityMatches.Count);
        for (int i = 0; i < _currentEntityMatches.Count; i++)
            selections.Add(VmapSelection.OfEntity(_currentEntityMatches[i].EntityId));

        if (ctrl.SetSelection(selections, "Find: select matching entities"))
            ToastCallback?.Invoke($"Selected {selections.Count} entit{(selections.Count == 1 ? "y" : "ies")}", EditorTone.Info);
    }

    // ---- Styling ----

    private void ApplyStyle()
    {
        float s = _hudScale;
        float w = EditorHudStyle.Px(BaseWidth, s);
        _window.CustomMinimumSize = new Vector2(w, 0f);
        _window.OffsetLeft = -w * 0.5f;
        _window.OffsetRight = w * 0.5f;
        _window.OffsetTop = EditorHudStyle.Px(TopOffsetPx, s);
        _window.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 0f, padV: 0f));

        _headerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeHeaderBox(s));
        _headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _headerIcon.IconSize = EditorHudStyle.Px(14, s);
        _headerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, s));
        _headerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _headerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        _closeButton.HudScale = s;

        int pad = EditorHudStyle.Px(10, s);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, pad);

        int sep = EditorHudStyle.Px(8, s);
        _body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _textureTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _entityTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _findMatRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _scopeRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _texOptionsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(12, s));
        _texActionsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _kvRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _entMetaRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _entList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));

        _tabStrip.HudScale = s;
        _scopeStrip.HudScale = s;
        _pickCurrentMatBtn.HudScale = s;
        _selectTexMatchesBtn.HudScale = s;
        _replaceAllBtn.HudScale = s;
        _selectAllEntsBtn.HudScale = s;

        _previewBar.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(EditorHudPalette.Info, s, filled: false));

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        StyleCaption(_findMatCaption, captionPx);
        StyleCaption(_replaceMatCaption, captionPx);
        StyleCaption(_scopeCaption, captionPx);
        StyleCaption(_clsCaption, captionPx);
        StyleCaption(_keyCaption, captionPx);
        StyleCaption(_valCaption, captionPx);
        StyleCaption(_entCountLabel, captionPx);
        StyleCaption(_entEmptyLabel, captionPx);
        _previewLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);

        _entScroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseMaxEntityListHeight, s));

        for (int i = 0; i < _entityRows.Count; i++)
            _entityRows[i].Button.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
    }

    private static Label MakeCaption(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static void StyleCaption(Label label, int fontSize)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontSize);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private readonly record struct EntityRowView(Button Button);
}
