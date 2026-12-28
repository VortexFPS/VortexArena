using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Server;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The campaign: every level as a tile, the picked one's briefing below, and one button to start it. Levels open one
/// after the other, and the progress is the same number the classic menu and the server read and write.
/// </summary>
public sealed partial class CampaignPage : VxPage
{
    private const int Columns = 6;
    private const float AreaW = 1480f, Gap = 12f, CaptionH = 38f;
    private static readonly float[] Skills = { -2f, 0f, 2f };

    public override string Shot => "single";
    public override bool ShowsFirst => true;

    private string _id = "", _title = "", _seen = "";
    private List<CampaignLevel> _levels = new();
    private int _next, _at = -1;                    // the first level not won yet, and the one picked
    private readonly List<VxItem> _tiles = new();
    private ScrollContainer _scroll = null!;
    private Label _name = null!, _briefing = null!, _won = null!;
    private Control _facts = null!;
    private VxSegment _skill = null!;
    private VxButton _go = null!;
    private double _since;

    protected override void Build()
    {
        Load();
        _tiles.Clear();
        float w = Mathf.Min(AreaW, Wide), inner = w - 96f, tile = (inner - (Columns - 1) * Gap) / Columns;
        if (_levels.Count == 0)
        {
            Area(Vx.Pad(Vx.Col(12f,
                Vx.T("No campaign installed", Vx.Face.Display, 27f),
                Vx.T("The campaign comes with the map files, and they are not here yet.", Vx.Face.Body, 19f, Vx.ChipText, wrap: true)), 48f, 36f, 48f, 0f), Mid(w), Top, null, Bottom, w: w);
            return;
        }

        var grid = new GridContainer { Columns = Columns, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(Gap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(Gap));
        for (int i = 0; i < _levels.Count; i++)
        {
            int at = i;
            var t = new VxItem(tile, Mathf.Round(tile * 0.56f) + CaptionH, x => PaintTile(x, at)) { Selected = at == _at };
            t.OnPress = t.OnFocus = () => Pick(at);
            t.OnDouble = Start;
            _tiles.Add(t);
            grid.AddChild(t);
        }
        _scroll = Vx.Scroll(grid);

        // ---- what the picked level is
        _name = Vx.Data("", Vx.Face.Display, 35f).Clip();
        _facts = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(30)), MouseFilter = MouseFilterEnum.Ignore };
        _facts.Draw += PaintFacts;
        _briefing = Vx.Data("", Vx.Face.Body, 19f, Vx.ChipText, wrap: true);
        _briefing.CustomMinimumSize = new Vector2(0f, Vx.F(104));
        _briefing.VerticalAlignment = VerticalAlignment.Top;
        _briefing.MaxLinesVisible = 4;
        VBoxContainer about = Vx.Col(10f, _name, _facts, _briefing);
        about.SizeFlagsHorizontal = SizeFlags.ExpandFill;

        _skill = new VxSegment(new[] { "Easy", "Medium", "Hard" }, SkillAt(), SetSkill, stretch: true);
        _go = new VxButton("Start level", VxButton.Kind.Primary, 1, Start, 340f);
        VBoxContainer act = Vx.Col(14f, _skill, _go);
        if (VortexMenu.InMatch) act.AddChild(new VxButton("Leave match", VxButton.Kind.Plain, 2, () => MenuCommand.Run("disconnect")) { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        act.SizeFlagsVertical = SizeFlags.ShrinkBegin;

        VBoxContainer col = Vx.Col(0f, _scroll, Vx.Gap(h: 20f), Vx.Rule(), Vx.Gap(h: 20f), Vx.Row(48f, about, act), Vx.Gap(h: 14f));
        _scroll.SizeFlagsVertical = SizeFlags.ExpandFill;
        Area(Vx.Pad(col, 48f, 24f, 48f, 0f), Mid(w), Top, null, Bottom, w: w);
        Pick(_at < 0 ? Mathf.Min(_next, _levels.Count - 1) : _at);
    }

    // -------------------------------------------------------------------------------------------------- data

    private static string Id()
    {
        string id = MenuState.Cvars.GetString("g_campaign_name");
        return id.Length > 0 ? id : CampaignCatalog.DefaultName;
    }

    private static string State() => $"{Id()}|{MenuState.Cvars.GetFloat($"g_campaign{Id()}_index")}|{MenuState.Cvars.GetFloat("g_campaign_skill")}|{VortexMenu.InMatch}";

    private void Load()
    {
        string id = Id();
        if (id != _id || _levels.Count == 0)
        {
            _id = id;
            _at = -1;
            string file = CampaignCatalog.FileName(id);
            _levels = MenuState.Vfs is { } vfs && vfs.Exists(file) ? CampaignCatalog.Parse(vfs.ReadText(file), out _title) : new();
        }
        int next = Math.Clamp((int)MenuState.Cvars.GetFloat($"g_campaign{id}_index"), 0, _levels.Count);
        if (next != _next) _at = -1;               // a level was won: carry on from the new one
        _next = next;
        _seen = State();
    }

    private static int SkillAt()
    {
        float s = MenuState.Cvars.GetFloat("g_campaign_skill");
        return s < -1f ? 0 : s > 1f ? 2 : 1;
    }

    private void SetSkill(int i)
    {
        VxServers.Save("g_campaign_skill", ((int)Skills[i]).ToString());
        _seen = State();
        _facts.QueueRedraw();
    }

    private bool Locked(int i) => i > _next;

    private string MapName(int i) => VxServers.MapTitle(_levels[i].MapName);

    /// <summary>The bracketed word some levels open their title with: "[FINAL] Deathmatch: Glow Plant".</summary>
    private static string Tag(CampaignLevel l)
    {
        int end = l.ShortDesc.StartsWith('[') ? l.ShortDesc.IndexOf(']') : -1;
        if (end < 2) return "";
        string s = l.ShortDesc[1..end].Trim();
        return s.Length < 2 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
    }

    private void Pick(int i)
    {
        if (i < 0 || i >= _levels.Count) return;
        _at = i;
        for (int k = 0; k < _tiles.Count; k++) _tiles[k].Selected = k == i;
        First = _tiles[i];
        CampaignLevel l = _levels[i];
        _name.Text = $"{i + 1}. {MapName(i)}";
        _briefing.Text = Locked(i) ? string.Format(Localization.Tr("Win level {0} first."), i)
            : Localization.TrOurs(l.LongDesc).Replace("\\n", "\n").Replace("\n\n", "\n").Trim();
        _go.Disabled = Locked(i);
        _go.QueueRedraw();
        _facts.QueueRedraw();
        Callable.From(() => { if (IsInstanceValid(this) && _at >= 0 && _at < _tiles.Count && _tiles[_at].IsInsideTree()) _scroll.EnsureControlVisible(_tiles[_at]); }).CallDeferred();
    }

    private void Start()
    {
        if (_at < 0 || _at >= _levels.Count || Locked(_at)) return;
        CampaignLevel l = _levels[_at];
        // The match reads the level's own rules from the campaign file; these are what the loading needs to know.
        CreateGameScreen.RaiseStartGame(new MatchConfig
        {
            Gametype = l.Gametype, Map = l.MapName, BotCount = l.Bots, BotSkill = l.BotSkill,
            TimeLimit = 0, FragLimit = 0, CampaignId = _id, CampaignIndex = l.Index,
        });
    }

    public override void Enter() { if (State() != _seen) Rebuild(); }

    public override void Tick(double delta)
    {
        if ((_since += delta) < 0.4) return;
        _since = 0.0;
        if (State() == _seen) return;
        Rebuild();
        Host.RefreshBar();
    }

    public override void PictureLoaded() { foreach (VxItem t in _tiles) t.QueueRedraw(); }

    // ---------------------------------------------------------------------------------------------- painting

    private void PaintTile(VxItem x, int i)
    {
        bool locked = Locked(i);
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap, cy = top + cap * 0.5f;
        x.Cover(Vx.MapThumb(_levels[i].MapName), new Rect2(0f, 0f, x.Size.X, top),
            locked ? new Color(0.3f, 0.32f, 0.35f) : x.Hot || x.Selected ? Colors.White : new Color(0.86f, 0.86f, 0.86f));
        var strip = new Rect2(0f, top, x.Size.X, cap);
        if (x.Selected)
        {
            x.PickedBack(strip);
            Vx.Outline(x, new Rect2(0f, 0f, x.Size.X, top), Vx.Blue, Vx.L(2));
        }
        else
        {
            Vx.Cut(x.GetCanvasItem(), strip, x.Hot ? new Color("2b333e") : new Color("1b212a"), Vx.F(11));
        }
        Color ink = locked && !x.Selected ? Vx.A(Vx.Muted, 0.75f) : x.Text;
        x.Icon(Vx.ModeIcon(_levels[i].Gametype), Vx.F(9), cy, 22f, ink);
        x.Put(Vx.F(39), cy, $"{i + 1}. {MapName(i)}", Vx.Face.Semi, 18f, ink, x.Size.X - Vx.F(52));
        if (i >= _next) return;
        float s = Vx.F(26);
        var box = new Rect2(x.Size.X - s, 0f, s, s);
        x.DrawRect(box, Vx.Green);
        x.DrawPolyline(new[] { box.Position + new Vector2(0.26f, 0.52f) * s, box.Position + new Vector2(0.43f, 0.69f) * s, box.Position + new Vector2(0.75f, 0.32f) * s }, Vx.Ink, Vx.L(3f), true);
    }

    private void PaintFacts()
    {
        if (_at < 0 || _at >= _levels.Count) return;
        CampaignLevel l = _levels[_at];
        float cy = _facts.Size.Y * 0.5f, x = 0f;
        if (Vx.ModeIcon(l.Gametype) is { } icon)
        {
            float s = Vx.F(26);
            _facts.DrawTextureRect(icon, new Rect2(0f, Mathf.Round(cy - s * 0.5f), s, s), false, Vx.Frost);
            x = Vx.F(36);
        }
        x += Vx.Text(_facts, x, cy, VxServers.ModeName(l.Gametype), Vx.Face.Bold, 21f, Vx.Frost) + Vx.F(16);
        if (Tag(l) is { Length: > 0 } tag) x += VxPaint.Chip(_facts, x, cy, tag, VxPaint.Tone.Amber) + Vx.F(16);
        var said = new List<string> { l.Bots == 1 ? Localization.Tr("1 bot") : $"{l.Bots} {Localization.Tr("bots")}" };
        int skill = Mathf.Clamp((int)(MenuState.Cvars.GetFloat("g_campaign_skill") + l.BotSkill), 0, CreateGameScreen.BotSkillNames.Length - 1);
        said.Add($"{Localization.Tr("Skill")} {skill}, {Localization.Tr(CreateGameScreen.BotSkillNames[skill])}");
        string limit = l.FragLimit.Split('+')[0].Trim();
        if (Number(limit) is { } score) said.Add($"{Localization.Tr("First to")} {score}");
        if (Number(l.TimeLimit) is { } minutes) said.Add($"{minutes} {Localization.Tr("minutes")}");
        foreach (string s in said) x += Vx.Text(_facts, x, cy, s, Vx.Face.Semi, 20f, Vx.Muted) + Vx.F(24);
    }

    private static int? Number(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && f > 0f ? (int)f : null;

    // -------------------------------------------------------------------------------------------------- bars

    public override Control BarTools()
    {
        _won = Vx.Data(_levels.Count == 0 ? "" : string.Format(Localization.Tr("{0} of {1} levels won"), _next, _levels.Count), Vx.Face.Semi, 20f, Vx.Muted);
        List<string> ids = SingleplayerScreen.CampaignIds();
        if (ids.Count < 2) return _won;
        // More than one campaign is installed: which one this is, and the way to another.
        var names = new List<string>();
        foreach (string id in ids)
        {
            string title = id;
            if (MenuState.Vfs is { } vfs) { CampaignCatalog.Parse(vfs.ReadText(CampaignCatalog.FileName(id)), out string t); if (t.Trim().Length > 0) title = t.Trim(); }
            names.Add(title);
        }
        VxButton? pick = null;
        pick = new VxButton(_title.Trim().Length > 0 ? Localization.TrOurs(_title.Trim()) : _id, VxButton.Kind.Plain, 3, () => Host.Pick(pick!, names, ids.IndexOf(_id), i =>
        {
            VxServers.Save("g_campaign_name", ids[i]);
            Rebuild();
            Host.RefreshBar();
        }), translate: false);
        return Vx.Row(20f, _won, pick);
    }

    protected override bool Shortcut(Key key)
    {
        if (key != Key.D || _levels.Count == 0) return false;
        int i = (SkillAt() + 1) % Skills.Length;
        SetSkill(i);
        _skill.Show(i);
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Start"), ("D", "Difficulty"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", "Home") };
    public override string Status() => Localization.Tr("Progress is saved on this computer");
}
