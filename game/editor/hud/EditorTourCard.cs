using System;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Lightweight dismissible bottom-right first-run tour card driven by <see cref="EditorTourModel"/> and
/// <c>cl_editor_tour_done</c> (backlog H10).
///
/// Inherits <see cref="EditorHudPanel"/> so cursor-mode clickability, hit-testing, and HUD scaling stay
/// automatically synchronized with <see cref="EditorHudShell"/>. Replayable anytime via <c>editor_tour</c>.
/// </summary>
public sealed partial class EditorTourCard : EditorHudPanel
{
    private const float BaseWidthPx = 312f;
    private const float BaseRightMarginPx = 12f;
    private const float BaseBottomClearPx = EditorStatusBar.BaseHeight + 14f;

    private readonly EditorTourModel _model;
    private readonly Action? _onDismissed;
    private Vector2 _viewportSize;
    private bool _avoidBlocksBottomDock;

    private readonly HBoxContainer _titleRow;
    private readonly EditorIconRect _stepIcon;
    private readonly Label _stepTitle;
    private readonly EditorHudChip _keyChip;
    private readonly Label _bodyLabel;
    private readonly Label _cursorTip;
    private readonly HSeparator _footerSep;
    private readonly HBoxContainer _footerRow;
    private readonly EditorHudButton _skipButton;
    private readonly Control _spacer;
    private readonly EditorHudButton _backButton;
    private readonly EditorHudButton _nextButton;

    public EditorTourCard() : this(new EditorTourModel(active: false), null)
    {
    }

    public EditorTourCard(EditorTourModel model, Action? onDismissed)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _onDismissed = onDismissed;

        PanelId = "editor.tour_card";
        Name = "EditorTourCard";
        Visible = false;

        AnchorLeft = 1f;
        AnchorRight = 1f;
        AnchorTop = 1f;
        AnchorBottom = 1f;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.Begin;

        SetRaised(true);
        ConfigureHeader("Quick Tour  (1 / 5)", EditorIconId.WorkspaceFly, collapsible: false, closable: true, onClose: DismissTour);

        _titleRow = new HBoxContainer { Name = "TitleRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_titleRow);

        _stepIcon = new EditorIconRect(EditorIconId.WorkspaceFly, 16f, EditorHudPalette.Accent);
        _titleRow.AddChild(_stepIcon);

        _stepTitle = new Label
        {
            Name = "StepTitle",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _titleRow.AddChild(_stepTitle);

        _keyChip = new EditorHudChip("", EditorTone.Info, icon: null, onClick: null, filled: false);
        _titleRow.AddChild(_keyChip);

        _bodyLabel = new Label
        {
            Name = "BodyText",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_bodyLabel);

        _cursorTip = new Label
        {
            Name = "CursorTip",
            Text = "Press Tab to free the cursor and click controls, or run editor_tour anytime.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_cursorTip);

        _footerSep = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerSep);

        _footerRow = new HBoxContainer { Name = "Footer", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerRow);

        _skipButton = new EditorHudButton("Skip", compact: true);
        _skipButton.Pressed += DismissTour;
        _footerRow.AddChild(_skipButton);

        _spacer = new Control
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _footerRow.AddChild(_spacer);

        _backButton = new EditorHudButton("Back", compact: true);
        _backButton.Pressed += OnBackPressed;
        _footerRow.AddChild(_backButton);

        _nextButton = new EditorHudButton("Next", compact: true) { IsActive = true };
        _nextButton.Pressed += OnNextPressed;
        _footerRow.AddChild(_nextButton);

        ApplyTourChrome();
        RefreshView();
    }

    /// <summary>Underlying Godot-free tour state model.</summary>
    public EditorTourModel Model => _model;

    /// <summary>Open the tour from step 0.</summary>
    public void RestartTour()
    {
        _model.Restart();
        RefreshView();
    }

    /// <summary>Dismiss the tour card and notify the owner to persist <c>cl_editor_tour_done 1</c>.</summary>
    public void DismissTour()
    {
        _model.Dismiss();
        Visible = false;
        _onDismissed?.Invoke();
    }

    /// <summary>Synchronize visibility with <c>cl_editor_tour_done</c> and cursor interactivity state.</summary>
    public void SyncVisibility(bool shellActive, bool suppressed, bool pointerVisible)
    {
        _cursorTip.Visible = !pointerVisible;
        Visible = shellActive && !suppressed && _model.IsActive;
    }

    public override void ApplyHudScale(float scale)
    {
        base.ApplyHudScale(scale);
        ApplyTourChrome();
    }

    /// <summary>Update card width and vertical clearance for the active viewport and workspace.</summary>
    public void UpdateLayout(Vector2 viewportSize, bool avoidBlocksBottomDock)
    {
        if (viewportSize.IsEqualApprox(_viewportSize) && avoidBlocksBottomDock == _avoidBlocksBottomDock)
            return;
        _viewportSize = viewportSize;
        _avoidBlocksBottomDock = avoidBlocksBottomDock;
        ApplyTourChrome();
    }

    private void OnBackPressed()
    {
        if (_model.Prev())
            RefreshView();
    }

    private void OnNextPressed()
    {
        if (_model.IsLastStep)
        {
            DismissTour();
            return;
        }

        if (_model.Next())
            RefreshView();
    }

    private void RefreshView()
    {
        EditorTourStep step = _model.Current;
        SetHeaderTitle($"Quick Tour  ({_model.CurrentStep + 1} / {_model.TotalSteps})");
        _stepIcon.IconId = step.Icon;
        _stepTitle.Text = step.Title;
        _keyChip.SetText(step.KeyHint);
        _keyChip.Visible = !string.IsNullOrEmpty(step.KeyHint);
        _bodyLabel.Text = step.Body;

        _backButton.Disabled = _model.IsFirstStep;
        _nextButton.SetLabel(_model.IsLastStep ? "Done" : "Next");
        Visible = _model.IsActive;
        SyncInteractivity();
    }

    private void ApplyTourChrome()
    {
        float s = HudScale;
        EditorTourPlacement layout = EditorHudResponsiveLayout.ComputeTourPlacement(
            s,
            _viewportSize.X,
            _viewportSize.Y,
            _avoidBlocksBottomDock);
        int widthPx = layout.WidthPx;
        int rightPx = layout.RightMarginPx;
        int bottomPx = layout.BottomClearPx;

        CustomMinimumSize = new Vector2(widthPx, 0f);
        OffsetLeft = -(rightPx + widthPx);
        OffsetRight = -rightPx;
        OffsetTop = -bottomPx;
        OffsetBottom = -bottomPx;

        _titleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6f, s));
        _footerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6f, s));

        _stepIcon.IconSize = EditorHudStyle.Px(16f, s);
        _keyChip.HudScale = s;

        int titlePx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        _stepTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, titlePx);
        _stepTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _stepTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        _bodyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _bodyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        int tipPx = EditorHudStyle.Px(10.5f, s);
        _cursorTip.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, tipPx);
        _cursorTip.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);

        _skipButton.HudScale = s;
        _backButton.HudScale = s;
        _nextButton.HudScale = s;
    }
}
