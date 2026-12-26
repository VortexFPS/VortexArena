using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Nades;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The guide: topics, the things in the picked topic, and what the picked thing does. A search looks through
/// every topic at once.</summary>
public sealed partial class GuidePage : VxPage
{
    private const float TopicW = 290f, EntryW = 420f, TextW = 900f;
    public override string Shot => "media";
    public override bool ShowsFirst => true;

    private static readonly Dictionary<string, IReadOnlyList<GuideEntry>> Read = new();
    private readonly List<VxItem> _topics = new();
    private readonly Dictionary<int, string> _last = new();              // the entry last looked at in each topic
    private List<(int Topic, GuideEntry Entry)> _list = new();
    private VxTable _table = null!;
    private Label _name = null!, _where = null!;
    private TextureRect _icon = null!;
    private RichTextLabel _text = null!;
    private int _topic;
    private string _search = "";

    private static (string Name, string Icon)[] Topics => DialogMediaGuide.Topics;

    protected override void Build()
    {
        StatusEffectsCatalog.RegisterAll();
        NadeRegistry.RegisterAll();

        // ---- topics
        _topics.Clear();
        VBoxContainer col = Vx.Col(0f);
        for (int i = 0; i < Topics.Length; i++)
        {
            int at = i;
            Texture2D? icon = Vx.Mask(Topics[i].Icon);
            string name = Localization.Tr(Topics[i].Name);
            var t = new VxItem(0f, 50f, x =>
            {
                x.RowBack();
                x.Icon(icon, Vx.F(48), x.Size.Y * 0.5f, 26f);
                x.Put(Vx.F(88), x.Size.Y * 0.5f, name, Vx.Face.Semi, 21f, null, x.Size.X - Vx.F(96));
            });
            t.OnPress = t.OnFocus = () => Topic(at);
            _topics.Add(t);
            col.AddChild(t);
        }
        float text = Mathf.Min(TextW, Wide - TopicW - EntryW), left = Mid(TopicW + EntryW + text);
        Area(Vx.Scroll(col), left, Top, null, Bottom, w: TopicW, fill: Vx.Side);

        // ---- the things in it
        _table = new VxTable(50f)
        {
            Columns = new VxTable.Column[] { new("", 0f) }, Cell = PaintCell, Empty = Localization.Tr("Nothing matches"),
            OnSelect = Show,
        };
        First = _table;
        Area(_table, left + TopicW, Top, null, Bottom, w: EntryW);

        // ---- the picked one
        _icon = Vx.Picture(null, 58f, 58f);
        _name = Vx.Data("", Vx.Face.Display, 33f).Clip();
        _where = Vx.Data("", Vx.Face.Semi, 20f, Vx.Muted);
        _text = new RichTextLabel { BbcodeEnabled = true, SizeFlagsVertical = SizeFlags.ExpandFill, SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        _text.AddThemeFontOverride("normal_font", Vx.Get(Vx.Face.Body));
        _text.AddThemeFontOverride("bold_font", Vx.Get(Vx.Face.BodyBold));
        _text.AddThemeFontSizeOverride("normal_font_size", Vx.Fs(20f));
        _text.AddThemeFontSizeOverride("bold_font_size", Vx.Fs(20f));
        _text.AddThemeColorOverride("default_color", Vx.ChipText);
        _text.AddThemeConstantOverride("line_separation", Vx.P(7f));
        VBoxContainer title = Vx.Col(4f, _name, _where);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        title.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        Area(Vx.Pad(Vx.Col(22f, Vx.Row(18f, _icon, title), Vx.Rule(), _text), 40f, 32f, 34f, 24f), left + TopicW + EntryW, Top, null, Bottom,
            w: text, fill: new Color(Vx.Solid, 0.94f));
        Fill();
    }

    private static IReadOnlyList<GuideEntry> Entries(int topic)
    {
        string name = Topics[topic].Name;
        return Read.TryGetValue(name, out IReadOnlyList<GuideEntry>? had) ? had : Read[name] = DialogMediaGuide.Source(name, null);
    }

    private void Topic(int i)
    {
        if (i == _topic && _search.Length == 0) return;
        _topic = i;
        if (_search.Length > 0) { _search = ""; Host.RefreshBar(); }
        Fill();
    }

    /// <summary>White while the topics have the keyboard or the mouse is in use, a quiet mark once the list has it.</summary>
    private void MarkTopic()
    {
        bool away = Vx.KeyNav && _table is not null && _table.HasFocus();
        for (int i = 0; i < _topics.Count; i++)
        {
            bool on = i == _topic && _search.Length == 0;
            _topics[i].Selected = on && !away;
            _topics[i].Marked = on && away;
        }
    }

    public override void Tick(double delta) => MarkTopic();

    private void Fill()
    {
        MarkTopic();
        _list = _search.Length == 0
            ? Entries(_topic).Select(e => (_topic, e)).ToList()
            : Enumerable.Range(0, Topics.Length).SelectMany(t => Entries(t).Where(e => e.Name.Contains(_search, StringComparison.OrdinalIgnoreCase)).Select(e => (t, e))).ToList();
        _table.Count = _list.Count;
        _table.Selected = -1;
        if (_list.Count == 0) { (_name.Text, _where.Text, _text.Text, _icon.Visible) = ("", "", "", false); return; }
        int at = _search.Length == 0 && _last.TryGetValue(_topic, out string? id) ? _list.FindIndex(x => x.Entry.Id == id) : 0;
        _table.Select(Math.Max(0, at));
    }

    private void Show(int i)
    {
        (int topic, GuideEntry e) = _list[i];
        _last[topic] = e.Id;
        _name.Text = e.Name;
        _where.Text = Localization.Tr(Topics[topic].Name);
        _icon.Texture = e.Icon;
        _icon.Visible = e.Icon is not null;
        _text.Text = Format(e.Describe());
        _text.ScrollToLine(0);
    }

    /// <summary>The guide's text for a RichTextLabel: its color codes, and its "* " lines as a list.</summary>
    public static string Format(string text)
    {
        var sb = new StringBuilder();
        bool list = false;
        foreach (string raw in text.Replace("^3", $"^x{Digit(Vx.Amber.R)}{Digit(Vx.Amber.G)}{Digit(Vx.Amber.B)}").Split('\n'))
        {
            bool point = raw.StartsWith("* ", StringComparison.Ordinal);
            if (point != list) sb.Append(point ? "[ul]" : "[/ul]");
            else if (sb.Length > 0) sb.Append('\n');
            list = point;
            sb.Append(MenuColorCodes.ToBBCode(point ? raw[2..] : raw));
        }
        if (list) sb.Append("[/ul]");
        return sb.ToString();
        static char Digit(float c) => "0123456789ABCDEF"[Mathf.Clamp((int)(c * 15f + 0.5f), 0, 15)];
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r, bool sel)
    {
        if (row >= _list.Count) return;
        (int topic, GuideEntry e) = _list[row];
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(24), w = r.End.X - x - Vx.F(14);
        if (_list.Any(l => l.Entry.Icon is not null))
        {
            if (e.Icon is { } icon)
            {
                Vector2 s = icon.GetSize() * (Vx.F(32) / Mathf.Max(icon.GetWidth(), icon.GetHeight()));
                t.DrawTextureRect(icon, new Rect2((new Vector2(x + Vx.F(16), cy) - s * 0.5f).Round(), s), false);
            }
            x += Vx.F(46);
            w -= Vx.F(46);
        }
        if (_search.Length > 0)
        {
            string at = Localization.Tr(Topics[topic].Name);
            Vx.Text(t, x, cy, at, Vx.Face.Medium, 18f, sel ? Vx.MutedInk : Vx.Muted, w, 1);
            w -= Vx.Width(at, Vx.Face.Medium, 18f) + Vx.F(12);
        }
        Vx.Text(t, x, cy, e.Name, Vx.Face.Semi, 21f, sel ? Vx.Ink : Vx.Frost, w);
    }

    public override Control BarTools() => VxControl.Search(_search, "Search the guide", 300f, s => { _search = s; Fill(); });

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Up", "Previous"), ("Down", "Next"), ("Left", "Topics"), ("Esc", "Home") };
}
