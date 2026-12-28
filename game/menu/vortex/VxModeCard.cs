using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Menu;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>What a game mode is about: its name, a few sentences, and its key rules as pills.</summary>
public sealed partial class VxModeCard : PanelContainer
{
    private const float Side = 14f, TitleH = 34f, TextSize = 18f, PillH = 25f, PillGap = 6f;

    private readonly VxItem _title;
    private readonly Label _text;
    private readonly HFlowContainer _pills;
    private readonly float _inner;                  // pixels
    private GametypeInfo? _shown;
    private ScrollContainer? _scroll;

    /// <summary>The height in pixels that holds every one of the modes.</summary>
    public float Tallest { get; }

    /// <param name="modes">All modes the card may be asked to show.</param>
    /// <param name="w">The card's width in design units.</param>
    public VxModeCard(IEnumerable<GametypeInfo> modes, float w)
    {
        MouseFilter = MouseFilterEnum.Ignore;
        _inner = Vx.F(w) - 2 * Vx.P(Side);
        AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Fill, Edge = Vx.Light(0.10f), Corner = 10f });
        _title = new VxItem(0f, TitleH, x =>
        {
            if (_shown is not { } m) return;
            x.Icon(Vx.ModeIcon(m.NetName) ?? Vx.ModeIcon("dm"), 0f, x.Size.Y * 0.5f, 26f);
            x.Put(Vx.F(36), x.Size.Y * 0.5f, VxServers.ModeName(m.NetName), Vx.Face.Semi, 21f, Vx.Frost, x.Size.X - Vx.F(36));
        }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        _text = Vx.Data("", Vx.Face.Body, TextSize, Vx.Muted, wrap: true);
        _text.VerticalAlignment = VerticalAlignment.Top;
        _text.AddThemeConstantOverride("line_spacing", 0);
        _pills = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        _pills.AddThemeConstantOverride("h_separation", Vx.P(PillGap));
        _pills.AddThemeConstantOverride("v_separation", Vx.P(PillGap));
        AddChild(Vx.Pad(Vx.Col(8f, _title, _text, _pills), Side, 10f, Side, 14f));
        Tallest = modes.Select(Measure).DefaultIfEmpty(0f).Max();
    }

    /// <summary>The card in a frame of a fixed height, which scrolls when that is less than the card needs.</summary>
    public ScrollContainer InScroll(float height)
    {
        _scroll = Vx.Scroll(this);
        _scroll.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        _scroll.CustomMinimumSize = new Vector2(0f, Mathf.Floor(height));
        return _scroll;
    }

    public void Show(GametypeInfo mode)
    {
        if (mode == _shown) return;
        _shown = mode;
        _title.QueueRedraw();
        _text.Text = Localization.Tr(mode.Description);
        foreach (Node n in _pills.GetChildren()) { _pills.RemoveChild(n); n.QueueFree(); }
        foreach (GametypePill p in mode.Pills)
        {
            string text = Localization.Tr(p.Text);
            VxPaint.Tone tone = p.Kind switch
            {
                GametypePillKind.Objective => VxPaint.Tone.Cyan,
                GametypePillKind.Goal => VxPaint.Tone.Amber,
                GametypePillKind.Time => VxPaint.Tone.Green,
                _ => VxPaint.Tone.Plain,
            };
            _pills.AddChild(new VxItem(0f, PillH, x => VxPaint.Chip(x, 0f, x.Size.Y * 0.5f, text, tone))
            {
                CustomMinimumSize = new Vector2(VxPaint.ChipWidth(text), Vx.F(PillH)),
                FocusMode = FocusModeEnum.None,
                MouseFilter = MouseFilterEnum.Pass,
                TooltipText = p.Kind is GametypePillKind.Goal or GametypePillKind.Time ? Localization.Tr("The usual limit. The map or your own match settings can change it.") : "",
            });
        }
        if (_scroll is not null) _scroll.ScrollVertical = 0;
    }

    private float Measure(GametypeInfo mode)
    {
        float text = Vx.Get(Vx.Face.Body).GetMultilineStringSize(Localization.Tr(mode.Description), HorizontalAlignment.Left, _inner, Vx.Fs(TextSize)).Y;
        float x = 0f;
        int rows = 1;
        foreach (GametypePill p in mode.Pills)
        {
            float w = VxPaint.ChipWidth(Localization.Tr(p.Text));
            if (x > 0f && x + w > _inner) { rows++; x = 0f; }
            x += w + Vx.P(PillGap);
        }
        // The last bit is for rounding: a line of text is a whole number of pixels high in the label.
        return Vx.P(10f) + Vx.F(TitleH) + Vx.P(8f) + Mathf.Ceil(text) + Vx.P(8f) + rows * Vx.F(PillH) + (rows - 1) * Vx.P(PillGap) + Vx.P(14f) + Vx.F(8);
    }
}
