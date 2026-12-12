using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Click-through bottom-center horizontal hint strip (backlog H5, overhaul plan §4–§5, mockup 1).
///
/// Renders compact <c>(EditorInputCombo + short label)</c> chips for the active <see cref="EditorHintState"/>,
/// reading key bindings live from <see cref="Vmap.EditorBinds"/> whenever a hint references a bound command
/// and applying progressive fade alpha (<c>1.0</c> → <c>0.55</c> → hidden) in
/// <see cref="EditorHintsDisplayMode.UntilLearned"/> mode.
///
/// Positioned cleanly above the bottom status bar and completely click-through (<c>MouseFilter.Ignore</c>).
/// Reuses a fixed pool of chip slots and short-circuits when state/revision is unchanged for zero per-frame
/// allocations on steady frames.
/// </summary>
public sealed partial class EditorHintStrip : CenterContainer
{
    private const int MaxHintSlots = 8;
    private const float BaseBottomOffsetPx = 40f;

    private readonly PanelContainer _pill;
    private readonly HBoxContainer _row;
    private readonly HintChipSlot[] _slots;
    private readonly List<EditorVisibleHint> _scratch = new(MaxHintSlots);

    private EditorHintState _lastState = EditorHintState.Idle;
    private EditorHintsDisplayMode _lastMode = EditorHintsDisplayMode.UntilLearned;
    private int _lastRevision = -1;
    private bool _lastSuppressed = true;
    private bool _hasSynced;
    private float _hudScale = 1f;

    public EditorHintStrip()
    {
        Name = "EditorHintStrip";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 1f;
        AnchorBottom = 1f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.Begin;

        _pill = new PanelContainer
        {
            Name = "HintPill",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_pill);

        _row = new HBoxContainer
        {
            Name = "Row",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pill.AddChild(_row);

        _slots = new HintChipSlot[MaxHintSlots];
        for (int i = 0; i < MaxHintSlots; i++)
        {
            var group = new HBoxContainer
            {
                Name = $"Hint{i}",
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            var combo = new EditorInputCombo();
            var label = new Label
            {
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            group.AddChild(combo);
            group.AddChild(label);
            _row.AddChild(group);
            _slots[i] = new HintChipSlot(group, combo, label);
        }

        ApplyVisualStyle();
    }

    /// <summary>Current scaled UI factor applied to the strip.</summary>
    public float HudScale => _hudScale;

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor to spacing, fonts, and chip sizing.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyVisualStyle();
    }

    /// <summary>Hide the hint strip immediately without freeing pooled slot nodes.</summary>
    public void Clear()
    {
        if (!Visible && _lastSuppressed)
            return;

        _lastSuppressed = true;
        Visible = false;
    }

    /// <summary>
    /// Synchronize visible chips from <paramref name="tracker"/> and <paramref name="state"/>.
    /// Returns immediately with zero allocations when state, tracker revision, display mode, and
    /// suppression flag have not changed.
    /// </summary>
    public void Sync(EditorHintTracker tracker, EditorHintState state, bool suppressed = false)
    {
        ArgumentNullException.ThrowIfNull(tracker);

        if (_hasSynced
            && _lastState == state
            && _lastMode == tracker.DisplayMode
            && _lastRevision == tracker.Revision
            && _lastSuppressed == suppressed)
        {
            return;
        }

        _hasSynced = true;
        _lastState = state;
        _lastMode = tracker.DisplayMode;
        _lastRevision = tracker.Revision;
        _lastSuppressed = suppressed;

        if (suppressed || tracker.DisplayMode == EditorHintsDisplayMode.Never)
        {
            Visible = false;
            return;
        }

        tracker.FillVisibleHints(state, _scratch);
        int count = Math.Min(_scratch.Count, _slots.Length);
        if (count == 0)
        {
            Visible = false;
            return;
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            HintChipSlot slot = _slots[i];
            if (i < count)
            {
                EditorVisibleHint hint = _scratch[i];
                if (!string.IsNullOrEmpty(hint.BoundCommand))
                    slot.Combo.SetBoundCommand(hint.BoundCommand, hint.PrefixSpec, hint.SuffixSpec);
                else
                    slot.Combo.SetSpec(hint.InputSpec);

                slot.Label.Text = hint.Label;
                slot.Group.Modulate = new Color(1f, 1f, 1f, Math.Clamp(hint.Alpha, 0f, 1f));
                slot.Group.Visible = true;
            }
            else
            {
                slot.Group.Visible = false;
            }
        }

        Visible = true;
    }

    private void ApplyVisualStyle()
    {
        int bottomOffset = EditorHudStyle.Px(BaseBottomOffsetPx, _hudScale);
        OffsetTop = -bottomOffset;
        OffsetBottom = -bottomOffset;
        OffsetLeft = 0f;
        OffsetRight = 0f;

        Color bg = EditorHudPalette.Surface;
        bg.A = 0.80f;
        var pillBox = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = EditorHudPalette.WithAlpha(EditorHudPalette.BorderBright, 0.55f),
            ContentMarginLeft = EditorHudStyle.Px(14, _hudScale),
            ContentMarginRight = EditorHudStyle.Px(14, _hudScale),
            ContentMarginTop = EditorHudStyle.Px(5, _hudScale),
            ContentMarginBottom = EditorHudStyle.Px(5, _hudScale),
            AntiAliasing = true,
        };
        pillBox.SetBorderWidthAll(1);
        pillBox.SetCornerRadiusAll(EditorHudStyle.Px(16, _hudScale));
        _pill.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, pillBox);

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(14, _hudScale));

        int chipSep = EditorHudStyle.Px(5, _hudScale);
        int fontPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        for (int i = 0; i < _slots.Length; i++)
        {
            HintChipSlot slot = _slots[i];
            slot.Group.AddThemeConstantOverride(EditorHudStyle.PropSeparation, chipSep);
            slot.Combo.HudScale = _hudScale;
            slot.Label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            slot.Label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.BodyFont is { } body)
                slot.Label.AddThemeFontOverride(EditorHudStyle.PropFont, body);
        }
    }

    private readonly struct HintChipSlot
    {
        public readonly HBoxContainer Group;
        public readonly EditorInputCombo Combo;
        public readonly Label Label;

        public HintChipSlot(HBoxContainer group, EditorInputCombo combo, Label label)
        {
            Group = group;
            Combo = combo;
            Label = label;
        }
    }
}
