using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Stacked click-through confirmation toast list anchored beneath the editor top/option bars (backlog H10).
///
/// Displays up to <see cref="MaxVisibleToasts"/> (4) concurrent fading toasts, each paired with a semantic
/// <see cref="EditorIconId"/> and tone-tinted border. Zero <c>_Process</c> overhead: driven directly by
/// <see cref="Tick"/> from <see cref="EditorHudShell.SyncState"/>.
/// </summary>
public sealed partial class EditorToastStack : CenterContainer
{
    /// <summary>Maximum simultaneous confirmation toasts shown in the stack.</summary>
    public const int MaxVisibleToasts = 4;

    private const ulong FadeDurationMsec = 450;

    private readonly VBoxContainer _column;
    private readonly ToastSlot[] _slots;
    private readonly List<ToastEntry> _entries = new(MaxVisibleToasts);
    private float _hudScale = 1f;

    public EditorToastStack()
    {
        Name = "EditorToastStack";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.End;

        _column = new VBoxContainer
        {
            Name = "Toasts",
            Alignment = BoxContainer.AlignmentMode.Begin,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_column);

        _slots = new ToastSlot[MaxVisibleToasts];
        for (int i = 0; i < MaxVisibleToasts; i++)
        {
            var panel = new PanelContainer
            {
                Name = $"Toast{i}",
                Visible = false,
                MouseFilter = MouseFilterEnum.Ignore,
                SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            };
            var row = new HBoxContainer
            {
                Name = "Row",
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            var icon = new EditorIconRect(EditorIconId.StatusOk, 13f, EditorHudPalette.Info)
            {
                Name = "Icon",
            };
            var label = new Label
            {
                Name = "Text",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            row.AddChild(icon);
            row.AddChild(label);
            panel.AddChild(row);
            _column.AddChild(panel);
            _slots[i] = new ToastSlot(panel, row, icon, label);
        }

        ApplyLayoutAndScale();
    }

    /// <summary>Number of currently active toasts.</summary>
    public int ActiveCount => _entries.Count;

    /// <summary>Push a confirmation toast onto the stack (evicts oldest when over <see cref="MaxVisibleToasts"/>).</summary>
    public void Push(
        string message,
        EditorTone tone = EditorTone.Info,
        double durationSeconds = 3.5,
        EditorIconId? icon = null,
        ulong? nowMsec = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        string trimmed = message.Trim();
        ulong now = nowMsec ?? Time.GetTicksMsec();
        ulong lifetime = (ulong)Math.Max(600.0, durationSeconds * 1000.0);
        EditorIconId resolvedIcon = icon ?? DefaultIconForTone(tone);

        // Deduplicate identical live toast by refreshing its timer and moving it to the latest slot.
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_entries[i].Message, trimmed, StringComparison.Ordinal) && _entries[i].Tone == tone)
            {
                _entries.RemoveAt(i);
                break;
            }
        }

        while (_entries.Count >= MaxVisibleToasts)
            _entries.RemoveAt(0);

        _entries.Add(new ToastEntry(trimmed, tone, resolvedIcon, now + lifetime));
        RefreshSlots(now);
    }

    /// <summary>Dismiss every active toast immediately.</summary>
    public void Clear()
    {
        _entries.Clear();
        for (int i = 0; i < _slots.Length; i++)
            _slots[i].Panel.Visible = false;
        Visible = false;
    }

    /// <summary>Advance expiry and fade-out alpha for active toasts. Cheap no-op when empty.</summary>
    public void Tick(ulong nowMsec, bool shellVisible)
    {
        if (_entries.Count == 0)
        {
            if (Visible)
                Visible = false;
            return;
        }

        bool expiredAny = false;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (nowMsec >= _entries[i].ExpireMsec)
            {
                _entries.RemoveAt(i);
                expiredAny = true;
            }
        }

        if (_entries.Count == 0)
        {
            Clear();
            return;
        }

        if (expiredAny)
        {
            RefreshSlots(nowMsec);
        }
        else
        {
            for (int i = 0; i < _entries.Count; i++)
                ApplyFadeAlpha(_slots[i].Panel, _entries[i].ExpireMsec, nowMsec);
        }

        Visible = shellVisible;
    }

    /// <summary>Rescale padding, typography, and top clearance when <c>cl_editor_hud_scale</c> changes.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyLayoutAndScale();
        RefreshSlots(Time.GetTicksMsec());
    }

    private void ApplyLayoutAndScale()
    {
        int topOffset = EditorHudStyle.Px(EditorTopBar.BaseHeight + 44f, _hudScale);
        OffsetTop = topOffset;
        OffsetBottom = topOffset;
        OffsetLeft = 0f;
        OffsetRight = 0f;

        _column.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4f, _hudScale));

        int fontPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        int iconPx = EditorHudStyle.Px(13f, _hudScale);
        int rowSep = EditorHudStyle.Px(6f, _hudScale);

        for (int i = 0; i < _slots.Length; i++)
        {
            ToastSlot slot = _slots[i];
            slot.Row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, rowSep);
            slot.Icon.IconSize = iconPx;
            slot.Label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            slot.Label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        }
    }

    private void RefreshSlots(ulong nowMsec)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            ToastSlot slot = _slots[i];
            if (i < _entries.Count)
            {
                ToastEntry e = _entries[i];
                Color accent = EditorHudPalette.ForTone(e.Tone);
                slot.Panel.AddThemeStyleboxOverride(
                    EditorHudStyle.PropPanel,
                    EditorHudStyle.MakeChipBox(accent, _hudScale, filled: false));
                slot.Icon.IconId = e.Icon;
                slot.Icon.IconColor = accent;
                slot.Label.Text = e.Message;
                ApplyFadeAlpha(slot.Panel, e.ExpireMsec, nowMsec);
                slot.Panel.Visible = true;
            }
            else
            {
                slot.Panel.Visible = false;
            }
        }

        Visible = _entries.Count > 0;
    }

    private static void ApplyFadeAlpha(PanelContainer panel, ulong expireMsec, ulong nowMsec)
    {
        ulong remaining = expireMsec > nowMsec ? expireMsec - nowMsec : 0;
        float alpha = remaining < FadeDurationMsec
            ? Math.Clamp(remaining / (float)FadeDurationMsec, 0f, 1f)
            : 1f;
        Color mod = panel.Modulate;
        if (MathF.Abs(mod.A - alpha) > 0.01f)
            panel.Modulate = new Color(1f, 1f, 1f, alpha);
    }

    private static EditorIconId DefaultIconForTone(EditorTone tone) => tone switch
    {
        EditorTone.Good => EditorIconId.StatusOk,
        EditorTone.Warn => EditorIconId.StatusWarning,
        EditorTone.Bad => EditorIconId.StatusError,
        EditorTone.Accent => EditorIconId.StatusOk,
        _ => EditorIconId.ToolNone,
    };

    private readonly record struct ToastEntry(string Message, EditorTone Tone, EditorIconId Icon, ulong ExpireMsec);

    private sealed record ToastSlot(PanelContainer Panel, HBoxContainer Row, EditorIconRect Icon, Label Label);
}
