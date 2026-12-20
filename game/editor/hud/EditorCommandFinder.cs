using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Console;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Centered modal Command Finder (<c>F1</c> / <c>editor_find</c>) for the map editor (backlog H8,
/// overhaul plan §5, mockup 3B).
///
/// Hosts a live-filtering search <see cref="LineEdit"/> (auto-focused on open), a scrollable ranked
/// results list showing each entry's icon, plain-English title, category badge, one-line explanation,
/// monospace console command, and live <see cref="EditorKeyCap"/> shortcut, plus one-key rebinding via
/// <c>Ctrl+B</c> straight into <see cref="EditorBinds.Set"/>.
/// Event-driven with zero <c>_Process</c> overhead.
/// </summary>
public sealed partial class EditorCommandFinder : Control
{
    private const int MaxResults = 24;
    private const float BaseModalWidth = 600f;
    private const float BaseMaxListHeight = 360f;
    private const float ViewportMargin = 16f;

    private static readonly Color ScrimColor = new(0.012f, 0.024f, 0.051f, 0.52f);

    private readonly SystemFont _monoFont = new()
    {
        FontNames = new[] { "JetBrains Mono", "Fira Code", "DejaVu Sans Mono", "Consolas", "monospace" },
    };

    private readonly List<EditorCommandEntry> _catalog = EditorCommandFinderModel.BuildCatalog();
    private readonly List<ResultRowView> _rowViews = new(MaxResults);

    private readonly PanelContainer _modal;
    private readonly VBoxContainer _modalBody;
    private readonly HBoxContainer _searchRow;
    private readonly EditorIconRect _searchIcon;
    private readonly LineEdit _searchInput;
    private readonly Label _countLabel;

    private readonly PanelContainer _captureBanner;
    private readonly HBoxContainer _captureRow;
    private readonly EditorIconRect _captureIcon;
    private readonly Label _captureLabel;

    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _resultsStack;
    private readonly Label _emptyLabel;

    private readonly HBoxContainer _footerRow;
    private readonly EditorKeyCap _footerUpCap;
    private readonly EditorKeyCap _footerDownCap;
    private readonly Label _footerArrowsLabel;
    private readonly EditorInputCombo _footerEnterCombo;
    private readonly Label _footerEnterLabel;
    private readonly EditorInputCombo _footerBindCombo;
    private readonly Label _footerBindLabel;
    private readonly EditorInputCombo _footerEscCombo;
    private readonly Label _footerEscLabel;

    private IReadOnlyList<EditorCommandEntry> _results = Array.Empty<EditorCommandEntry>();
    private int _selectedIndex = -1;
    private EditorCommandEntry? _captureTarget;
    private float _hudScale = 1f;
    private bool _bindsSubscribed;

    public EditorCommandFinder()
    {
        Name = "EditorCommandFinder";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _modal = new PanelContainer
        {
            Name = "CommandFinderModal",
            MouseFilter = MouseFilterEnum.Stop,
        };
        AddChild(_modal);

        _modalBody = new VBoxContainer
        {
            Name = "ModalBody",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _modal.AddChild(_modalBody);

        // ---- 1. Top search row ----
        _searchRow = new HBoxContainer
        {
            Name = "SearchRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _modalBody.AddChild(_searchRow);

        _searchIcon = new EditorIconRect(EditorIconId.ActionSearch, 16f, EditorHudPalette.Info);
        _searchRow.AddChild(_searchIcon);

        _searchInput = new LineEdit
        {
            Name = "SearchInput",
            PlaceholderText = "Find any tool, command, or setting…",
            CaretBlink = true,
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _searchInput.TextChanged += OnSearchTextChanged;
        _searchRow.AddChild(_searchInput);

        _countLabel = new Label
        {
            Name = "CountLabel",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _searchRow.AddChild(_countLabel);

        // ---- 2. Ctrl+B one-key bind capture banner ----
        _captureBanner = new PanelContainer
        {
            Name = "BindCaptureBanner",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _modalBody.AddChild(_captureBanner);

        _captureRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _captureBanner.AddChild(_captureRow);

        _captureIcon = new EditorIconRect(EditorIconId.ActionSettings, 14f, EditorHudPalette.Accent);
        _captureRow.AddChild(_captureIcon);

        _captureLabel = new Label
        {
            Name = "CaptureLabel",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _captureRow.AddChild(_captureLabel);

        // ---- 3. Scrollable ranked results list ----
        _scroll = new ScrollContainer
        {
            Name = "ResultsScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _modalBody.AddChild(_scroll);

        _resultsStack = new VBoxContainer
        {
            Name = "ResultsStack",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_resultsStack);

        _emptyLabel = new Label
        {
            Name = "EmptyLabel",
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _resultsStack.AddChild(_emptyLabel);

        // ---- 4. Footer key legend ----
        _modalBody.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _footerRow = new HBoxContainer
        {
            Name = "FooterRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _modalBody.AddChild(_footerRow);

        _footerUpCap = new EditorKeyCap("↑", _hudScale);
        _footerDownCap = new EditorKeyCap("↓", _hudScale);
        _footerArrowsLabel = MakeFooterLabel("choose");
        _footerRow.AddChild(_footerUpCap);
        _footerRow.AddChild(_footerDownCap);
        _footerRow.AddChild(_footerArrowsLabel);

        _footerEnterCombo = new EditorInputCombo("Enter", _hudScale);
        _footerEnterLabel = MakeFooterLabel("run");
        _footerRow.AddChild(_footerEnterCombo);
        _footerRow.AddChild(_footerEnterLabel);

        _footerBindCombo = new EditorInputCombo("Ctrl+B", _hudScale);
        _footerBindLabel = MakeFooterLabel("bind a key");
        _footerRow.AddChild(_footerBindCombo);
        _footerRow.AddChild(_footerBindLabel);

        _footerRow.AddChild(new Control
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        });

        _footerEscCombo = new EditorInputCombo("Esc", _hudScale);
        _footerEscLabel = MakeFooterLabel("close");
        _footerRow.AddChild(_footerEscCombo);
        _footerRow.AddChild(_footerEscLabel);

        Resized += PositionModal;
        ApplyVisualStyle();
    }

    /// <summary>True while the Command Finder modal is open.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>True while waiting for a single key press to bind via <c>Ctrl+B</c>.</summary>
    public bool IsCapturingBind => _captureTarget is not null;

    /// <summary>Console command sink invoked when a command row is executed.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Raised when the finder opens or closes so the host updates cursor capture.</summary>
    public event Action? StateChanged;

    /// <summary>Raised when <c>Ctrl+B</c> binds or unbinds a key (keyName, entry, bound).</summary>
    public event Action<string, EditorCommandEntry, bool>? BindAssigned;

    public override void _EnterTree()
    {
        base._EnterTree();
        SetBindSubscription(true);
    }

    public override void _ExitTree()
    {
        SetBindSubscription(false);
        base._ExitTree();
    }

    /// <summary>Dynamically add or replace an entry in the live catalog (hook for future workspaces/phases).</summary>
    public void RegisterEntry(EditorCommandEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        for (int i = 0; i < _catalog.Count; i++)
        {
            if (string.Equals(_catalog[i].Id, entry.Id, StringComparison.OrdinalIgnoreCase))
            {
                _catalog[i] = entry;
                if (IsOpen)
                    RefreshResults();
                return;
            }
        }
        _catalog.Add(entry);
        if (IsOpen)
            RefreshResults();
    }

    /// <summary>Dynamically add or replace multiple entries in the live catalog.</summary>
    public void RegisterEntries(IEnumerable<EditorCommandEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (EditorCommandEntry entry in entries)
            RegisterEntry(entry);
    }

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyVisualStyle();
        if (IsOpen)
        {
            RefreshResults();
            PositionModal();
        }
    }

    /// <summary>Open the modal, optionally pre-filled with <paramref name="initialQuery"/>, and auto-focus the search box.</summary>
    public void Open(string? initialQuery = null)
    {
        _captureTarget = null;
        UpdateCaptureBanner();

        IsOpen = true;
        Visible = true;
        MouseFilter = MouseFilterEnum.Stop;

        _searchInput.Text = initialQuery ?? string.Empty;
        _searchInput.CaretColumn = _searchInput.Text.Length;
        RefreshResults();
        PositionModal();

        StateChanged?.Invoke();

        if (IsInsideTree())
            _searchInput.GrabFocus();
    }

    /// <summary>Close the modal and cancel any pending bind capture.</summary>
    public void Close()
    {
        if (!IsOpen)
            return;

        _captureTarget = null;
        UpdateCaptureBanner();

        IsOpen = false;
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        if (_searchInput.HasFocus())
            _searchInput.ReleaseFocus();

        StateChanged?.Invoke();
    }

    /// <summary>Toggle open/closed.</summary>
    public void Toggle(string? initialQuery = null)
    {
        if (IsOpen) Close();
        else Open(initialQuery);
    }

    /// <summary>Cancel <c>Ctrl+B</c> key capture without closing the Command Finder.</summary>
    public void CancelBindCapture()
    {
        if (_captureTarget is null)
            return;

        _captureTarget = null;
        UpdateCaptureBanner();
        if (IsOpen && IsInsideTree())
            _searchInput.GrabFocus();
    }

    public override void _Draw()
    {
        if (!IsOpen)
            return;
        DrawRect(new Rect2(Vector2.Zero, Size), ScrimColor, filled: true);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!IsOpen)
            return;

        // Clicking the dark backdrop outside the modal card closes the finder.
        if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right })
        {
            Close();
            AcceptEvent();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen || ConsoleState.IsOpen)
            return;

        if (@event is not InputEventKey key)
            return;

        // Escape flows to Shell._UnhandledKeyInput -> HandleHudOverlayEscape -> EditorHudShell.HandleEscape().
        // Quoteleft always opens the developer console.
        if (key.Keycode == Key.Escape || key.Keycode == Key.Quoteleft)
            return;

        if (_captureTarget is not null)
        {
            GetViewport().SetInputAsHandled();
            if (key.Pressed && !key.Echo)
                HandleBindCaptureKey(key);
            return;
        }

        if (!key.Pressed)
            return;

        switch (key.Keycode)
        {
            case Key.Up:
                MoveSelection(-1);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Down:
                MoveSelection(+1);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Pageup:
                MoveSelection(-5);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Pagedown:
                MoveSelection(+5);
                GetViewport().SetInputAsHandled();
                return;

            case Key.Enter:
            case Key.KpEnter:
                if (!key.Echo)
                    ExecuteSelected();
                GetViewport().SetInputAsHandled();
                return;

            case Key.B when key.CtrlPressed && !key.AltPressed && !key.Echo:
                BeginBindCapture();
                GetViewport().SetInputAsHandled();
                return;
        }

        // Pressing F1 (or whichever key is bound to editor_find) toggles the finder closed.
        if (!key.Echo && !key.CtrlPressed && !key.AltPressed)
        {
            string? keyName = BindInput.EventKey(key);
            if (!string.IsNullOrEmpty(keyName)
                && string.Equals(EditorBinds.Command(keyName), "editor_find", StringComparison.OrdinalIgnoreCase))
            {
                Close();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    private void BeginBindCapture()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count)
            return;

        _captureTarget = _results[_selectedIndex];
        if (_searchInput.HasFocus())
            _searchInput.ReleaseFocus();
        UpdateCaptureBanner();
    }

    private void HandleBindCaptureKey(InputEventKey key)
    {
        if (_captureTarget is null)
            return;

        // Ignore lone modifier keys so the user can't bind bare Shift/Ctrl/Alt.
        if (key.Keycode is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta or Key.Capslock)
            return;

        EditorCommandEntry target = _captureTarget;

        if (key.Keycode is Key.Backspace or Key.Delete)
        {
            string existingKey = FindBoundKeyForCommand(target.Command);
            if (!string.IsNullOrEmpty(existingKey))
                EditorBinds.Set(existingKey, string.Empty);

            _captureTarget = null;
            UpdateCaptureBanner();
            BindAssigned?.Invoke(existingKey, target, false);
            RefreshKeyCaps();
            if (IsOpen && IsInsideTree())
                _searchInput.GrabFocus();
            return;
        }

        string? resolved = BindInput.EventKey(key);
        if (string.IsNullOrEmpty(resolved))
            return;

        string normalized = resolved.ToLowerInvariant();
        EditorBinds.Set(normalized, target.Command);

        _captureTarget = null;
        UpdateCaptureBanner();
        BindAssigned?.Invoke(normalized, target, true);
        RefreshKeyCaps();
        if (IsOpen && IsInsideTree())
            _searchInput.GrabFocus();
    }

    private static string FindBoundKeyForCommand(string command)
    {
        foreach (KeyValuePair<string, string> kv in EditorBinds.All)
        {
            if (string.Equals(kv.Value, command, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        }
        return string.Empty;
    }

    private void ExecuteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count)
            return;

        string cmd = _results[_selectedIndex].Command;
        Close();
        if (!string.IsNullOrEmpty(cmd))
            CommandSink?.Invoke(cmd);
    }

    private void OnSearchTextChanged(string _) => RefreshResults();

    private void MoveSelection(int delta)
    {
        if (_rowViews.Count == 0)
            return;

        int next = _selectedIndex < 0
            ? 0
            : (_selectedIndex + delta % _rowViews.Count + _rowViews.Count) % _rowViews.Count;
        SetSelectedIndex(next, ensureVisible: true);
    }

    private void SetSelectedIndex(int index, bool ensureVisible)
    {
        if (_selectedIndex == index)
            return;

        if (_selectedIndex >= 0 && _selectedIndex < _rowViews.Count)
            ApplyRowHighlight(_rowViews[_selectedIndex], selected: false);

        _selectedIndex = index;

        if (_selectedIndex >= 0 && _selectedIndex < _rowViews.Count)
        {
            ResultRowView row = _rowViews[_selectedIndex];
            ApplyRowHighlight(row, selected: true);
            if (ensureVisible)
                _scroll.EnsureControlVisible(row.Container);
        }
    }

    private void RefreshResults()
    {
        string query = _searchInput.Text;
        _results = EditorCommandFinderModel.Search(_catalog, query, MaxResults);

        // Clear prior row nodes (keep _emptyLabel alive).
        for (int i = 0; i < _rowViews.Count; i++)
        {
            PanelContainer c = _rowViews[i].Container;
            if (c.GetParent() == _resultsStack)
                _resultsStack.RemoveChild(c);
            c.QueueFree();
        }
        _rowViews.Clear();
        _selectedIndex = -1;

        if (_results.Count == 0)
        {
            _emptyLabel.Text = $"No matching commands for \"{query.Trim()}\"";
            _emptyLabel.Visible = true;
            _countLabel.Text = "0 matches";
            PositionModal();
            return;
        }

        _emptyLabel.Visible = false;
        _countLabel.Text = string.IsNullOrWhiteSpace(query)
            ? $"{_catalog.Count.ToString(CultureInfo.InvariantCulture)} commands"
            : _results.Count == 1
                ? "1 match"
                : $"{_results.Count.ToString(CultureInfo.InvariantCulture)} matches";

        for (int i = 0; i < _results.Count; i++)
        {
            ResultRowView row = BuildResultRow(i, _results[i]);
            _resultsStack.AddChild(row.Container);
            _rowViews.Add(row);
        }

        SetSelectedIndex(0, ensureVisible: true);
        PositionModal();
    }

    private ResultRowView BuildResultRow(int index, EditorCommandEntry entry)
    {
        float s = _hudScale;
        StyleBoxFlat normalBox = MakeRowBox(s, selected: false);
        StyleBoxFlat selectedBox = MakeRowBox(s, selected: true);

        var container = new PanelContainer
        {
            Name = $"CmdRow_{index}",
            MouseFilter = MouseFilterEnum.Stop,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        container.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, normalBox);

        var row = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, s));
        container.AddChild(row);

        var icon = new EditorIconRect(entry.Icon, EditorHudStyle.Px(16, s), EditorHudPalette.Info);
        row.AddChild(icon);

        var middle = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        middle.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        row.AddChild(middle);

        var titleLine = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        titleLine.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(7, s));
        middle.AddChild(titleLine);

        var titleLabel = new Label
        {
            Text = entry.Title,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        titleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        titleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        if (EditorHudStyle.BoldFont is { } bold)
            titleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        titleLine.AddChild(titleLabel);

        // Category badge pill
        var catBadge = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        StyleBoxFlat catBox = new()
        {
            BgColor = EditorHudPalette.WithAlpha(CategoryToneColor(entry.Category), 0.16f),
            BorderColor = EditorHudPalette.WithAlpha(CategoryToneColor(entry.Category), 0.42f),
            ContentMarginLeft = EditorHudStyle.Px(5, s),
            ContentMarginRight = EditorHudStyle.Px(5, s),
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
            AntiAliasing = true,
        };
        catBox.SetBorderWidthAll(1);
        catBox.SetCornerRadiusAll(EditorHudStyle.Px(3, s));
        catBadge.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, catBox);

        var catLabel = new Label
        {
            Text = entry.Category,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        catLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, Math.Max(9, EditorHudStyle.Px(10, s)));
        catLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, CategoryToneColor(entry.Category));
        catBadge.AddChild(catLabel);
        titleLine.AddChild(catBadge);

        var descLabel = new Label
        {
            Text = entry.Description,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        descLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
        descLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        middle.AddChild(descLabel);

        // Right column: monospace console command + live EditorKeyCap
        var right = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        right.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(7, s));
        row.AddChild(right);

        var cmdLabel = new Label
        {
            Text = entry.Command,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        cmdLabel.AddThemeFontOverride(EditorHudStyle.PropFont, _monoFont);
        cmdLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
        cmdLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        right.AddChild(cmdLabel);

        var keyCap = new EditorKeyCap
        {
            HudScale = MathF.Max(EditorHudStyle.MinScale, s * 0.88f),
        };
        keyCap.SetCommand(entry.Command);
        keyCap.Visible = !keyCap.IsUnbound;
        right.AddChild(keyCap);

        var view = new ResultRowView(index, entry, container, titleLabel, keyCap, normalBox, selectedBox);

        int capturedIndex = index;
        container.MouseEntered += () => SetSelectedIndex(capturedIndex, ensureVisible: false);
        container.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            {
                SetSelectedIndex(capturedIndex, ensureVisible: false);
                ExecuteSelected();
                container.AcceptEvent();
            }
        };

        return view;
    }

    private void ApplyRowHighlight(ResultRowView row, bool selected)
    {
        row.Container.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, selected ? row.SelectedBox : row.NormalBox);
        row.TitleLabel.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            selected ? EditorHudPalette.Bright : EditorHudPalette.Text);
    }

    private void RefreshKeyCaps()
    {
        for (int i = 0; i < _rowViews.Count; i++)
        {
            EditorKeyCap cap = _rowViews[i].KeyCap;
            cap.RefreshBind();
            cap.Visible = !cap.IsUnbound;
        }
    }

    private void UpdateCaptureBanner()
    {
        if (_captureTarget is null)
        {
            _captureBanner.Visible = false;
            return;
        }

        _captureLabel.Text = $"Press any key to bind to \"{_captureTarget.Title}\" ({_captureTarget.Command})  ·  Backspace unbind  ·  Esc cancel";
        _captureBanner.Visible = true;
    }

    private void PositionModal()
    {
        Vector2 vp = Size.X > 1f && Size.Y > 1f
            ? Size
            : (IsInsideTree() ? GetViewport().GetVisibleRect().Size : new Vector2(1280f, 720f));

        float s = _hudScale;
        float modalW = MathF.Min(EditorHudStyle.Px(BaseModalWidth, s), MathF.Max(280f, vp.X - ViewportMargin * 2f));
        float maxScrollH = MathF.Min(EditorHudStyle.Px(BaseMaxListHeight, s), MathF.Max(140f, vp.Y * 0.56f));
        _scroll.CustomMinimumSize = new Vector2(0f, maxScrollH);
        _modal.CustomMinimumSize = new Vector2(modalW, 0f);

        Vector2 minSize = _modal.GetCombinedMinimumSize();
        float h = MathF.Min(minSize.Y, MathF.Max(180f, vp.Y - ViewportMargin * 2f));
        _modal.Size = new Vector2(modalW, h);

        float x = MathF.Round((vp.X - modalW) * 0.5f);
        float y = MathF.Round(Mathf.Clamp(vp.Y * 0.11f, ViewportMargin, MathF.Max(ViewportMargin, vp.Y - h - ViewportMargin)));
        _modal.Position = new Vector2(x, y);
        QueueRedraw();
    }

    private void ApplyVisualStyle()
    {
        float s = _hudScale;

        StyleBoxFlat modalBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 10f, padV: 10f);
        modalBox.BorderColor = EditorHudPalette.BorderBright;
        _modal.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, modalBox);

        _modalBody.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _searchRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _searchIcon.IconSize = EditorHudStyle.Px(16, s);

        int searchPx = EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, s);
        _searchInput.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, searchPx);
        _searchInput.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(34, s));

        int capPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s);
        _countLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _countLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _captureBanner.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(EditorHudPalette.Accent, s, filled: true));
        _captureRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _captureIcon.IconSize = EditorHudStyle.Px(14, s);
        _captureLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _captureLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);

        _resultsStack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        _emptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        _emptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _emptyLabel.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(48, s));

        _footerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        float footerCapScale = MathF.Max(EditorHudStyle.MinScale, s * 0.85f);
        _footerUpCap.HudScale = footerCapScale;
        _footerDownCap.HudScale = footerCapScale;
        _footerEnterCombo.HudScale = footerCapScale;
        _footerBindCombo.HudScale = footerCapScale;
        _footerEscCombo.HudScale = footerCapScale;

        StyleFooterLabel(_footerArrowsLabel, capPx);
        StyleFooterLabel(_footerEnterLabel, capPx);
        StyleFooterLabel(_footerBindLabel, capPx);
        StyleFooterLabel(_footerEscLabel, capPx);
    }

    private static Label MakeFooterLabel(string text) => new()
    {
        Text = text + "   ",
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static void StyleFooterLabel(Label label, int fontPx)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private static StyleBoxFlat MakeRowBox(float scale, bool selected)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = selected ? EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.22f) : Colors.Transparent,
            BorderColor = selected ? EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.65f) : Colors.Transparent,
            ContentMarginLeft = EditorHudStyle.Px(8, scale),
            ContentMarginRight = EditorHudStyle.Px(8, scale),
            ContentMarginTop = EditorHudStyle.Px(5, scale),
            ContentMarginBottom = EditorHudStyle.Px(5, scale),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(selected ? 1 : 0);
        sb.SetCornerRadiusAll(EditorHudStyle.Px(4, scale));
        return sb;
    }

    private static Color CategoryToneColor(string category) => category switch
    {
        "Tool" => EditorHudPalette.Accent,
        "Workspace" => EditorHudPalette.Info,
        "CSG" or "Clip" => EditorHudPalette.Warn,
        "Lighting" => EditorHudPalette.Warn,
        "Map" => EditorHudPalette.Good,
        "Settings" or "HUD" => EditorHudPalette.DimText,
        _ => EditorHudPalette.Info,
    };

    private void SetBindSubscription(bool subscribe)
    {
        if (subscribe == _bindsSubscribed)
            return;
        if (subscribe)
            EditorBinds.Changed += OnBindsChanged;
        else
            EditorBinds.Changed -= OnBindsChanged;
        _bindsSubscribed = subscribe;
    }

    private void OnBindsChanged()
    {
        if (IsOpen)
            RefreshKeyCaps();
    }

    private sealed class ResultRowView
    {
        public readonly int Index;
        public readonly EditorCommandEntry Entry;
        public readonly PanelContainer Container;
        public readonly Label TitleLabel;
        public readonly EditorKeyCap KeyCap;
        public readonly StyleBoxFlat NormalBox;
        public readonly StyleBoxFlat SelectedBox;

        public ResultRowView(
            int index,
            EditorCommandEntry entry,
            PanelContainer container,
            Label titleLabel,
            EditorKeyCap keyCap,
            StyleBoxFlat normalBox,
            StyleBoxFlat selectedBox)
        {
            Index = index;
            Entry = entry;
            Container = container;
            TitleLabel = titleLabel;
            KeyCap = keyCap;
            NormalBox = normalBox;
            SelectedBox = selectedBox;
        }
    }
}
