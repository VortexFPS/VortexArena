using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Everyone whose work the game is built from, in three columns.</summary>
public sealed partial class CreditsPage : VxPage
{
    private const float AreaW = 1400f, NameH = 31f, HeadH = 46f, AfterH = 30f, ColumnGap = 44f;
    private const int Columns = 3;
    public override string Shot => "media";

    private ScrollContainer _scroll = null!;
    private float _held;

    protected override void Build()
    {
        float inner = Mathf.Min(AreaW, Wide) - 110f;
        VBoxContainer col = Vx.Col(0f,
            Vx.T("Made by the Xonotic community", Vx.Face.Display, 35f), Vx.Gap(h: 10f),
            Vx.T("Vortex Arena is built on Xonotic. The maps, weapons, models, music and rules come from the people below, and from everyone before them on Nexuiz.", Vx.Face.Body, 19f, Vx.ChipText, wrap: true),
            Vx.Gap(h: 26f));

        // A title with no names of its own ("Translators") heads the sections after it; all others stand by themselves.
        var part = new List<(string Section, string[] Names)>();
        string? over = null;
        void Flush()
        {
            if (part.Count == 0) return;
            if (over is not null) col.AddChild(Vx.Pad(Vx.T(over, Vx.Face.Display, 27f), 0f, 14f, 0f, 18f));
            col.AddChild(new Block(part.ToArray(), inner));
            part.Clear();
        }
        foreach (var (kind, section, names) in CreditsScreen.Credits)
        {
            bool title = kind == CreditsScreen.EntryKind.Title;
            if (title && (names.Length == 0 || over is not null || names.Length > 40)) { Flush(); over = names.Length == 0 ? section : null; }
            if (names.Length > 0) part.Add((section, names));
        }
        Flush();
        _scroll = Vx.Scroll(Vx.Pad(col, 0f, 32f, 24f, 40f));
        _scroll.FocusMode = FocusModeEnum.All;
        First = _scroll;
        Area(Vx.Pad(_scroll, 48f, 0f, 14f, 0f), Mid(AreaW), Top, null, Bottom, w: Mathf.Min(AreaW, Wide));
    }

    /// <summary>Some sections set in columns: each goes under whichever column is shortest, and a very long one is
    /// split evenly over all of them.</summary>
    private sealed partial class Block : Control
    {
        private readonly List<(float X, float Y, string Text, bool Head)> _lines = new();
        private readonly float _w = 0f;

        public Block((string Section, string[] Names)[] parts, float width)
        {
            MouseFilter = MouseFilterEnum.Ignore;
            _w = (width - (Columns - 1) * ColumnGap) / Columns;
            var y = new float[Columns];
            foreach ((string section, string[] names) in parts)
            {
                if (names.Length > 40)
                {
                    float top = y.Max() + HeadH;
                    _lines.Add((0f, y.Max(), section, true));
                    int per = (names.Length + Columns - 1) / Columns;
                    for (int i = 0; i < names.Length; i++) _lines.Add((i / per * (_w + ColumnGap), top + i % per * NameH, names[i], false));
                    Array.Fill(y, top + per * NameH + AfterH);
                    continue;
                }
                int c = Array.IndexOf(y, y.Min());
                float x = c * (_w + ColumnGap);
                _lines.Add((x, y[c], section, true));
                y[c] += HeadH;
                foreach (string n in names) { _lines.Add((x, y[c], n, false)); y[c] += NameH; }
                y[c] += AfterH;
            }
            CustomMinimumSize = new Vector2(0f, Vx.F(y.Max()));
        }

        public override void _Draw()
        {
            foreach ((float x, float y, string text, bool head) in _lines)
            {
                if (!head) { Vx.Text(this, Vx.F(x), Vx.F(y + NameH * 0.5f), text, Vx.Face.Semi, 20f, Vx.ChipText, Vx.F(_w)); continue; }
                float cy = Vx.F(y + 16f), w = Vx.Text(this, Vx.F(x), cy, Localization.Tr(text), Vx.Face.Display, 19f, Vx.Frost, Vx.F(_w)) + Vx.F(12);
                if (w < Vx.F(_w)) DrawRect(new Rect2(Vx.F(x) + w, Mathf.Round(cy), Vx.F(_w) - w, 1f), Vx.Light(0.28f));
            }
        }
    }

    public override void Tick(double delta)
    {
        // Up and down scroll for as long as they are held.
        float way = _scroll.HasFocus() && Host.Listening(this) ? Input.GetAxis(VxKey.Up, VxKey.Down) : 0f;
        _held = way == 0f ? 0f : Mathf.Lerp(_held, way, 1f - Mathf.Exp(-(float)delta * 10f));
        if (_held != 0f) _scroll.ScrollVertical += Mathf.RoundToInt(_held * Vx.F(1100) * (float)delta);
    }

    private void Licenses()
    {
        var panel = new VxPanel(gap: 14f, fill: Vx.Solid);
        panel.Body.AddChild(Vx.T("Licenses", Vx.Face.Display, 27f));
        foreach (string line in new[]
        {
            "Vortex Arena is free software under the GNU General Public License, version 3 or later. You may play it, study it, change it and pass it on.",
            "The maps, models, sounds and textures come from Xonotic and carry its licenses. The fonts Vortexal, Rajdhani and Inter are under the SIL Open Font License.",
            "The game runs on the Godot Engine, which is under the MIT License. The Vortex Arena name and logo are marks of the project.",
        })
        {
            Label l = Vx.T(line, Vx.Face.Body, 18f, Vx.ChipText, wrap: true);
            l.CustomMinimumSize = new Vector2(Vx.F(700), 0f);
            panel.Body.AddChild(l);
        }
        var ok = new VxButton("Close", VxButton.Kind.Primary, 2, Host.CloseOverlay, 160f);
        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, ok, new VxButton("Read the full license", VxButton.Kind.Plain, 2, () => Host.ConfirmExternalLink("https://www.gnu.org/licenses/gpl-3.0.html"))
            { TooltipText = Localization.Tr("Opens in your web browser") }), 0f, 8f, 0f, 0f));
        Host.Overlay(panel, ok);
    }

    protected override bool Shortcut(Key key)
    {
        if (key != Key.L) return false;
        Licenses();
        return true;
    }

    public override Control BarTools() => new VxButton("Licenses", VxButton.Kind.Plain, 3, Licenses);
    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Up", "Scroll up"), ("Down", "Scroll down"), ("L", "Licenses"), ("Esc", "Home") };
    public override string Status() => Localization.Tr("Free software under the GNU GPL");
}
