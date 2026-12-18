using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Tactile keyboard keycap badge (<c>.kbd</c> style) for editor HUD shortcuts (backlog H1).
///
/// Can display a static key label via <see cref="SetKey"/> or bind live to an <see cref="EditorBinds"/>
/// command via <see cref="SetCommand"/> so console rebinds (<c>editor_bind</c>) update the badge
/// immediately with zero polling.
/// </summary>
public sealed partial class EditorKeyCap : PanelContainer
{
    private readonly Label _label;
    private string _rawKey = EditorGlyphParser.UnboundLabel;
    private string? _boundCommand;
    private float _hudScale = 1f;
    private bool _compact;
    private bool _accent;
    private bool _subscribed;

    public EditorKeyCap()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;

        _label = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_label);
        ApplyVisuals();
    }

    public EditorKeyCap(string rawKey, float scale = 1f) : this()
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        SetKey(rawKey);
    }

    /// <summary>Normalized text currently shown inside the keycap (e.g. <c>Tab</c>, <c>G</c>, <c>--</c>).</summary>
    public string KeyText { get; private set; } = EditorGlyphParser.UnboundLabel;

    /// <summary>True when the keycap represents an unbound command (<c>--</c>).</summary>
    public bool IsUnbound { get; private set; } = true;

    /// <summary>Live <see cref="EditorBinds"/> command bound to this badge, or null for static keys.</summary>
    public string? BoundCommand => _boundCommand;

    /// <summary>When true, uses <c>.kbd.sm</c> proportions (16×16px, 9.5px bold font).</summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            ApplyVisuals();
        }
    }

    /// <summary>When true, uses <c>.kbd.acc</c> orange accent tint (active tool badge).</summary>
    public bool Accent
    {
        get => _accent;
        set
        {
            if (_accent == value) return;
            _accent = value;
            ApplyVisuals();
        }
    }

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            ApplyVisuals();
        }
    }

    public override void _EnterTree()
    {
        base._EnterTree();
        UpdateBindSubscription(wantSubscribed: _boundCommand is not null);
        if (_boundCommand is not null)
            RefreshBind();
    }

    public override void _ExitTree()
    {
        UpdateBindSubscription(wantSubscribed: false);
        base._ExitTree();
    }

    /// <summary>Set a static key string (e.g. <c>"Tab"</c>, <c>"Ctrl"</c>, <c>"[g]"</c>, <c>"[--]"</c>).</summary>
    public void SetKey(string? rawKey)
    {
        _boundCommand = null;
        UpdateBindSubscription(wantSubscribed: false);
        ApplyRawKey(rawKey);
    }

    /// <summary>Bind this badge live to an <see cref="EditorBinds"/> command (e.g. <c>"editor_tool Brush"</c>).</summary>
    public void SetCommand(string editorCommand)
    {
        _boundCommand = string.IsNullOrWhiteSpace(editorCommand) ? null : editorCommand.Trim();
        UpdateBindSubscription(wantSubscribed: IsInsideTree() && _boundCommand is not null);
        RefreshBind();
    }

    /// <summary>Re-query <see cref="EditorBinds.KeyLabel"/> when bound to a command.</summary>
    public void RefreshBind()
    {
        if (_boundCommand is null)
            return;

        ApplyRawKey(EditorBinds.KeyLabel(_boundCommand));
    }

    private void ApplyRawKey(string? rawKey)
    {
        _rawKey = rawKey ?? string.Empty;
        IsUnbound = EditorGlyphParser.IsUnbound(_rawKey);
        KeyText = EditorGlyphParser.FormatKeyLabel(_rawKey);
        ApplyVisuals();
    }

    private void ApplyVisuals()
    {
        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeKeyCapBox(_hudScale, IsUnbound, _compact, _accent));
        _label.Text = KeyText;
        int fontPx = EditorHudStyle.Px(_compact ? EditorHudStyle.BaseSmallKeyFontSize : EditorHudStyle.BaseKeyFontSize, _hudScale);
        _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        _label.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _accent ? EditorHudPalette.Bright : (IsUnbound ? EditorHudPalette.FaintText : EditorHudPalette.Text));
        if (EditorHudStyle.BoldFont is { } bold)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        int minW = EditorHudStyle.Px(_compact ? 16 : 20, _hudScale);
        int minH = EditorHudStyle.Px(_compact ? 16 : 20, _hudScale);
        CustomMinimumSize = new Vector2(minW, minH);
    }

    private void UpdateBindSubscription(bool wantSubscribed)
    {
        if (wantSubscribed == _subscribed)
            return;

        if (wantSubscribed)
            EditorBinds.Changed += OnBindsChanged;
        else
            EditorBinds.Changed -= OnBindsChanged;

        _subscribed = wantSubscribed;
    }

    private void OnBindsChanged() => RefreshBind();
}

/// <summary>
/// Procedural mini mouse silhouette highlighting a specific button, wheel direction, or pointer move
/// (backlog H1). Redraws only when properties change; zero allocations inside <see cref="_Draw"/>.
/// </summary>
public sealed partial class EditorMouseGlyph : Control
{
    private MouseGlyphKind _button = MouseGlyphKind.Left;
    private Color _highlightColor = EditorHudPalette.Accent;
    private Color _outlineColor = new(234f / 255f, 242f / 255f, 251f / 255f, 0.80f);
    private float _hudScale = 1f;

    public EditorMouseGlyph()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        UpdateMetrics();
    }

    public EditorMouseGlyph(MouseGlyphKind button, float scale = 1f) : this()
    {
        _button = button;
        _hudScale = EditorHudStyle.ClampScale(scale);
        UpdateMetrics();
    }

    public MouseGlyphKind Button
    {
        get => _button;
        set
        {
            if (_button == value) return;
            _button = value;
            QueueRedraw();
        }
    }

    public Color HighlightColor
    {
        get => _highlightColor;
        set
        {
            if (_highlightColor == value) return;
            _highlightColor = value;
            QueueRedraw();
        }
    }

    public Color OutlineColor
    {
        get => _outlineColor;
        set
        {
            if (_outlineColor == value) return;
            _outlineColor = value;
            QueueRedraw();
        }
    }

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            UpdateMetrics();
        }
    }

    private void UpdateMetrics()
    {
        CustomMinimumSize = new Vector2(EditorHudStyle.Px(15, _hudScale), EditorHudStyle.Px(21, _hudScale));
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (Size.X <= 2f || Size.Y <= 2f)
            return;

        float w = MathF.Max(1f, 1.25f * _hudScale);
        float padX = Size.X * 0.10f;
        float padY = Size.Y * 0.06f;
        float bodyW = Size.X - padX * 2f;
        float bodyH = Size.Y - padY * 2f;
        float cx = Size.X * 0.5f;
        float splitY = padY + bodyH * 0.48f;
        float r = bodyW * 0.49f;
        float topArcCy = padY + r;
        float botArcCy = padY + bodyH - r;

        // Mouse body silhouette polygon (capsule)
        Vector2[] body = BuildCapsule(cx, topArcCy, botArcCy, r);
        DrawColoredPolygon(body, EditorHudPalette.SurfaceSolid);

        // Highlight active button quadrant
        if (_button == MouseGlyphKind.Left)
        {
            Vector2[] leftQuad = BuildTopHalfButton(cx, topArcCy, r, splitY, isRight: false);
            DrawColoredPolygon(leftQuad, _highlightColor);
        }
        else if (_button == MouseGlyphKind.Right)
        {
            Vector2[] rightQuad = BuildTopHalfButton(cx, topArcCy, r, splitY, isRight: true);
            DrawColoredPolygon(rightQuad, _highlightColor);
        }

        // Body outline + horizontal/vertical button dividers
        DrawPolyline(CloseLoop(body), _outlineColor, w, antialiased: true);
        DrawLine(new Vector2(cx - r, splitY), new Vector2(cx + r, splitY), _outlineColor, w * 0.85f, antialiased: true);
        DrawLine(new Vector2(cx, padY + 1f), new Vector2(cx, splitY), _outlineColor, w * 0.85f, antialiased: true);

        // Center scroll wheel pill (.mouse.w uses --info blue)
        float wheelW = MathF.Max(2f, bodyW * 0.24f);
        float wheelH = MathF.Max(3f, bodyH * 0.22f);
        var wheelRect = new Rect2(cx - wheelW * 0.5f, padY + bodyH * 0.14f, wheelW, wheelH);
        bool wheelHot = _button is MouseGlyphKind.Middle or MouseGlyphKind.Wheel
            or MouseGlyphKind.WheelUp or MouseGlyphKind.WheelDown;
        Color wheelColor = _button is MouseGlyphKind.Wheel or MouseGlyphKind.WheelUp or MouseGlyphKind.WheelDown
            ? EditorHudPalette.Info
            : _highlightColor;
        DrawRect(wheelRect, wheelHot ? wheelColor : EditorHudPalette.DimText, filled: true);

        // Directional hints for wheel up/down or pointer move
        if (_button is MouseGlyphKind.Wheel or MouseGlyphKind.WheelUp)
        {
            Vector2[] up =
            {
                new(cx - wheelW * 0.9f, padY + bodyH * 0.68f),
                new(cx, padY + bodyH * 0.56f),
                new(cx + wheelW * 0.9f, padY + bodyH * 0.68f),
            };
            DrawPolyline(up, _highlightColor, w, antialiased: true);
        }
        if (_button is MouseGlyphKind.Wheel or MouseGlyphKind.WheelDown)
        {
            Vector2[] dn =
            {
                new(cx - wheelW * 0.9f, padY + bodyH * 0.74f),
                new(cx, padY + bodyH * 0.86f),
                new(cx + wheelW * 0.9f, padY + bodyH * 0.74f),
            };
            DrawPolyline(dn, _highlightColor, w, antialiased: true);
        }
        if (_button == MouseGlyphKind.Move)
        {
            float my = padY + bodyH * 0.72f;
            float span = bodyW * 0.26f;
            DrawLine(new Vector2(cx - span, my), new Vector2(cx + span, my), _highlightColor, w, antialiased: true);
            DrawLine(new Vector2(cx, my - span), new Vector2(cx, my + span), _highlightColor, w, antialiased: true);
        }
    }

    private static Vector2[] BuildCapsule(float cx, float topCy, float botCy, float r)
    {
        const int arcSteps = 6;
        var pts = new Vector2[(arcSteps + 1) * 2];
        int idx = 0;
        for (int i = 0; i <= arcSteps; i++)
        {
            float ang = MathF.PI + (MathF.PI * i / arcSteps);
            pts[idx++] = new Vector2(cx + MathF.Cos(ang) * r, topCy + MathF.Sin(ang) * r);
        }
        for (int i = 0; i <= arcSteps; i++)
        {
            float ang = MathF.PI * i / arcSteps;
            pts[idx++] = new Vector2(cx + MathF.Cos(ang) * r, botCy + MathF.Sin(ang) * r);
        }
        return pts;
    }

    private static Vector2[] BuildTopHalfButton(float cx, float topCy, float r, float splitY, bool isRight)
    {
        const int steps = 5;
        var pts = new Vector2[steps + 3];
        pts[0] = new Vector2(cx, splitY);
        if (!isRight)
        {
            pts[1] = new Vector2(cx - r, splitY);
            for (int i = 0; i <= steps; i++)
            {
                float ang = MathF.PI + (MathF.PI * 0.5f * i / steps);
                pts[2 + i] = new Vector2(cx + MathF.Cos(ang) * r, topCy + MathF.Sin(ang) * r);
            }
        }
        else
        {
            for (int i = 0; i <= steps; i++)
            {
                float ang = MathF.PI * 1.5f + (MathF.PI * 0.5f * i / steps);
                pts[1 + i] = new Vector2(cx + MathF.Cos(ang) * r, topCy + MathF.Sin(ang) * r);
            }
            pts[steps + 2] = new Vector2(cx + r, splitY);
        }
        return pts;
    }

    private static Vector2[] CloseLoop(Vector2[] poly)
    {
        var loop = new Vector2[poly.Length + 1];
        Array.Copy(poly, loop, poly.Length);
        loop[^1] = poly[0];
        return loop;
    }
}

/// <summary>
/// Horizontal strip of parsed <see cref="EditorInputGlyph"/> badges (keycaps, mouse silhouettes, and
/// <c>+</c>/<c>Hold</c> separators). Supports static specs (<see cref="SetSpec"/>) and live
/// <see cref="EditorBinds"/> command binding (<see cref="SetBoundCommand"/>).
/// </summary>
public sealed partial class EditorInputCombo : HBoxContainer
{
    private string _spec = string.Empty;
    private string? _boundCommand;
    private string? _prefixSpec;
    private string? _suffixSpec;
    private float _hudScale = 1f;
    private bool _subscribed;

    public EditorInputCombo()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        ApplyContainerSpacing();
    }

    public EditorInputCombo(string spec, float scale = 1f) : this()
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        ApplyContainerSpacing();
        SetSpec(spec);
    }

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            ApplyContainerSpacing();
            Rebuild();
        }
    }

    public override void _EnterTree()
    {
        base._EnterTree();
        UpdateBindSubscription(wantSubscribed: _boundCommand is not null);
        if (_boundCommand is not null)
            RefreshBind();
    }

    public override void _ExitTree()
    {
        UpdateBindSubscription(wantSubscribed: false);
        base._ExitTree();
    }

    /// <summary>Display a static combo spec (e.g. <c>"Ctrl+Z"</c>, <c>"Shift+LMB"</c>, <c>"Hold RMB"</c>).</summary>
    public void SetSpec(string? spec)
    {
        _boundCommand = null;
        _prefixSpec = null;
        _suffixSpec = null;
        UpdateBindSubscription(wantSubscribed: false);

        string next = spec ?? string.Empty;
        if (next == _spec && GetChildCount() > 0)
            return;

        _spec = next;
        Rebuild();
    }

    /// <summary>
    /// Display the live key bound to <paramref name="editorCommand"/> in <see cref="EditorBinds"/>,
    /// optionally surrounded by a gesture prefix (e.g. <c>"Hold"</c>) or combo suffix (e.g. <c>"Wheel"</c>).
    /// </summary>
    public void SetBoundCommand(string editorCommand, string? prefixSpec = null, string? suffixSpec = null)
    {
        _boundCommand = string.IsNullOrWhiteSpace(editorCommand) ? null : editorCommand.Trim();
        _prefixSpec = string.IsNullOrWhiteSpace(prefixSpec) ? null : prefixSpec.Trim();
        _suffixSpec = string.IsNullOrWhiteSpace(suffixSpec) ? null : suffixSpec.Trim();
        UpdateBindSubscription(wantSubscribed: IsInsideTree() && _boundCommand is not null);
        RefreshBind();
    }

    /// <summary>Re-resolve the bound command key and rebuild tokens if the binding changed.</summary>
    public void RefreshBind()
    {
        if (_boundCommand is null)
            return;

        string key = EditorBinds.KeyLabel(_boundCommand);
        string composed = key;
        if (!string.IsNullOrEmpty(_prefixSpec))
            composed = $"{_prefixSpec} {composed}";
        if (!string.IsNullOrEmpty(_suffixSpec))
            composed = $"{composed}+{_suffixSpec}";

        if (composed == _spec && GetChildCount() > 0)
            return;

        _spec = composed;
        Rebuild();
    }

    private void ApplyContainerSpacing()
        => AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, _hudScale));

    private void Rebuild()
    {
        while (GetChildCount() > 0)
        {
            Node child = GetChild(0);
            RemoveChild(child);
            child.QueueFree();
        }

        IReadOnlyList<EditorInputGlyph> glyphs = EditorGlyphParser.Parse(_spec);
        for (int i = 0; i < glyphs.Count; i++)
        {
            EditorInputGlyph glyph = glyphs[i];
            switch (glyph.Kind)
            {
                case GlyphKind.KeyCap:
                {
                    var cap = new EditorKeyCap(glyph.Label, _hudScale);
                    AddChild(cap);
                    break;
                }

                case GlyphKind.MouseButton:
                {
                    var mouse = new EditorMouseGlyph(glyph.Mouse, _hudScale)
                    {
                        TooltipText = glyph.Label,
                    };
                    AddChild(mouse);
                    break;
                }

                case GlyphKind.Separator:
                {
                    var sep = new Label
                    {
                        Text = glyph.Label,
                        VerticalAlignment = VerticalAlignment.Center,
                        MouseFilter = MouseFilterEnum.Ignore,
                    };
                    sep.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _hudScale));
                    sep.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
                    AddChild(sep);
                    break;
                }
            }
        }
    }

    private void UpdateBindSubscription(bool wantSubscribed)
    {
        if (wantSubscribed == _subscribed)
            return;

        if (wantSubscribed)
            EditorBinds.Changed += OnBindsChanged;
        else
            EditorBinds.Changed -= OnBindsChanged;

        _subscribed = wantSubscribed;
    }

    private void OnBindsChanged() => RefreshBind();
}
