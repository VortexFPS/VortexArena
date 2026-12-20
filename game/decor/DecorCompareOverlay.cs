using System;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Decor;

/// <summary>
/// Viewport overlay control for Phase 4 D17 &amp; D14 visual comparison modes
/// (overhaul plan §11.4, Mockup 10):
/// <list type="bullet">
///   <item><b><see cref="DecorCompareMode.SplitWipeV"/>:</b> thin draggable vertical divider line with a
///     centered grab handle plus <c>"Original"</c> (left) and <c>"Decorated"</c> (right) pill badges.</item>
///   <item><b><see cref="DecorCompareMode.OriginalHoldC"/>:</b> top pill badge
///     <c>"Comparing: Original (release C to return)"</c>.</item>
///   <item><b><see cref="DecorCompareMode.SolidCollisionView"/>:</b> top banner
///     <c>"What is solid — Decoration is visual only"</c> with optional D14 fairness summary.</item>
/// </list>
///
/// <para><b>Zero <c>_Process</c> overhead:</b> updates strictly from state setters, resize signals, and
/// pointer drag events on the divider handle. Uses cached <see cref="StringName"/> style tokens via
/// <see cref="EditorHudStyle"/> (zero XG0001 allocations).</para>
/// </summary>
public sealed partial class DecorCompareOverlay : Control
{
    public const string OriginalPillText = "Original";
    public const string DecoratedPillText = "Decorated";
    public const string HoldCBadgeText = "Comparing: Original (release C to return)";
    public const string SolidBannerTitleText = "What is solid — Decoration is visual only";

    private const float TopOffsetBasePx = 64f;
    private const float HandleHitWidthBasePx = 36f;
    private const float PillGapBasePx = 16f;
    private const float EdgeMarginBasePx = 12f;

    private readonly Control _splitLayer;
    private readonly ColorRect _dividerShadow;
    private readonly ColorRect _dividerLine;
    private readonly Control _handleHitArea;
    private readonly PanelContainer _handleKnob;
    private readonly Label _handleGlyph;

    private readonly PanelContainer _originalPill;
    private readonly Label _originalPillLabel;
    private readonly PanelContainer _decoratedPill;
    private readonly Label _decoratedPillLabel;

    private readonly PanelContainer _holdCBadge;
    private readonly Label _holdCLabel;

    private readonly PanelContainer _solidBanner;
    private readonly VBoxContainer _solidBannerCol;
    private readonly HBoxContainer _solidTitleRow;
    private readonly Label _solidTitleLabel;
    private readonly EditorHudButton _solidCloseButton;
    private readonly Label _solidSubLabel;

    private DecorRenderer? _boundRenderer;
    private DecorCompareMode _mode = DecorCompareMode.Decorated;
    private float _splitX = DecorCompareState.DefaultSplitX;
    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _dragging;
    private string _themeSuffix = string.Empty;

    /// <summary>Active visual compare mode rendered by this overlay.</summary>
    public DecorCompareMode Mode => _mode;

    /// <summary>Current normalized horizontal split position in <c>[0.02, 0.98]</c>.</summary>
    public float SplitX => _splitX;

    /// <summary>True while the user is actively dragging the split-wipe divider handle.</summary>
    public bool IsDragging => _dragging;

    /// <summary>Raised whenever the user drags or resets the vertical split-wipe divider.</summary>
    public event Action<float>? SplitXChanged;

    /// <summary>Raised when the user clicks the banner exit button (or requests return to Decorated view).</summary>
    public event Action? ExitCompareRequested;

    public DecorCompareOverlay()
    {
        Name = "DecorCompareOverlay";
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Visible = false;

        // =========================================================================
        //  1. V Split-Wipe Layer (vertical divider + draggable handle + L/R pills)
        // =========================================================================
        _splitLayer = new Control
        {
            Name = "SplitWipeLayer",
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _splitLayer.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(_splitLayer);

        _dividerShadow = new ColorRect
        {
            Name = "DividerShadow",
            Color = new Color(0f, 0f, 0f, 0.55f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _splitLayer.AddChild(_dividerShadow);

        _dividerLine = new ColorRect
        {
            Name = "DividerLine",
            Color = new Color(0.95f, 0.97f, 1.0f, 0.92f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _splitLayer.AddChild(_dividerLine);

        _handleHitArea = new Control
        {
            Name = "SplitHandleHitArea",
            MouseFilter = MouseFilterEnum.Stop,
            MouseDefaultCursorShape = CursorShape.Hsize,
            TooltipText = "Drag left or right to compare Original vs Decorated (double-click to center)",
        };
        _handleHitArea.GuiInput += OnHandleGuiInput;
        _splitLayer.AddChild(_handleHitArea);

        _handleKnob = new PanelContainer
        {
            Name = "SplitHandleKnob",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _handleHitArea.AddChild(_handleKnob);

        _handleGlyph = new Label
        {
            Name = "SplitHandleGlyph",
            Text = "<|>",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _handleKnob.AddChild(_handleGlyph);

        (_originalPill, _originalPillLabel) = CreatePill("OriginalPill", OriginalPillText);
        _splitLayer.AddChild(_originalPill);

        (_decoratedPill, _decoratedPillLabel) = CreatePill("DecoratedPill", DecoratedPillText);
        _splitLayer.AddChild(_decoratedPill);

        // =========================================================================
        //  2. Hold-C Original Compare Pill Badge
        // =========================================================================
        (_holdCBadge, _holdCLabel) = CreatePill("HoldCCompareBadge", HoldCBadgeText);
        _holdCBadge.Visible = false;
        AddChild(_holdCBadge);

        // =========================================================================
        //  3. D14 "What is solid" Diagnostic Banner
        // =========================================================================
        _solidBanner = new PanelContainer
        {
            Name = "SolidCollisionBanner",
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        AddChild(_solidBanner);

        _solidBannerCol = new VBoxContainer
        {
            Name = "SolidBannerCol",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _solidBanner.AddChild(_solidBannerCol);

        _solidTitleRow = new HBoxContainer
        {
            Name = "SolidBannerTitleRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _solidBannerCol.AddChild(_solidTitleRow);

        _solidTitleLabel = new Label
        {
            Name = "SolidBannerTitle",
            Text = SolidBannerTitleText,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _solidTitleRow.AddChild(_solidTitleLabel);

        _solidCloseButton = new EditorHudButton("Exit", EditorIconId.Close, compact: true, scale: _hudScale)
        {
            Name = "SolidBannerExitBtn",
            TooltipText = "Exit \"What is solid\" collision diagnostic view",
        };
        _solidCloseButton.Pressed += () => ExitCompareRequested?.Invoke();
        _solidTitleRow.AddChild(_solidCloseButton);

        _solidSubLabel = new Label
        {
            Name = "SolidBannerSub",
            Text = "Walkable space and brush collision are unchanged by decoration.",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _solidBannerCol.AddChild(_solidSubLabel);

        Resized += RelayoutAll;

        ApplyChrome();
        RelayoutAll();
    }

    public override void _ExitTree()
    {
        BindRenderer(null);
    }

    // =============================================================================================
    //  Public API
    // =============================================================================================

    /// <summary>
    /// Optionally bind a <see cref="DecorRenderer"/> so dragging the split handle updates shader
    /// uniforms immediately and external mode changes on the renderer keep this overlay in sync.
    /// </summary>
    public void BindRenderer(DecorRenderer? renderer)
    {
        if (ReferenceEquals(_boundRenderer, renderer))
            return;

        if (_boundRenderer is not null)
            _boundRenderer.CompareStateChanged -= OnRendererCompareStateChanged;

        _boundRenderer = renderer;
        if (_boundRenderer is not null)
        {
            _boundRenderer.CompareStateChanged += OnRendererCompareStateChanged;
            SetCompareMode(_boundRenderer.CompareMode, _boundRenderer.SplitWipeX);
        }
    }

    /// <summary>Update the active compare mode and optional split divider coordinate.</summary>
    public void SetCompareMode(DecorCompareMode mode, float? splitX = null)
    {
        _mode = mode;
        if (splitX.HasValue)
            _splitX = DecorCompareState.ClampSplitX(splitX.Value);

        if (_mode != DecorCompareMode.SplitWipeV)
            _dragging = false;

        Visible = _mode != DecorCompareMode.Decorated;
        _splitLayer.Visible = _mode == DecorCompareMode.SplitWipeV;
        _holdCBadge.Visible = _mode == DecorCompareMode.OriginalHoldC;
        _solidBanner.Visible = _mode == DecorCompareMode.SolidCollisionView;

        SyncMouseFilters();
        RelayoutAll();
    }

    /// <summary>Update the split-wipe divider coordinate in <c>[0.02, 0.98]</c> without switching modes.</summary>
    public void SetSplitX(float splitX)
    {
        float clamped = DecorCompareState.ClampSplitX(splitX);
        if (MathF.Abs(_splitX - clamped) <= 1e-5f)
            return;

        _splitX = clamped;
        if (_mode == DecorCompareMode.SplitWipeV)
            RelayoutSplitLayer();
    }

    /// <summary>Optional style/variant label shown alongside <c>"Decorated"</c> on the right-hand split pill.</summary>
    public void SetThemeLabel(string? themeDisplayName, string? variantDisplayName = null)
    {
        string theme = themeDisplayName?.Trim() ?? string.Empty;
        string variant = variantDisplayName?.Trim() ?? string.Empty;

        if (theme.Length == 0)
            _themeSuffix = string.Empty;
        else if (variant.Length > 0)
            _themeSuffix = $" · {theme} ({variant})";
        else
            _themeSuffix = $" · {theme}";

        _decoratedPillLabel.Text = DecoratedPillText + _themeSuffix;
        if (_mode == DecorCompareMode.SplitWipeV)
            RelayoutSplitLayer();
    }

    /// <summary>Display a D14 <see cref="DecorFairnessReport"/> summary line inside the Solid Collision banner.</summary>
    public void SetFairnessSummary(DecorFairnessReport? fairness)
    {
        _solidSubLabel.Text = fairness is null
            ? "Walkable space and brush collision are unchanged by decoration."
            : $"{fairness.SummaryBadge} — walkable space and brush collision are identical.";
        if (_mode == DecorCompareMode.SolidCollisionView)
            RelayoutCenterBanner(_solidBanner);
    }

    /// <summary>Toggle interactive mouse hit-capture for cursor-free vs mouse-look editor modes.</summary>
    public void SetInteractive(bool clickable)
    {
        _interactive = clickable;
        if (!clickable)
            _dragging = false;
        SyncMouseFilters();
    }

    /// <summary>True when a clickable part of this overlay (split handle or exit button) covers <paramref name="viewportPoint"/>.</summary>
    public bool ContainsPoint(Vector2 viewportPoint)
    {
        if (!IsVisibleInTree() || !_interactive)
            return false;
        if (_mode == DecorCompareMode.SplitWipeV && _handleHitArea.GetGlobalRect().HasPoint(viewportPoint))
            return true;
        if (_mode == DecorCompareMode.SolidCollisionView && _solidCloseButton.GetGlobalRect().HasPoint(viewportPoint))
            return true;
        return false;
    }

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor to pills, handle, and banners.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        _solidCloseButton.HudScale = _hudScale;
        ApplyChrome();
        RelayoutAll();
    }

    /// <summary>Refresh palette styles immediately (e.g. after toggling high-contrast mode).</summary>
    public void RefreshChrome()
    {
        ApplyChrome();
        RelayoutAll();
    }

    // =============================================================================================
    //  Input Handling & Layout (zero _Process)
    // =============================================================================================

    private void OnRendererCompareStateChanged(DecorCompareMode mode, float splitX)
    {
        SetCompareMode(mode, splitX);
    }

    private void OnHandleGuiInput(InputEvent @event)
    {
        if (_mode != DecorCompareMode.SplitWipeV || !_interactive)
            return;

        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                if (mb.DoubleClick)
                {
                    ApplyDraggedSplitX(DecorCompareState.DefaultSplitX);
                    _dragging = false;
                }
                else
                {
                    _dragging = true;
                    UpdateSplitFromGlobalX(mb.GlobalPosition.X);
                }
            }
            else
            {
                _dragging = false;
            }
            AcceptEvent();
        }
        else if (@event is InputEventMouseMotion mm && _dragging)
        {
            UpdateSplitFromGlobalX(mm.GlobalPosition.X);
            AcceptEvent();
        }
    }

    private void UpdateSplitFromGlobalX(float globalX)
    {
        float width = MathF.Max(1f, Size.X > 1f ? Size.X : GetViewportRect().Size.X);
        float normalized = (globalX - GlobalPosition.X) / width;
        ApplyDraggedSplitX(normalized);
    }

    private void ApplyDraggedSplitX(float rawSplitX)
    {
        float clamped = DecorCompareState.ClampSplitX(rawSplitX);
        if (MathF.Abs(_splitX - clamped) <= 1e-5f)
            return;

        _splitX = clamped;
        RelayoutSplitLayer();

        if (_boundRenderer is not null && GodotObject.IsInstanceValid(_boundRenderer))
            _boundRenderer.SetSplitWipeX(_splitX);

        SplitXChanged?.Invoke(_splitX);
    }

    private void SyncMouseFilters()
    {
        bool canDrag = _interactive && _mode == DecorCompareMode.SplitWipeV;
        _handleHitArea.MouseFilter = canDrag ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;

        bool canClickSolidClose = _interactive && _mode == DecorCompareMode.SolidCollisionView;
        _solidCloseButton.MouseFilter = canClickSolidClose ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
    }

    private void RelayoutAll()
    {
        if (_mode == DecorCompareMode.SplitWipeV)
            RelayoutSplitLayer();
        else if (_mode == DecorCompareMode.OriginalHoldC)
            RelayoutCenterBanner(_holdCBadge);
        else if (_mode == DecorCompareMode.SolidCollisionView)
            RelayoutCenterBanner(_solidBanner);
    }

    private void RelayoutSplitLayer()
    {
        Vector2 vpSize = Size.X > 1f && Size.Y > 1f ? Size : GetViewportRect().Size;
        if (vpSize.X <= 1f || vpSize.Y <= 1f)
            return;

        float x = MathF.Round(vpSize.X * _splitX);
        float lineW = MathF.Max(2f, EditorHudStyle.Px(2, _hudScale));
        float shadowW = lineW + 2f;
        float hitW = EditorHudStyle.Px(HandleHitWidthBasePx, _hudScale);

        _dividerShadow.Position = new Vector2(x - shadowW * 0.5f, 0f);
        _dividerShadow.Size = new Vector2(shadowW, vpSize.Y);

        _dividerLine.Position = new Vector2(x - lineW * 0.5f, 0f);
        _dividerLine.Size = new Vector2(lineW, vpSize.Y);

        _handleHitArea.Position = new Vector2(x - hitW * 0.5f, 0f);
        _handleHitArea.Size = new Vector2(hitW, vpSize.Y);

        Vector2 knobSize = _handleKnob.GetCombinedMinimumSize();
        float knobW = MathF.Max(EditorHudStyle.Px(34, _hudScale), knobSize.X);
        float knobH = MathF.Max(EditorHudStyle.Px(28, _hudScale), knobSize.Y);
        _handleKnob.Position = new Vector2((hitW - knobW) * 0.5f, (vpSize.Y - knobH) * 0.5f);
        _handleKnob.Size = new Vector2(knobW, knobH);

        float topY = EditorHudStyle.Px(TopOffsetBasePx, _hudScale);
        float gap = EditorHudStyle.Px(PillGapBasePx, _hudScale);
        float margin = EditorHudStyle.Px(EdgeMarginBasePx, _hudScale);

        Vector2 origMin = _originalPill.GetCombinedMinimumSize();
        float origX = Math.Clamp(x - gap - origMin.X, margin, MathF.Max(margin, vpSize.X - origMin.X - margin));
        _originalPill.Position = new Vector2(origX, topY);
        _originalPill.Size = origMin;

        Vector2 decMin = _decoratedPill.GetCombinedMinimumSize();
        float decX = Math.Clamp(x + gap, margin, MathF.Max(margin, vpSize.X - decMin.X - margin));
        _decoratedPill.Position = new Vector2(decX, topY);
        _decoratedPill.Size = decMin;
    }

    private void RelayoutCenterBanner(PanelContainer banner)
    {
        Vector2 vpSize = Size.X > 1f && Size.Y > 1f ? Size : GetViewportRect().Size;
        if (vpSize.X <= 1f || vpSize.Y <= 1f)
            return;

        Vector2 minSize = banner.GetCombinedMinimumSize();
        float topY = EditorHudStyle.Px(TopOffsetBasePx, _hudScale);
        float x = MathF.Max(EditorHudStyle.Px(EdgeMarginBasePx, _hudScale), (vpSize.X - minSize.X) * 0.5f);
        banner.Position = new Vector2(MathF.Round(x), topY);
        banner.Size = minSize;
    }

    // =============================================================================================
    //  Styling Helpers (EditorHudStyle + EditorHudPalette)
    // =============================================================================================

    private static (PanelContainer Panel, Label Label) CreatePill(string name, string text)
    {
        var panel = new PanelContainer
        {
            Name = name,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        var label = new Label
        {
            Name = name + "Label",
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        panel.AddChild(label);
        return (panel, label);
    }

    private void ApplyChrome()
    {
        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        int headerPx = EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, _hudScale);

        // Split handle grabber capsule
        _handleKnob.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakePillBox(EditorHudPalette.SurfaceRaised, EditorHudPalette.AccentBorder, padH: 7f, padV: 4f, radius: 14f));
        StyleLabel(_handleGlyph, captionPx, EditorHudPalette.Bright, bold: true);

        // Original (left) & Decorated (right) pill badges
        _originalPill.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakePillBox(EditorHudPalette.SurfaceRaised, EditorHudPalette.BorderBright, padH: 12f, padV: 6f, radius: 14f));
        StyleLabel(_originalPillLabel, bodyPx, EditorHudPalette.Text, bold: true);

        _decoratedPill.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakePillBox(EditorHudPalette.SurfaceRaised, EditorHudPalette.AccentBorder, padH: 12f, padV: 6f, radius: 14f));
        StyleLabel(_decoratedPillLabel, bodyPx, EditorHudPalette.Bright, bold: true);

        // Hold-C compare badge
        _holdCBadge.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakePillBox(EditorHudPalette.SurfaceRaised, EditorHudPalette.Warn, padH: 16f, padV: 8f, radius: 16f));
        StyleLabel(_holdCLabel, headerPx, EditorHudPalette.Bright, bold: true);

        // Solid Collision diagnostic banner
        _solidBanner.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakePillBox(EditorHudPalette.SurfaceRaised, EditorHudPalette.Info, padH: 16f, padV: 8f, radius: 10f));
        _solidBannerCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, _hudScale));
        _solidTitleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(12, _hudScale));
        StyleLabel(_solidTitleLabel, headerPx, EditorHudPalette.Bright, bold: true);
        StyleLabel(_solidSubLabel, captionPx, EditorHudPalette.DimText, bold: false);
    }

    private StyleBoxFlat MakePillBox(Color bg, Color border, float padH, float padV, float radius)
    {
        int r = EditorHudStyle.Px(radius, _hudScale);
        int bw = Math.Max(1, EditorHudStyle.Px(1.5f, _hudScale));
        return new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = bw,
            BorderWidthRight = bw,
            BorderWidthTop = bw,
            BorderWidthBottom = bw,
            CornerRadiusTopLeft = r,
            CornerRadiusTopRight = r,
            CornerRadiusBottomLeft = r,
            CornerRadiusBottomRight = r,
            ContentMarginLeft = EditorHudStyle.Px(padH, _hudScale),
            ContentMarginRight = EditorHudStyle.Px(padH, _hudScale),
            ContentMarginTop = EditorHudStyle.Px(padV, _hudScale),
            ContentMarginBottom = EditorHudStyle.Px(padV, _hudScale),
            ShadowColor = new Color(0f, 0f, 0f, 0.42f),
            ShadowSize = EditorHudStyle.Px(6, _hudScale),
            ShadowOffset = new Vector2(0f, EditorHudStyle.Px(2, _hudScale)),
        };
    }

    private static void StyleLabel(Label label, int fontSize, Color color, bool bold)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontSize);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        Font? font = bold ? EditorHudStyle.BoldFont : EditorHudStyle.BodyFont;
        if (font is not null)
            label.AddThemeFontOverride(EditorHudStyle.PropFont, font);
    }
}
