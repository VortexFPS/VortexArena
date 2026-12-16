using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Console;
using VortexArena.Game.Hud;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Control-based modal browser, property editor, and T6 thumbnail gallery for the map editor
/// (decision O6-B: replaces the final legacy text HUD panel <c>EditorDialogPanel</c> with zero legacy
/// fallback).
///
/// Supports three layouts through one unified Control surface built on <see cref="EditorHudStyle"/>:
/// <list type="bullet">
///   <item><see cref="DialogKind.Browser"/>: searchable grouped list + detail pane + Enter/click confirm
///         (entity palette, patch create/modify).</item>
///   <item><see cref="DialogKind.Properties"/>: inline editable key/value rows with <c>%v</c> substitution
///         and stay-open semantics (entity inspector, light dialog, surface flags).</item>
///   <item><see cref="DialogKind.Gallery"/>: responsive thumbnail grid rendering real T6 textures lazily
///         from <see cref="EditorThumbnailCache"/> (shader/texture browser).</item>
/// </list>
/// Completely event-driven: zero <c>_Process</c> nodes and zero <c>XG0001</c> string-keyed Godot calls.
/// </summary>
public sealed partial class EditorBrowserDialog : Control
{
    /// <summary>Layout shape of the modal dialog.</summary>
    public enum DialogKind
    {
        /// <summary>Grouped list + description + confirm. Entity palette, patch create/modify.</summary>
        Browser,

        /// <summary>Rows edited in place; dialog stays open after applying each value.</summary>
        Properties,

        /// <summary>Thumbnail grid backed by <see cref="EditorThumbnailCache"/> (backlog T6).</summary>
        Gallery,
    }

    /// <summary>One selectable or editable row displayed by <see cref="EditorBrowserDialog"/>.</summary>
    public sealed class DialogRow
    {
        /// <summary>Left-hand text: item name, shader path, or spawn key name.</summary>
        public string Label = string.Empty;

        /// <summary>Right-hand text: current value or type hint.</summary>
        public string Value = string.Empty;

        /// <summary>Longer help text or full path shown in the detail pane when highlighted.</summary>
        public string Detail = string.Empty;

        /// <summary>Group heading this row sits under (empty for ungrouped).</summary>
        public string Group = string.Empty;

        /// <summary>Console command executed on confirm (<c>%v</c> is substituted with the edited value).</summary>
        public string Command = string.Empty;

        /// <summary>True when confirming this row opens the inline value editor instead of firing immediately.</summary>
        public bool Editable;
    }

    private const float BaseListWidth = 640f;
    private const float BaseGalleryWidth = 880f;
    private const float BaseBodyHeight = 400f;
    private const float BaseThumbPx = 88f;
    private const int MaxRenderedGalleryItems = 240;
    private const int MaxRenderedListItems = 300;
    private const int GalleryColumns = 6;

    private static readonly Color ScrimColor = new(0.012f, 0.024f, 0.051f, 0.54f);
    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly List<DialogRow> _rows = new();
    private readonly List<int> _visible = new();
    private readonly List<ItemViewBinding> _views = new();

    private readonly ColorRect _scrim;
    private readonly CenterContainer _center;
    private readonly PanelContainer _window;
    private readonly VBoxContainer _outer;

    // Header
    private readonly PanelContainer _headerBar;
    private readonly HBoxContainer _headerRow;
    private readonly EditorIconRect _headerIcon;
    private readonly Label _headerTitle;
    private readonly Label _countLabel;
    private readonly EditorHudButton _closeButton;

    // Body
    private readonly MarginContainer _bodyMargin;
    private readonly VBoxContainer _body;
    private readonly HBoxContainer _searchRow;
    private readonly EditorIconRect _searchIcon;
    private readonly LineEdit _searchInput;

    // Inline property edit bar
    private readonly PanelContainer _editBar;
    private readonly HBoxContainer _editRow;
    private readonly Label _editKeyLabel;
    private readonly LineEdit _editInput;
    private readonly EditorHudButton _editApplyBtn;
    private readonly EditorHudButton _editCancelBtn;

    // Scrollable items area
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _contentStack;
    private readonly Label _emptyLabel;

    // Detail + Footer
    private readonly PanelContainer _detailPanel;
    private readonly Label _detailLabel;
    private readonly HBoxContainer _footerRow;
    private readonly Label _footerLabel;

    private DialogKind _kind = DialogKind.Browser;
    private string _title = string.Empty;
    private string _footer = string.Empty;
    private int _cursor;
    private bool _editing;
    private DialogRow? _editingRow;
    private float _hudScale = 1f;
    private bool _suppressSearchSignal;

    public EditorBrowserDialog()
    {
        Name = "EditorBrowserDialog";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _scrim = new ColorRect
        {
            Name = "Scrim",
            Color = ScrimColor,
            MouseFilter = MouseFilterEnum.Stop,
        };
        _scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _scrim.GuiInput += OnScrimGuiInput;
        AddChild(_scrim);

        _center = new CenterContainer
        {
            Name = "DialogCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_center);

        _window = new PanelContainer
        {
            Name = "BrowserDialogWindow",
            MouseFilter = MouseFilterEnum.Stop,
        };
        _center.AddChild(_window);

        _outer = new VBoxContainer { Name = "Outer", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _window.AddChild(_outer);

        // ---- Header ----
        _headerBar = new PanelContainer { Name = "HeaderBar", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddChild(_headerBar);

        _headerRow = new HBoxContainer { Name = "HeaderRow", MouseFilter = MouseFilterEnum.Ignore };
        _headerBar.AddChild(_headerRow);

        _headerIcon = new EditorIconRect(EditorIconId.ActionSearch, 15f, EditorHudPalette.Accent);
        _headerRow.AddChild(_headerIcon);

        _headerTitle = new Label
        {
            Name = "Title",
            Text = "Browser",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_headerTitle);

        _countLabel = new Label
        {
            Name = "CountLabel",
            Text = "0",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_countLabel);

        _closeButton = new EditorHudButton(label: null, icon: EditorIconId.Close, compact: true, scale: _hudScale)
        {
            Name = "CloseButton",
            TooltipText = "Close dialog (Esc)",
        };
        _closeButton.Pressed += Close;
        _headerRow.AddChild(_closeButton);

        // ---- Body ----
        _bodyMargin = new MarginContainer { Name = "BodyMargin", MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddChild(_bodyMargin);

        _body = new VBoxContainer { Name = "Body", MouseFilter = MouseFilterEnum.Ignore };
        _bodyMargin.AddChild(_body);

        // Search filter row
        _searchRow = new HBoxContainer { Name = "SearchRow", MouseFilter = MouseFilterEnum.Ignore };
        _body.AddChild(_searchRow);

        _searchIcon = new EditorIconRect(EditorIconId.ActionSearch, 14f, EditorHudPalette.Info);
        _searchRow.AddChild(_searchIcon);

        _searchInput = new LineEdit
        {
            Name = "FilterInput",
            PlaceholderText = "Type to filter…",
            ClearButtonEnabled = true,
            CaretBlink = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _searchInput.TextChanged += OnFilterChanged;
        _searchRow.AddChild(_searchInput);

        // Inline value editor (Properties mode)
        _editBar = new PanelContainer { Name = "EditBar", Visible = false, MouseFilter = MouseFilterEnum.Stop };
        _body.AddChild(_editBar);

        _editRow = new HBoxContainer { Name = "EditRow", MouseFilter = MouseFilterEnum.Ignore };
        _editBar.AddChild(_editRow);

        _editKeyLabel = new Label
        {
            Name = "EditKeyLabel",
            Text = "key",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _editRow.AddChild(_editKeyLabel);

        _editInput = new LineEdit
        {
            Name = "EditValueInput",
            PlaceholderText = "Enter value (empty clears)…",
            CaretBlink = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _editInput.TextSubmitted += _ => CommitInlineEdit();
        _editRow.AddChild(_editInput);

        _editApplyBtn = new EditorHudButton("Apply", EditorIconId.StatusOk, compact: true, scale: _hudScale)
        {
            Name = "EditApplyBtn",
            IsActive = true,
        };
        _editApplyBtn.Pressed += CommitInlineEdit;
        _editRow.AddChild(_editApplyBtn);

        _editCancelBtn = new EditorHudButton("Cancel", EditorIconId.Close, compact: true, scale: _hudScale)
        {
            Name = "EditCancelBtn",
        };
        _editCancelBtn.Pressed += CancelInlineEdit;
        _editRow.AddChild(_editCancelBtn);

        // Scrollable list / gallery area
        _scroll = new ScrollContainer
        {
            Name = "DialogScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _body.AddChild(_scroll);

        _contentStack = new VBoxContainer
        {
            Name = "ContentStack",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_contentStack);

        _emptyLabel = new Label
        {
            Name = "EmptyLabel",
            Text = "No matching items",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _contentStack.AddChild(_emptyLabel);

        // Detail pane
        _detailPanel = new PanelContainer { Name = "DetailPanel", MouseFilter = MouseFilterEnum.Ignore };
        _body.AddChild(_detailPanel);

        _detailLabel = new Label
        {
            Name = "DetailLabel",
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _detailPanel.AddChild(_detailLabel);

        // Footer
        _footerRow = new HBoxContainer { Name = "FooterRow", MouseFilter = MouseFilterEnum.Ignore };
        _body.AddChild(_footerRow);

        _footerLabel = new Label
        {
            Name = "FooterLabel",
            Text = "Arrows move · Enter picks · Type to filter · Esc closes",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _footerRow.AddChild(_footerLabel);

        ApplyStyle();
    }

    /// <summary>Console command sink invoked when a row is confirmed.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Lazy T6 thumbnail store wired once by the host for <see cref="DialogKind.Gallery"/>.</summary>
    public EditorThumbnailCache? Thumbnails { get; set; }

    /// <summary>True while inside an editor session.</summary>
    public bool IsEditorSession { get; set; }

    /// <summary>True while the browser/properties/gallery dialog is open.</summary>
    public bool IsOpen => Visible;

    /// <summary>True while either the filter or inline value input currently owns keyboard focus.</summary>
    public bool HasTextInputFocus => IsOpen && (_searchInput.HasFocus() || _editInput.HasFocus());

    /// <summary>Raised whenever the dialog opens or closes.</summary>
    public event Action? StateChanged;

    // =====================================================================================
    //  Public API (matching legacy EditorDialogPanel + explicit typed helpers)
    // =====================================================================================

    /// <summary>Open the dialog in the requested <paramref name="kind"/> layout.</summary>
    public void Open(DialogKind kind, string title, IEnumerable<DialogRow> rows, string footer = "")
    {
        ArgumentNullException.ThrowIfNull(rows);

        _kind = kind;
        _title = title ?? string.Empty;
        _footer = footer ?? string.Empty;
        _rows.Clear();
        _rows.AddRange(rows);
        _cursor = 0;
        _editing = false;
        _editingRow = null;
        _editBar.Visible = false;

        if (_rows.Count == 0)
        {
            VortexArena.Common.Diagnostics.Log.Info($"{_title}: nothing to show");
            return;
        }

        _suppressSearchSignal = true;
        _searchInput.Text = string.Empty;
        _suppressSearchSignal = false;

        _headerTitle.Text = _title;
        _headerIcon.IconId = kind switch
        {
            DialogKind.Gallery => EditorIconId.ToolShader,
            DialogKind.Properties => EditorIconId.ActionSettings,
            _ => EditorIconId.ToolEntity,
        };

        bool wasOpen = Visible;
        Visible = true;
        ApplyStyle();
        RebuildFilteredViews();
        UpdateFooter();

        _searchInput.GrabFocus();
        if (!wasOpen)
            StateChanged?.Invoke();
    }

    /// <summary>Open a grouped searchable list dialog.</summary>
    public void OpenBrowser(string title, IEnumerable<DialogRow> rows, string footer = "")
        => Open(DialogKind.Browser, title, rows, footer);

    /// <summary>Open an in-place editable key/value properties dialog.</summary>
    public void OpenProperties(string title, IEnumerable<DialogRow> rows, string footer = "")
        => Open(DialogKind.Properties, title, rows, footer);

    /// <summary>Open a T6 thumbnail gallery dialog.</summary>
    public void OpenGallery(string title, IEnumerable<DialogRow> rows, string footer = "")
        => Open(DialogKind.Gallery, title, rows, footer);

    /// <summary>Close the dialog and hand input back to the editor.</summary>
    public void Close()
    {
        if (!Visible)
            return;

        _editing = false;
        _editingRow = null;
        _editBar.Visible = false;
        _rows.Clear();
        _visible.Clear();
        _views.Clear();
        ClearContentChildren();
        Visible = false;
        StateChanged?.Invoke();
    }

    /// <summary>Handle Escape: cancels an active inline edit first, otherwise closes the dialog.</summary>
    public bool HandleEscape()
    {
        if (!Visible)
            return false;

        if (_editing)
        {
            CancelInlineEdit();
            return true;
        }

        Close();
        return true;
    }

    /// <summary>Scale dialog chrome, fonts, and thumbnail cells to <c>cl_editor_hud_scale</c>.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        ApplyStyle();
        if (Visible)
            RebuildFilteredViews();
    }

    /// <summary>
    /// Pump lazy T6 thumbnail updates from the host's existing editor sync loop (zero <c>_Process</c>).
    /// Keeps <see cref="EditorThumbnailCache.Size"/> and <see cref="EditorThumbnailCache.Capacity"/> in sync
    /// with <c>cl_editor_thumb_size</c> and <c>cl_editor_thumb_cache</c>.
    /// </summary>
    public void SyncThumbnails(int thumbSizePx = 96, int thumbCacheCapacity = 512)
    {
        if (!Visible || _kind != DialogKind.Gallery || Thumbnails is not { } thumbs)
            return;

        thumbs.SetSize(Math.Clamp(thumbSizePx, 16, 512));
        thumbs.Capacity = Math.Clamp(thumbCacheCapacity, 32, 4096);
        thumbs.BeginFrame();

        for (int i = 0; i < _views.Count; i++)
        {
            ItemViewBinding view = _views[i];
            if (view.ThumbRect is null || view.ThumbResolved)
                continue;

            Texture2D? tex = thumbs.Peek(view.Row.Label);
            if (tex is not null)
            {
                view.ThumbRect.Texture = tex;
                if (view.ThumbFallback is not null)
                    view.ThumbFallback.Visible = false;
                view.ThumbResolved = true;
            }
            else if (thumbs.IsMiss(view.Row.Label))
            {
                if (view.ThumbFallback is not null)
                {
                    view.ThumbFallback.Text = "?";
                    view.ThumbFallback.Visible = true;
                }
                view.ThumbResolved = true;
            }
            else
            {
                thumbs.Request(view.Row.Label);
            }
        }
    }

    // =====================================================================================
    //  Filtering & View Construction
    // =====================================================================================

    private DialogRow? CurrentRow
        => _cursor >= 0 && _cursor < _visible.Count ? _rows[_visible[_cursor]] : null;

    private void OnFilterChanged(string _)
    {
        if (_suppressSearchSignal)
            return;
        RebuildFilteredViews();
    }

    private void RebuildFilteredViews()
    {
        _visible.Clear();
        string query = _searchInput.Text?.Trim() ?? string.Empty;
        string[] tokens = query.Length == 0
            ? Array.Empty<string>()
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < _rows.Count; i++)
        {
            DialogRow row = _rows[i];
            if (MatchesTokens(row, tokens))
                _visible.Add(i);
        }

        _cursor = _visible.Count == 0 ? -1 : Math.Clamp(_cursor, 0, _visible.Count - 1);
        _countLabel.Text = query.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{_visible.Count}/{_rows.Count}")
            : _rows.Count.ToString(CultureInfo.InvariantCulture);

        _views.Clear();
        ClearContentChildren();
        _emptyLabel.Visible = _visible.Count == 0;

        if (_visible.Count > 0)
        {
            if (_kind == DialogKind.Gallery)
                BuildGalleryViews();
            else
                BuildListViews();
        }

        UpdateSelectionVisuals();
        UpdateDetailPane();
        if (_kind == DialogKind.Gallery)
            SyncThumbnails();
    }

    private void BuildListViews()
    {
        float s = _hudScale;
        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int shown = Math.Min(_visible.Count, MaxRenderedListItems);

        string lastGroup = string.Empty;
        for (int vi = 0; vi < shown; vi++)
        {
            DialogRow row = _rows[_visible[vi]];
            if (row.Group.Length > 0 && !string.Equals(row.Group, lastGroup, StringComparison.Ordinal))
            {
                lastGroup = row.Group;
                _contentStack.AddChild(MakeGroupHeading(row.Group, s));
            }

            var panel = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Stop,
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };

            var hbox = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            hbox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
            panel.AddChild(hbox);

            var lbl = new Label
            {
                Text = row.Label,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ClipText = true,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
            lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            hbox.AddChild(lbl);

            var valLbl = new Label
            {
                Text = row.Value,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Visible = row.Value.Length > 0,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            valLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            valLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
            hbox.AddChild(valLbl);

            int capturedIndex = vi;
            panel.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                {
                    if (_cursor == capturedIndex)
                        ConfirmCurrent();
                    else
                        SelectIndex(capturedIndex);
                    panel.AcceptEvent();
                }
            };

            _contentStack.AddChild(panel);
            _views.Add(new ItemViewBinding(vi, row, panel, lbl, valLbl, null, null));
        }
    }

    private void BuildGalleryViews()
    {
        float s = _hudScale;
        int thumbPx = EditorHudStyle.Px(BaseThumbPx, s);
        int captionPx = EditorHudStyle.Px(11, s);
        int shown = Math.Min(_visible.Count, MaxRenderedGalleryItems);

        string lastGroup = string.Empty;
        GridContainer? currentGrid = null;

        for (int vi = 0; vi < shown; vi++)
        {
            DialogRow row = _rows[_visible[vi]];
            if (currentGrid is null || !string.Equals(row.Group, lastGroup, StringComparison.Ordinal))
            {
                lastGroup = row.Group;
                if (row.Group.Length > 0)
                    _contentStack.AddChild(MakeGroupHeading(row.Group, s));

                currentGrid = new GridContainer
                {
                    Columns = GalleryColumns,
                    SizeFlagsHorizontal = SizeFlags.ExpandFill,
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                currentGrid.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(6, s));
                currentGrid.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(6, s));
                _contentStack.AddChild(currentGrid);
            }

            var tile = new PanelContainer
            {
                MouseFilter = MouseFilterEnum.Stop,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                TooltipText = row.Detail.Length > 0 ? row.Detail : row.Label,
            };

            var col = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
            tile.AddChild(col);

            var imgFrame = new PanelContainer
            {
                CustomMinimumSize = new Vector2(thumbPx, thumbPx),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            imgFrame.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, new StyleBoxFlat { BgColor = EditorHudPalette.KeyLip });
            col.AddChild(imgFrame);

            var imgRect = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            imgRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            imgFrame.AddChild(imgRect);

            var fallback = new Label
            {
                Text = "…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            fallback.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            fallback.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            fallback.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
            imgFrame.AddChild(fallback);

            var nameLbl = new Label
            {
                Text = LeafOf(row.Label),
                ClipText = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                CustomMinimumSize = new Vector2(thumbPx, 0f),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            nameLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            nameLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            col.AddChild(nameLbl);

            int capturedIndex = vi;
            tile.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                {
                    if (_cursor == capturedIndex)
                        ConfirmCurrent();
                    else
                        SelectIndex(capturedIndex);
                    tile.AcceptEvent();
                }
            };

            currentGrid.AddChild(tile);
            _views.Add(new ItemViewBinding(vi, row, tile, nameLbl, null, imgRect, fallback));
        }
    }

    // =====================================================================================
    //  Selection, Confirmation, Inline Editing & Keyboard Input
    // =====================================================================================

    private void SelectIndex(int index)
    {
        if (_views.Count == 0)
        {
            _cursor = -1;
            UpdateDetailPane();
            return;
        }

        _cursor = Math.Clamp(index, 0, _views.Count - 1);
        UpdateSelectionVisuals();
        UpdateDetailPane();
        ScrollSelectedIntoView();
    }

    private void MoveCursor(int delta)
    {
        if (_views.Count == 0)
            return;
        SelectIndex(_cursor + delta);
    }

    private void ConfirmCurrent()
    {
        if (CurrentRow is not { } row)
            return;

        if (row.Editable)
        {
            BeginInlineEdit(row);
            return;
        }

        FireCommand(row, string.Empty);
    }

    private void BeginInlineEdit(DialogRow row)
    {
        _editing = true;
        _editingRow = row;
        _editKeyLabel.Text = $"{row.Label} =";
        _editInput.Text = row.Value;
        _editBar.Visible = true;
        _editInput.GrabFocus();
        _editInput.SelectAll();
        UpdateFooter();
    }

    private void CommitInlineEdit()
    {
        if (!_editing || _editingRow is not { } row)
            return;

        string val = _editInput.Text ?? string.Empty;
        _editing = false;
        _editingRow = null;
        _editBar.Visible = false;
        FireCommand(row, val);
        UpdateFooter();
        if (Visible)
            _searchInput.GrabFocus();
    }

    private void CancelInlineEdit()
    {
        _editing = false;
        _editingRow = null;
        _editBar.Visible = false;
        UpdateFooter();
        if (Visible)
            _searchInput.GrabFocus();
    }

    private void FireCommand(DialogRow row, string value)
    {
        if (string.IsNullOrEmpty(row.Command))
            return;

        string cmd = row.Command.Replace("%v", value, StringComparison.Ordinal);
        CommandSink?.Invoke(cmd);

        if (_kind != DialogKind.Properties)
        {
            Close();
        }
        else
        {
            row.Value = value;
            if (_cursor >= 0 && _cursor < _views.Count && _views[_cursor].ValueLabel is { } valLbl)
            {
                valLbl.Text = value;
                valLbl.Visible = value.Length > 0;
            }
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen || ConsoleState.IsOpen)
            return;

        if (@event is not InputEventKey { Pressed: true } key)
            return;

        // Escape flows to Shell._UnhandledKeyInput -> HandleHudOverlayEscape -> EditorHudShell.HandleEscape().
        // Quoteleft always opens the developer console.
        if (key.Keycode == Key.Escape || key.Keycode == Key.Quoteleft)
            return;

        if (_editing)
            return;

        int stepCols = _kind == DialogKind.Gallery ? GalleryColumns : 1;
        switch (key.Keycode)
        {
            case Key.Up:
                MoveCursor(-stepCols);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Down:
                MoveCursor(+stepCols);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Left when _kind == DialogKind.Gallery && string.IsNullOrEmpty(_searchInput.Text):
                MoveCursor(-1);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Right when _kind == DialogKind.Gallery && string.IsNullOrEmpty(_searchInput.Text):
                MoveCursor(+1);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Pageup:
                MoveCursor(-stepCols * 6);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Pagedown:
                MoveCursor(+stepCols * 6);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Home when !_searchInput.HasFocus():
                SelectIndex(0);
                GetViewport().SetInputAsHandled();
                return;

            case Key.End when !_searchInput.HasFocus():
                SelectIndex(Math.Max(0, _views.Count - 1));
                GetViewport().SetInputAsHandled();
                return;

            case Key.Enter or Key.KpEnter:
                if (!key.Echo)
                    ConfirmCurrent();
                GetViewport().SetInputAsHandled();
                return;
        }
    }

    private void OnScrimGuiInput(InputEvent @event)
    {
        if (Visible && @event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
        {
            Close();
            _scrim.AcceptEvent();
        }
    }

    // =====================================================================================
    //  Visuals & Helpers
    // =====================================================================================

    private void UpdateSelectionVisuals()
    {
        float s = _hudScale;
        float padH = _kind == DialogKind.Gallery ? 4f : 8f;
        float padV = _kind == DialogKind.Gallery ? 4f : 4f;
        StyleBoxFlat normalBox = EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Normal, s, padH, padV);
        StyleBoxFlat activeBox = EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Active, s, padH, padV);

        for (int i = 0; i < _views.Count; i++)
        {
            bool selected = i == _cursor;
            ItemViewBinding v = _views[i];
            v.Container.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, selected ? activeBox : normalBox);
            v.TitleLabel.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                selected ? EditorHudPalette.Bright : EditorHudPalette.Text);
        }
    }

    private void UpdateDetailPane()
    {
        if (CurrentRow is { Detail.Length: > 0 } cur)
        {
            _detailLabel.Text = cur.Detail;
            _detailPanel.Visible = true;
        }
        else if (CurrentRow is { } fallback)
        {
            _detailLabel.Text = fallback.Label;
            _detailPanel.Visible = true;
        }
        else
        {
            _detailLabel.Text = string.Empty;
            _detailPanel.Visible = false;
        }
    }

    private void UpdateFooter()
    {
        if (_editing)
            _footerLabel.Text = "Type a value · Enter applies · Empty clears key · Esc cancels";
        else if (_footer.Length > 0)
            _footerLabel.Text = _footer;
        else
            _footerLabel.Text = "Arrows move · Enter picks · Type to filter · Esc closes";
    }

    private void ScrollSelectedIntoView()
    {
        if (_cursor < 0 || _cursor >= _views.Count)
            return;
        Control target = _views[_cursor].Container;
        _scroll.EnsureControlVisible(target);
    }

    private void ApplyStyle()
    {
        float s = _hudScale;
        float width = EditorHudStyle.Px(_kind == DialogKind.Gallery ? BaseGalleryWidth : BaseListWidth, s);
        _window.CustomMinimumSize = new Vector2(width, 0f);
        _window.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 0f, padV: 0f));

        _headerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeHeaderBox(s));
        _headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _headerIcon.IconSize = EditorHudStyle.Px(15, s);
        _headerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, s));
        _headerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _headerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        _countLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _countLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _closeButton.HudScale = s;

        int pad = EditorHudStyle.Px(10, s);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, pad);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, pad);
        _body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(7, s));

        _searchRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _searchIcon.IconSize = EditorHudStyle.Px(14, s);

        _editBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Active, s, padH: 8f, padV: 6f));
        _editRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _editKeyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _editKeyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        _editApplyBtn.HudScale = s;
        _editCancelBtn.HudScale = s;

        _scroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseBodyHeight, s));
        _contentStack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

        _emptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _emptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _detailPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: false, padH: 8f, padV: 6f));
        _detailLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _detailLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        _footerLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
        _footerLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private void ClearContentChildren()
    {
        for (int i = _contentStack.GetChildCount() - 1; i >= 0; i--)
        {
            Node child = _contentStack.GetChild(i);
            if (ReferenceEquals(child, _emptyLabel))
                continue;
            _contentStack.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static Label MakeGroupHeading(string group, float scale)
    {
        var lbl = new Label
        {
            Text = group.ToUpperInvariant(),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, scale));
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return lbl;
    }

    private static bool MatchesTokens(DialogRow row, string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (!row.Label.Contains(tok, StringComparison.OrdinalIgnoreCase)
                && !row.Group.Contains(tok, StringComparison.OrdinalIgnoreCase)
                && !row.Value.Contains(tok, StringComparison.OrdinalIgnoreCase)
                && !row.Detail.Contains(tok, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static string LeafOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash >= 0 && slash + 1 < path.Length ? path[(slash + 1)..] : path;
    }

    private sealed class ItemViewBinding
    {
        public ItemViewBinding(
            int visibleIndex,
            DialogRow row,
            PanelContainer container,
            Label titleLabel,
            Label? valueLabel,
            TextureRect? thumbRect,
            Label? thumbFallback)
        {
            VisibleIndex = visibleIndex;
            Row = row;
            Container = container;
            TitleLabel = titleLabel;
            ValueLabel = valueLabel;
            ThumbRect = thumbRect;
            ThumbFallback = thumbFallback;
        }

        public int VisibleIndex { get; }
        public DialogRow Row { get; }
        public PanelContainer Container { get; }
        public Label TitleLabel { get; }
        public Label? ValueLabel { get; }
        public TextureRect? ThumbRect { get; }
        public Label? ThumbFallback { get; }
        public bool ThumbResolved { get; set; }
    }
}
