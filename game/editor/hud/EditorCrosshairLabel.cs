using System;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Click-through crosshair readout card (backlog H5, overhaul plan §4–§5, mockup 1), replacing legacy
/// <c>EditorActionPanel</c> per decision O6-B.
///
/// Anchors just below viewport center (or above center for <see cref="EditorTool.Waypoint"/> so waypoint
/// diagnostics below the aimed node stay unobstructed). Displays:
/// <list type="bullet">
///   <item>Top row: hovered subject + distance, green live drag number, or red refusal badge with
///         <see cref="EditorIconId.StatusError"/>.</item>
///   <item>Second compact row: up to three <see cref="EditorInputCombo"/> + verb pairs (LMB / Shift+LMB / RMB),
///         automatically hidden during active drags where the drag line + hint strip already convey it cleanly.</item>
/// </list>
///
/// Diffs incoming <see cref="EditorCrosshairData"/> by content so steady frames perform zero allocations and
/// zero Godot property writes.
/// </summary>
public sealed partial class EditorCrosshairLabel : CenterContainer
{
    private const float BaseCenterGapPx = 26f;

    private readonly PanelContainer _card;
    private readonly VBoxContainer _rows;
    private readonly HBoxContainer _topRow;
    private readonly EditorIconRect _refusalIcon;
    private readonly Label _titleLabel;
    private readonly Label _subtitleLabel;
    private readonly HBoxContainer _actionsRow;
    private readonly ActionSlot[] _slots;

    private EditorCrosshairData _lastData = EditorCrosshairData.Hidden;
    private EditorTone _cardTone = EditorTone.Neutral;
    private bool _hasApplied;
    private bool _placeAbove;
    private float _hudScale = 1f;

    public EditorCrosshairLabel()
    {
        Name = "EditorCrosshairLabel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0.5f;
        AnchorBottom = 0.5f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.End;

        _card = new PanelContainer
        {
            Name = "Card",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_card);

        _rows = new VBoxContainer
        {
            Name = "Rows",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _card.AddChild(_rows);

        _topRow = new HBoxContainer
        {
            Name = "TopRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _rows.AddChild(_topRow);

        _refusalIcon = new EditorIconRect(EditorIconId.StatusError, 14f, EditorHudPalette.Bad)
        {
            Name = "RefusalIcon",
            Visible = false,
        };
        _topRow.AddChild(_refusalIcon);

        _titleLabel = new Label
        {
            Name = "Title",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _topRow.AddChild(_titleLabel);

        _subtitleLabel = new Label
        {
            Name = "Subtitle",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _topRow.AddChild(_subtitleLabel);

        _actionsRow = new HBoxContainer
        {
            Name = "ActionsRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _rows.AddChild(_actionsRow);

        _slots = new ActionSlot[EditorCrosshairFormatter.MaxActions];
        for (int i = 0; i < _slots.Length; i++)
        {
            var group = new HBoxContainer
            {
                Name = $"Action{i}",
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            var combo = new EditorInputCombo();
            var verb = new Label
            {
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            group.AddChild(combo);
            group.AddChild(verb);
            _actionsRow.AddChild(group);
            _slots[i] = new ActionSlot(group, combo, verb);
        }

        ApplyAnchorOffset();
        ApplyVisualStyle();
    }

    /// <summary>Current scaled UI factor applied to this overlay.</summary>
    public float HudScale => _hudScale;

    /// <summary>Update <c>cl_editor_hud_scale</c> metrics and card chrome when the scale changes.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyAnchorOffset();
        ApplyVisualStyle();
    }

    /// <summary>Hide the crosshair readout cleanly without reallocating controls.</summary>
    public void Clear()
    {
        if (_hasApplied && !_lastData.Visible && !Visible)
            return;

        _lastData = EditorCrosshairData.Hidden;
        _hasApplied = true;
        Visible = false;
    }

    /// <summary>
    /// Apply a formatted <see cref="EditorCrosshairData"/> snapshot. No-op when content matches the
    /// previously applied snapshot (zero allocations and zero redraw churn on steady frames).
    /// </summary>
    public void Apply(in EditorCrosshairData data)
    {
        if (_hasApplied && _lastData.ContentEquals(in data))
            return;

        bool anchorChanged = !_hasApplied || _placeAbove != data.PlaceAboveCenter;
        EditorTone nextTone = MapTone(data.Tone);
        bool toneChanged = !_hasApplied || _cardTone != nextTone;

        _lastData = data;
        _hasApplied = true;
        _placeAbove = data.PlaceAboveCenter;
        _cardTone = nextTone;

        if (!data.Visible)
        {
            Visible = false;
            return;
        }

        if (anchorChanged)
            ApplyAnchorOffset();
        if (toneChanged)
            ApplyCardToneStyle();

        // Top row: refusal badge (with StatusError icon) OR subject+distance OR green live drag value.
        _refusalIcon.Visible = data.HasRefusal;
        _titleLabel.Text = data.HasRefusal ? data.Refusal : data.Title;
        _titleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, ResolveTitleColor(nextTone));

        bool showSubtitle = !string.IsNullOrEmpty(data.Subtitle);
        _subtitleLabel.Visible = showSubtitle;
        if (showSubtitle)
            _subtitleLabel.Text = $"\u00b7 {data.Subtitle}";

        // Second compact row: mouse/key combos + verbs (hidden during active drag to keep the drag line uncluttered).
        bool showActions = !data.IsDragReadout && data.Actions is { Count: > 0 };
        _actionsRow.Visible = showActions;
        if (showActions)
        {
            int count = Math.Min(data.Actions.Count, _slots.Length);
            for (int i = 0; i < _slots.Length; i++)
            {
                ActionSlot slot = _slots[i];
                if (i < count)
                {
                    EditorCrosshairAction action = data.Actions[i];
                    slot.Combo.SetSpec(action.InputSpec);
                    slot.Verb.Text = action.Verb;
                    slot.Group.Visible = true;
                }
                else
                {
                    slot.Group.Visible = false;
                }
            }
        }

        Visible = true;
    }

    private void ApplyAnchorOffset()
    {
        int gap = EditorHudStyle.Px(BaseCenterGapPx, _hudScale);
        if (_placeAbove)
        {
            GrowVertical = GrowDirection.Begin;
            OffsetTop = -gap;
            OffsetBottom = -gap;
        }
        else
        {
            GrowVertical = GrowDirection.End;
            OffsetTop = gap;
            OffsetBottom = gap;
        }
        OffsetLeft = 0f;
        OffsetRight = 0f;
    }

    private void ApplyVisualStyle()
    {
        ApplyCardToneStyle();

        _rows.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, _hudScale));
        _topRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        _actionsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, _hudScale));

        _refusalIcon.IconSize = EditorHudStyle.Px(14, _hudScale);

        int titlePx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _hudScale);

        _titleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, titlePx);
        _titleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, ResolveTitleColor(_cardTone));
        if (EditorHudStyle.BoldFont is { } bold)
            _titleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _subtitleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _subtitleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        if (EditorHudStyle.BodyFont is { } body)
            _subtitleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, body);

        int slotSep = EditorHudStyle.Px(4, _hudScale);
        for (int i = 0; i < _slots.Length; i++)
        {
            ActionSlot slot = _slots[i];
            slot.Group.AddThemeConstantOverride(EditorHudStyle.PropSeparation, slotSep);
            slot.Combo.HudScale = _hudScale;
            slot.Verb.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            slot.Verb.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.BodyFont is { } bodyFont)
                slot.Verb.AddThemeFontOverride(EditorHudStyle.PropFont, bodyFont);
        }
    }

    private void ApplyCardToneStyle()
    {
        _card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeCardBox(_cardTone, _hudScale));
    }

    private static StyleBoxFlat MakeCardBox(EditorTone tone, float scale)
    {
        Color bg = tone == EditorTone.Bad
            ? EditorHudPalette.SurfaceRaised.Lerp(EditorHudPalette.Bad, 0.16f)
            : EditorHudPalette.Surface;
        bg.A = 0.86f;

        Color border = tone switch
        {
            EditorTone.Bad => EditorHudPalette.WithAlpha(EditorHudPalette.Bad, 0.90f),
            EditorTone.Good => EditorHudPalette.WithAlpha(EditorHudPalette.Good, 0.82f),
            EditorTone.Accent => EditorHudPalette.AccentBorder,
            EditorTone.Info => EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.72f),
            EditorTone.Warn => EditorHudPalette.WithAlpha(EditorHudPalette.Warn, 0.80f),
            _ => EditorHudPalette.Border,
        };

        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = EditorHudStyle.Px(9, scale),
            ContentMarginRight = EditorHudStyle.Px(9, scale),
            ContentMarginTop = EditorHudStyle.Px(5, scale),
            ContentMarginBottom = EditorHudStyle.Px(5, scale),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(EditorHudStyle.Px(4, scale));
        return sb;
    }

    private static Color ResolveTitleColor(EditorTone tone) => tone switch
    {
        EditorTone.Bad => EditorHudPalette.Bad,
        EditorTone.Good => EditorHudPalette.Good,
        EditorTone.Warn => EditorHudPalette.Warn,
        _ => EditorHudPalette.Bright,
    };

    private static EditorTone MapTone(EditorCrosshairTone tone) => tone switch
    {
        EditorCrosshairTone.Accent => EditorTone.Accent,
        EditorCrosshairTone.Info => EditorTone.Info,
        EditorCrosshairTone.Good => EditorTone.Good,
        EditorCrosshairTone.Warn => EditorTone.Warn,
        EditorCrosshairTone.Bad => EditorTone.Bad,
        _ => EditorTone.Neutral,
    };

    private readonly struct ActionSlot
    {
        public readonly HBoxContainer Group;
        public readonly EditorInputCombo Combo;
        public readonly Label Verb;

        public ActionSlot(HBoxContainer group, EditorInputCombo combo, Label verb)
        {
            Group = group;
            Combo = combo;
            Verb = verb;
        }
    }
}
