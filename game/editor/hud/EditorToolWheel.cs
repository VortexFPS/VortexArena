using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Centered radial Tool &amp; Mode Wheel overlay for the map editor (backlog H6, overhaul plan §5, mockup 2).
///
/// Outer ring: all 14 <see cref="EditorTool"/> sectors starting with <see cref="EditorTool.Select"/> at
/// 12 o'clock and advancing clockwise, with crisp <see cref="EditorIconPainter"/> glyphs and live
/// <see cref="EditorBinds"/> keycap badges on bound tools.
/// Inner ring: the active tool's <see cref="ToolMode"/> sectors from <see cref="EditorTools.ModesFor"/>.
/// Centre hub: live readout card naming and explaining the currently hovered sector.
///
/// Event-driven (zero <c>_Process</c> overhead): opens on holding <c>Q</c> (or toggling when
/// <see cref="EditorHudShell.CvarWheelToggle"/> is non-zero), frees the pointer temporarily while open,
/// picks by mouse direction, commits on release/click, cancels in the centre dead-zone or on RMB/Esc,
/// and resizes the alignment grid via the scroll wheel.
/// </summary>
public sealed partial class EditorToolWheel : Control
{
    private const float BaseDeadRadius = 66f;
    private const float BaseInnerInnerRadius = 72f;
    private const float BaseInnerOuterRadius = 148f;
    private const float BaseOuterInnerRadius = 156f;
    private const float BaseOuterOuterRadius = 268f;
    private const float BaseOuterHoverRadius = 282f;
    private const int ArcSteps = 10;

    private static readonly Color ScrimColor = new(0.012f, 0.024f, 0.051f, 0.38f);
    private static readonly Color SectorFill = new(0.035f, 0.055f, 0.094f, 0.90f);
    private static readonly Color SectorBorder = new(0.576f, 0.651f, 0.753f, 0.36f);
    private static readonly Color ActiveFill = EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.30f);
    private static readonly Color HoverFill = EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.30f);
    private static readonly Color HubFill = new(0.020f, 0.039f, 0.078f, 0.95f);
    private static readonly Color MiniKeyBg = new(0.118f, 0.165f, 0.239f, 0.90f);

    private readonly CenterContainer _hubCenter;
    private readonly VBoxContainer _hubTextStack;
    private readonly Label _hubTitle;
    private readonly Label _hubDesc;
    private readonly Label _hubFooter;

    private readonly CenterContainer _legendAnchor;
    private readonly PanelContainer _legendPill;
    private readonly Label _legendLabel;

    private EditorTool _activeTool = EditorTool.Select;
    private ToolMode _activeMode = ToolMode.Object;
    private WheelHit _hover = WheelHit.None;
    private float _alignGridSize = 16f;
    private float _hudScale = 1f;
    private bool _toggleMode;
    private bool _bindsSubscribed;

    public EditorToolWheel()
    {
        Name = "EditorToolWheel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // Centre hub readout card (auto-wrapping labels centered over the hub disc).
        _hubCenter = new CenterContainer
        {
            Name = "HubCenter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hubCenter.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_hubCenter);

        _hubTextStack = new VBoxContainer
        {
            Name = "HubTextStack",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hubCenter.AddChild(_hubTextStack);

        _hubTitle = new Label
        {
            Name = "HubTitle",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hubTextStack.AddChild(_hubTitle);

        _hubDesc = new Label
        {
            Name = "HubDesc",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hubTextStack.AddChild(_hubDesc);

        _hubFooter = new Label
        {
            Name = "HubFooter",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hubTextStack.AddChild(_hubFooter);

        // Compact legend strip beneath the wheel showing live grid step & cancel hints.
        _legendAnchor = new CenterContainer
        {
            Name = "WheelLegendAnchor",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(_legendAnchor);

        _legendPill = new PanelContainer
        {
            Name = "WheelLegendPill",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _legendAnchor.AddChild(_legendPill);

        _legendLabel = new Label
        {
            Name = "WheelLegendLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _legendPill.AddChild(_legendLabel);

        Resized += OnViewportResized;
        ApplyVisualStyle();
    }

    /// <summary>True while the radial wheel is open and owning pointer direction.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>True when opened in press-to-toggle mode (<c>cl_editor_wheel_toggle 1</c> or console command).</summary>
    public bool IsToggleMode => _toggleMode;

    /// <summary>Current hovered sector hit.</summary>
    public WheelHit HoveredHit => _hover;

    /// <summary>Console command sink for executing the chosen sector or grid resize.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Raised whenever the wheel opens or closes so the host updates cursor capture.</summary>
    public event Action? StateChanged;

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

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyVisualStyle();
        if (IsOpen)
            QueueRedraw();
    }

    /// <summary>Update the live alignment grid size displayed in the wheel legend while open.</summary>
    public void UpdateAlignGridSize(float alignGridSize)
    {
        if (MathF.Abs(_alignGridSize - alignGridSize) < 0.001f)
            return;

        _alignGridSize = alignGridSize;
        if (IsOpen)
            RefreshLegendText();
    }

    /// <summary>
    /// Open the tool wheel centered in the viewport for <paramref name="activeTool"/> / <paramref name="activeMode"/>.
    /// Frees the cursor (via <see cref="StateChanged"/>) and warps the pointer to the centre dead-zone.
    /// </summary>
    public void Open(EditorTool activeTool, ToolMode activeMode, bool toggleMode, float alignGridSize = 16f)
    {
        _activeTool = activeTool;
        _activeMode = activeMode;
        _toggleMode = toggleMode;
        _alignGridSize = alignGridSize;
        _hover = WheelHit.None;

        IsOpen = true;
        Visible = true;
        MouseFilter = MouseFilterEnum.Stop;
        FocusMode = FocusModeEnum.All;

        ApplyVisualStyle();
        RefreshHubReadout();
        RefreshLegendText();

        // Notify host BEFORE warping the mouse so MouseCapture releases cursor lock first.
        StateChanged?.Invoke();

        if (IsInsideTree())
        {
            Viewport? vp = GetViewport();
            if (vp is not null)
            {
                Vector2 center = Size.X > 1f && Size.Y > 1f
                    ? Size * 0.5f
                    : vp.GetVisibleRect().Size * 0.5f;
                vp.WarpMouse(center);
            }
            GrabFocus();
        }

        QueueRedraw();
    }

    /// <summary>Execute the hovered sector's command (if outside the dead-zone) and close the wheel.</summary>
    public void CommitAndClose()
    {
        if (!IsOpen)
            return;

        string command = _hover.IsNone ? string.Empty : _hover.Command;
        CloseInternal();

        if (!string.IsNullOrEmpty(command))
            CommandSink?.Invoke(command);
    }

    /// <summary>Close the wheel without executing any command.</summary>
    public void Cancel()
    {
        if (!IsOpen)
            return;
        CloseInternal();
    }

    private void CloseInternal()
    {
        IsOpen = false;
        _hover = WheelHit.None;
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        if (HasFocus())
            ReleaseFocus();
        FocusMode = FocusModeEnum.None;
        QueueRedraw();
        StateChanged?.Invoke();
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!IsOpen)
            return;

        if (@event is InputEventMouseMotion mm)
        {
            UpdateHoverFromPosition(mm.Position);
            AcceptEvent();
            return;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.Pressed)
            {
                switch (mb.ButtonIndex)
                {
                    case MouseButton.Left:
                        UpdateHoverFromPosition(mb.Position);
                        CommitAndClose();
                        AcceptEvent();
                        return;

                    case MouseButton.Right:
                        Cancel();
                        AcceptEvent();
                        return;

                    case MouseButton.WheelUp:
                        CommandSink?.Invoke("editor_grid_snap_size +");
                        AcceptEvent();
                        return;

                    case MouseButton.WheelDown:
                        CommandSink?.Invoke("editor_grid_snap_size -");
                        AcceptEvent();
                        return;
                }
            }
            AcceptEvent();
            return;
        }

        if (@event is InputEventKey { Pressed: true, Echo: false } k)
        {
            // Leave Escape untouched so Shell._UnhandledKeyInput closes us cleanly on release without
            // opening the pause menu.
            if (k.Keycode == Key.Escape)
                return;

            // Digits 1-6 (or any bound editor digit) still jump straight to that bind while wheel is open.
            if (!k.CtrlPressed && !k.AltPressed)
            {
                int digit = DigitOf(k.Keycode);
                if (digit >= 0)
                {
                    string cmd = EditorBinds.CommandForDigit(digit);
                    if (!string.IsNullOrEmpty(cmd))
                    {
                        CloseInternal();
                        CommandSink?.Invoke(cmd);
                        AcceptEvent();
                        return;
                    }
                }
            }
        }
    }

    private void UpdateHoverFromPosition(Vector2 position)
    {
        Vector2 center = Size * 0.5f;
        float effScale = EffectiveWheelScale();
        float deadR = BaseDeadRadius * effScale;
        float innerOuterR = BaseInnerOuterRadius * effScale;

        // Infinite outer radius preserves directional marking-menu muscle memory past the drawn rim.
        WheelHit next = EditorToolWheelModel.HitTest(
            position.X - center.X,
            position.Y - center.Y,
            deadR,
            innerOuterR,
            float.PositiveInfinity,
            _activeTool);

        if (next != _hover)
        {
            _hover = next;
            RefreshHubReadout();
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        if (!IsOpen || Size.X <= 4f || Size.Y <= 4f)
            return;

        // Dim viewport scrim behind the wheel.
        DrawRect(new Rect2(Vector2.Zero, Size), ScrimColor, filled: true);

        Vector2 center = Size * 0.5f;
        float s = EffectiveWheelScale();
        float deadR = BaseDeadRadius * s;
        float innerInnerR = BaseInnerInnerRadius * s;
        float innerOuterR = BaseInnerOuterRadius * s;
        float outerInnerR = BaseOuterInnerRadius * s;
        float outerOuterR = BaseOuterOuterRadius * s;
        float outerHoverR = BaseOuterHoverRadius * s;

        Font font = EditorHudStyle.BodyFont ?? ThemeDB.FallbackFont;
        Font boldFont = EditorHudStyle.BoldFont ?? font;

        // ---- 1. Outer ring: all 14 EditorTools ----
        IReadOnlyList<EditorToolMeta> tools = EditorToolWheelModel.OuterSectors;
        int toolCount = tools.Count;
        float outerGap = 0.014f;
        int toolFontPx = Math.Max(9, (int)MathF.Round(11.5f * s));
        int keyFontPx = Math.Max(8, (int)MathF.Round(9.5f * s));
        float toolIconSize = MathF.Max(14f, 22f * s);
        float iconStroke = MathF.Max(1.2f, 1.55f * s);

        for (int i = 0; i < toolCount; i++)
        {
            EditorToolMeta meta = tools[i];
            bool isCurrent = meta.Tool == _activeTool;
            bool isHovered = _hover.IsOuterTool && _hover.SectorIndex == i;

            (float a0, float a1) = EditorToolWheelModel.SectorAngleSpan(i, toolCount, outerGap);
            float midAngle = EditorToolWheelModel.SectorCenterAngle(i, toolCount);
            float rOut = isHovered ? outerHoverR : outerOuterR;

            Color fill = isHovered ? HoverFill : isCurrent ? ActiveFill : SectorFill;
            Color border = isHovered ? EditorHudPalette.Info : isCurrent ? EditorHudPalette.Accent : SectorBorder;
            float borderW = isHovered ? MathF.Max(1.8f, 2.1f * s) : isCurrent ? MathF.Max(1.4f, 1.6f * s) : 1f;

            DrawAnnularSector(center, outerInnerR, rOut, a0, a1, fill, border, borderW);

            // Icon + label at mid-ring radius.
            float labelRadius = (outerInnerR + rOut) * 0.52f;
            (float mx, float my) = EditorToolWheelModel.PolarOffset(labelRadius, midAngle);
            Vector2 mid = center + new Vector2(mx, my);

            Color contentColor = isHovered
                ? EditorHudPalette.Bright
                : isCurrent
                    ? EditorHudPalette.Bright
                    : EditorHudPalette.Text;

            var iconRect = new Rect2(
                mid.X - toolIconSize * 0.5f,
                mid.Y - toolIconSize * 0.72f,
                toolIconSize,
                toolIconSize);
            EditorIconPainter.Draw(this, meta.Icon, iconRect, contentColor, iconStroke);

            Font labelFont = isHovered || isCurrent ? boldFont : font;
            float labelY = mid.Y + toolIconSize * 0.42f + labelFont.GetAscent(toolFontPx) * 0.65f;
            float labelWidth = 76f * s;
            DrawString(
                labelFont,
                new Vector2(mid.X - labelWidth * 0.5f, labelY),
                meta.DisplayName,
                HorizontalAlignment.Center,
                labelWidth,
                toolFontPx,
                contentColor);

            // Compact live EditorBinds key badge on inner rim for bound tools (1–6 etc.).
            string rawKey = EditorBinds.KeyLabel(meta.Command);
            if (!EditorGlyphParser.IsUnbound(rawKey))
            {
                string keyLabel = EditorGlyphParser.FormatKeyLabel(rawKey);
                (float kx, float ky) = EditorToolWheelModel.PolarOffset(outerInnerR + 18f * s, midAngle);
                Vector2 kp = center + new Vector2(kx, ky);
                float boxH = 15f * s;
                float boxW = MathF.Max(boxH, (keyLabel.Length * 7f + 8f) * s);
                var keyRect = new Rect2(kp.X - boxW * 0.5f, kp.Y - boxH * 0.5f, boxW, boxH);
                DrawRect(keyRect, MiniKeyBg, filled: true);
                DrawRect(keyRect, EditorHudPalette.BorderBright, filled: false, width: 1f);
                float keyBaseline = kp.Y + boldFont.GetAscent(keyFontPx) * 0.36f;
                DrawString(
                    boldFont,
                    new Vector2(keyRect.Position.X, keyBaseline),
                    keyLabel,
                    HorizontalAlignment.Center,
                    boxW,
                    keyFontPx,
                    EditorHudPalette.Bright);
            }
        }

        // ---- 2. Inner ring: active tool's ToolModes ----
        IReadOnlyList<ToolMode> modes = EditorToolWheelModel.InnerModesFor(_activeTool);
        int modeCount = modes.Count;
        if (modeCount > 0)
        {
            float innerGap = modeCount > 1 ? MathF.Min(0.025f, MathF.Tau / (modeCount * 16f)) : 0f;
            int modeFontPx = Math.Max(8, (int)MathF.Round((modeCount > 7 ? 9.5f : 10.5f) * s));
            float modeIconSize = MathF.Max(12f, (modeCount > 7 ? 14f : 17f) * s);
            float modeStroke = MathF.Max(1.1f, 1.35f * s);

            for (int i = 0; i < modeCount; i++)
            {
                ToolMode mode = modes[i];
                bool isCurrent = mode == _activeMode;
                bool isHovered = _hover.IsInnerMode && _hover.SectorIndex == i;

                (float a0, float a1) = modeCount == 1
                    ? (0f, MathF.Tau)
                    : EditorToolWheelModel.SectorAngleSpan(i, modeCount, innerGap);
                float midAngle = EditorToolWheelModel.SectorCenterAngle(i, modeCount);

                Color fill = isHovered ? HoverFill : isCurrent ? ActiveFill : SectorFill;
                Color border = isHovered ? EditorHudPalette.Info : isCurrent ? EditorHudPalette.Accent : SectorBorder;
                float borderW = isHovered ? MathF.Max(1.7f, 2.0f * s) : isCurrent ? MathF.Max(1.3f, 1.5f * s) : 1f;

                DrawAnnularSector(center, innerInnerR, innerOuterR, a0, a1, fill, border, borderW);

                float midR = (innerInnerR + innerOuterR) * 0.5f;
                (float mx, float my) = EditorToolWheelModel.PolarOffset(midR, midAngle);
                Vector2 mid = center + new Vector2(mx, my);

                Color contentColor = isHovered || isCurrent ? EditorHudPalette.Bright : EditorHudPalette.Text;
                var iconRect = new Rect2(
                    mid.X - modeIconSize * 0.5f,
                    mid.Y - modeIconSize * 0.72f,
                    modeIconSize,
                    modeIconSize);
                EditorIconPainter.Draw(this, EditorIconCatalog.ForMode(mode), iconRect, contentColor, modeStroke);

                string shortLabel = EditorToolRailModel.CompactModeLabel(mode);
                Font labelFont = isHovered || isCurrent ? boldFont : font;
                float labelY = mid.Y + modeIconSize * 0.42f + labelFont.GetAscent(modeFontPx) * 0.65f;
                float labelWidth = 64f * s;
                DrawString(
                    labelFont,
                    new Vector2(mid.X - labelWidth * 0.5f, labelY),
                    shortLabel,
                    HorizontalAlignment.Center,
                    labelWidth,
                    modeFontPx,
                    contentColor);
            }
        }

        // ---- 3. Directional indicator dot on the ring boundary toward the hovered sector ----
        if (!_hover.IsNone)
        {
            float targetAngle = _hover.IsOuterTool
                ? EditorToolWheelModel.SectorCenterAngle(_hover.SectorIndex, toolCount)
                : EditorToolWheelModel.SectorCenterAngle(_hover.SectorIndex, Math.Max(1, modeCount));
            float dotRadius = _hover.IsOuterTool ? (innerOuterR + outerInnerR) * 0.5f : deadR + 3f * s;
            (float px, float py) = EditorToolWheelModel.PolarOffset(dotRadius, targetAngle);
            Vector2 dotPos = center + new Vector2(px, py);
            DrawCircle(dotPos, 5.5f * s, HubFill);
            DrawCircle(dotPos, 4f * s, EditorHudPalette.Info);
        }

        // ---- 4. Centre hub disc ----
        DrawCircle(center, deadR, HubFill);
        DrawArc(
            center,
            deadR,
            0f,
            MathF.Tau,
            48,
            _hover.IsNone ? EditorHudPalette.BorderBright : EditorHudPalette.Info,
            width: _hover.IsNone ? 1.4f : 2f,
            antialiased: true);
    }

    private void DrawAnnularSector(
        Vector2 center,
        float rInner,
        float rOuter,
        float a0,
        float a1,
        Color fill,
        Color border,
        float borderWidth)
    {
        var poly = new Vector2[(ArcSteps + 1) * 2];
        for (int i = 0; i <= ArcSteps; i++)
        {
            float t = i / (float)ArcSteps;
            float a = a0 + (a1 - a0) * t;
            (float ox, float oy) = EditorToolWheelModel.PolarOffset(rOuter, a);
            poly[i] = center + new Vector2(ox, oy);
        }
        for (int i = 0; i <= ArcSteps; i++)
        {
            float t = 1f - i / (float)ArcSteps;
            float a = a0 + (a1 - a0) * t;
            (float ix, float iy) = EditorToolWheelModel.PolarOffset(rInner, a);
            poly[ArcSteps + 1 + i] = center + new Vector2(ix, iy);
        }

        DrawColoredPolygon(poly, fill);

        var outline = new Vector2[poly.Length + 1];
        Array.Copy(poly, outline, poly.Length);
        outline[^1] = poly[0];
        DrawPolyline(outline, border, borderWidth, antialiased: true);
    }

    private float EffectiveWheelScale()
    {
        float s = _hudScale;
        if (Size.X > 10f && Size.Y > 10f)
        {
            float maxFit = MathF.Min(Size.X, Size.Y) / 640f;
            if (maxFit < s)
                s = MathF.Max(0.55f, maxFit);
        }
        return s;
    }

    private void RefreshHubReadout()
    {
        EditorToolMeta curMeta = EditorToolRailModel.GetMeta(_activeTool);
        string nowText = _activeMode != ToolMode.None
            ? $"now: {curMeta.DisplayName} · {EditorToolRailModel.CompactModeLabel(_activeMode)}"
            : $"now: {curMeta.DisplayName}";

        if (_hover.IsNone)
        {
            _hubTitle.Text = curMeta.DisplayName;
            _hubTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
            _hubDesc.Text = "Move toward a tool or mode";
            _hubFooter.Text = "RMB / Esc cancel";
        }
        else
        {
            _hubTitle.Text = _hover.Label;
            _hubTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
            _hubDesc.Text = _hover.Description;
            _hubFooter.Text = nowText;
        }
    }

    private void RefreshLegendText()
    {
        string wheelKey = EditorGlyphParser.FormatKeyLabel(EditorBinds.KeyLabel("editor_wheel"));
        string gridText = _alignGridSize.ToString("0.###", CultureInfo.InvariantCulture);
        string commitHint = _toggleMode
            ? $"LMB / {wheelKey} choose"
            : $"Release {wheelKey} choose";
        _legendLabel.Text = $"{commitHint}   ·   Scroll: grid {gridText}u   ·   1–6 quick tool   ·   RMB / Esc cancel";
    }

    private void ApplyVisualStyle()
    {
        float s = EffectiveWheelScale();
        float hubBoxWidth = MathF.Max(84f, BaseDeadRadius * 1.72f * s);
        _hubTextStack.CustomMinimumSize = new Vector2(hubBoxWidth, 0f);
        _hubTextStack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, Math.Max(2, (int)MathF.Round(3f * s)));

        int titlePx = Math.Max(11, (int)MathF.Round(15f * s));
        int descPx = Math.Max(9, (int)MathF.Round(10.5f * s));
        int footPx = Math.Max(8, (int)MathF.Round(9.5f * s));

        _hubTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, titlePx);
        _hubTitle.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _hover.IsNone ? EditorHudPalette.Bright : EditorHudPalette.Info);
        if (EditorHudStyle.BoldFont is { } bold)
            _hubTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _hubDesc.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, descPx);
        _hubDesc.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        if (EditorHudStyle.BodyFont is { } body)
            _hubDesc.AddThemeFontOverride(EditorHudStyle.PropFont, body);

        _hubFooter.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, footPx);
        _hubFooter.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);

        int bottomOffset = EditorHudStyle.Px(EditorStatusBar.BaseHeight + 14f, _hudScale);
        _legendAnchor.OffsetTop = -bottomOffset;
        _legendAnchor.OffsetBottom = -bottomOffset;
        _legendAnchor.OffsetLeft = 0f;
        _legendAnchor.OffsetRight = 0f;

        _legendPill.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(EditorHudPalette.Info, _hudScale, filled: false));
        _legendLabel.AddThemeFontSizeOverride(
            EditorHudStyle.PropFontSize,
            EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
        _legendLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private void OnViewportResized()
    {
        ApplyVisualStyle();
        if (IsOpen)
            QueueRedraw();
    }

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
        if (!IsOpen)
            return;
        RefreshLegendText();
        QueueRedraw();
    }

    private static int DigitOf(Key key) => key switch
    {
        >= Key.Key0 and <= Key.Key9 => (int)(key - Key.Key0),
        >= Key.Kp0 and <= Key.Kp9 => (int)(key - Key.Kp0),
        _ => -1,
    };
}
