using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Game.Hud;
using S = VortexArena.Game.Menu.Vortex.VxSetting;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The settings categories and sections sit beside the options. The panel on the right explains what the
/// current one means. Everything takes effect as it is changed, except the shape of the window (which asks to be kept)
/// and what is built into a map.
/// </summary>
public sealed partial class SettingsPage : VxPage
{
    private const float CategoryW = 264f, RailW = 276f, Space = 20f;

    public static (string, Func<VxPage>)[] Tabs() => Pages.Select((p, i) => (p.Title, (Func<VxPage>)(() => new SettingsPage(i)))).ToArray();

    private int _at;
    private readonly List<VxItem> _categories = new();
    private readonly Dictionary<int, string> _lastLabels = new();
    private LineEdit _search = null!;
    private ScrollContainer _categoryScroll = null!;
    private readonly List<VxSettingRow> _rows = new();
    private VxSettingRow? _cur;
    private string _curLabel = "", _find = "";
    private VBoxContainer _list = null!, _help = null!, _apply = null!;
    private VBoxContainer _rail = null!;
    private ScrollContainer _scroll = null!;
    private readonly List<(Control Head, VxItem Jump, VxSettingRow? First)> _parts = new();
    private Label? _value;
    private string _seen = "", _pending = "";
    private double _since;
    private int _tickCvarVer = int.MinValue;
    private int _tickBindTableVer = int.MinValue;
    private int _tickBindVer = int.MinValue;
    private int _tickLangVer = int.MinValue;
    private DisplayServer.WindowMode _tickWinMode = (DisplayServer.WindowMode)(-1);
    private Vector2I _tickWinSize = new(-1, -1);
    private int? _tickWantedMode;
    private Vector2I? _tickWantedSize;

    public SettingsPage(int at) => _at = at;
    public override string Shot => "settings";

    /// <summary>Show another category. One page serves them all: once it is built only the options and the section list
    /// change, and the category rail, its scroll position and the frame around them stay exactly as they are.</summary>
    public void SwitchTo(int category)
    {
        if (category == _at || category < 0 || category >= Pages.Length) return;
        _lastLabels[_at] = _curLabel;
        bool live = !Stale && _categories.Count == Pages.Length;
        if (live) _categories[_at].Selected = false;
        _at = category;
        _curLabel = _lastLabels.GetValueOrDefault(category, "");
        if (!live) return;                  // built for this category when it is shown
        Settle();
        _search.Clear();
        Fill();
        _seen = State();
        ShowPending();
        _categoryScroll.EnsureControlVisible(_categories[_at]);
    }

    // ------------------------------------------------------------------------------------------------ layout

    protected override void Build()
    {
        _list = Vx.Col(0f);
        float total = Mathf.Min(2220f, Wide - 80f), left = Mid(total);
        float help = Mathf.Min(452f, total * 0.21f), list = total - CategoryW - RailW - help - Space;
        _categories.Clear();
        var categories = Vx.Col(4f);
        _search = VxControl.Search(_find, "Find a setting", 0f, t => { _find = t; Fill(); });
        _search.ClearButtonEnabled = true;
        categories.AddChild(Vx.Pad(_search, 16f, 20f, 16f, 18f));
        for (int i = 0; i < Pages.Length; i++)
        {
            int category = i;
            string name = Localization.Tr(Pages[i].Title);
            string number = (i + 1).ToString("00");
            var button = new VxItem(0f, 62f, x =>
            {
                if (x.Selected) Vx.PaintSelection(x, x.Box);
                else if (x.Hot) x.DrawRect(x.Box, Vx.Light(0.1f));
                float cy = x.Size.Y * 0.5f;
                Color ink = x.Selected ? Vx.SelectionText : x.Hot ? Vx.Frost : Vx.ChipText;
                x.Put(Vx.F(20), cy, number, Vx.Face.Semi, 18f, x.Selected ? ink : Vx.Blue);
                x.Put(Vx.F(60), cy, name, Vx.Face.Display, 21f, ink, x.Size.X - Vx.F(74));
            }, () =>
            {
                if (category == _at) { _search.Clear(); _find = _curLabel = ""; Fill(); }
                else Host.Go("settings/" + Pages[category].Title);
            });
            _categories.Add(button);
            categories.AddChild(button);
        }
        Area(_categoryScroll = Vx.Scroll(categories), left, SingleTop, null, Bottom, w: CategoryW, fill: Vx.Solid);
        left += CategoryW;
        Area(Vx.Scroll(_rail = Vx.Col(0f)), left, SingleTop, null, Bottom, w: RailW);
        left += RailW;
        Area(_scroll = Vx.Scroll(_list), left, SingleTop, null, Bottom, w: list, fill: Vx.Side);
        VBoxContainer right = Vx.Col(18f, _apply = Vx.Col(0f), _help = Vx.Col(0f));
        AddChild(Vx.Scroll(right).At(left + list + Space, SingleTop, null, Bottom, w: help));
        _apply.Visible = false;
        _seen = _pending = "";
        Fill();
        ShowPending();
    }

    private void Fill()
    {
        foreach (Node n in _list.GetChildren()) { _list.RemoveChild(n); n.QueueFree(); }
        _rows.Clear();
        _parts.Clear();
        foreach (Node n in _rail.GetChildren()) { _rail.RemoveChild(n); n.QueueFree(); }
        _categories[_at].Selected = _find.Length == 0;
        _scroll.ScrollVertical = 0;
        if (_find.Length > 0) _curLabel = "";
        _rail.AddChild(Vx.Pad(Vx.T(_find.Length > 0 ? "Results" : Pages[_at].Title, Vx.Face.Display, 23f, Vx.Cyan), 28f, 25f, 12f, 22f));
        _cur = null;
        if (_find.Length == 0)
        {
            foreach (S s in Pages[_at].Fill(this)) Add(s, s.Label);
        }
        else
        {
            foreach ((string title, Func<SettingsPage, List<S>> fill) in Pages)
            {
                string group = "", shown = "";
                foreach (S s in fill(this))
                {
                    if (s.Type == S.Kind.Group) { group = s.Label; continue; }
                    string name = s.Label.Length > 0 ? s.Label : s.Bind?.Descr ?? "";
                    if (!Has(name) && !Has(s.Help) && !Has(group)) continue;
                    string head = group.Length > 0 && group != title ? $"{Localization.Tr(title)}: {Localization.Tr(group)}" : Localization.Tr(title);
                    if (head != shown) Add(S.Group(shown = head), head);
                    Add(s, s.Label);
                }
            }
            if (_rows.Count == 0) _list.AddChild(Vx.Pad(Vx.T("Nothing here goes by that name.", Vx.Face.Body, 19f, Vx.Muted), 48f, 32f, 28f, 0f));
        }
        _list.AddChild(Vx.Gap(h: 24f));
        if (_rows.Any(r => r.It.CanReset && r.It.Type != S.Kind.Key))
        {
            _rail.AddChild(Vx.Gap(h: 20f));
            _rail.AddChild(Vx.Pad(new VxButton("Reset this page", VxButton.Kind.Plain, 3, ResetPage) { SizeFlagsHorizontal = SizeFlags.ShrinkBegin }, 28f, 0f, 20f, 24f));
        }
        VxSettingRow? start = _rows.Find(r => _curLabel.Length > 0 && r.It.Label == _curLabel) ?? _rows.FirstOrDefault();
        First = start;
        if (start is not null) Current(start); else ShowHelp();
    }

    private bool Has(string text) => text.Length > 0 && (text.Contains(_find, StringComparison.CurrentCultureIgnoreCase) || Localization.Tr(text).Contains(_find, StringComparison.CurrentCultureIgnoreCase));

    private void Add(S s, string label)
    {
        if (s.Type == S.Kind.Group)
        {
            Control head = Vx.Pad(Vx.T(label, Vx.Face.Display, 22f, Vx.Cyan).Clip(), 36f, _list.GetChildCount() == 0 ? 24f : 38f, 28f, 12f);
            _list.AddChild(head);
            _list.AddChild(Vx.Rule());
            string name = Localization.Tr(label);
            int part = _parts.Count;
            var jump = new VxItem(0f, 52f, x =>
            {
                if (x.Selected) { x.DrawRect(x.Box, Vx.Light(0.10f)); x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue); }
                else if (x.Hot) x.DrawRect(x.Box, Vx.Light(0.07f));
                x.Put(Vx.F(28), x.Size.Y * 0.5f, name, Vx.Face.Semi, 20f, x.Selected || x.Hot ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(40));
            }, () => Jump(part));
            _parts.Add((head, jump, null));
            _rail.AddChild(jump);
            return;
        }
        if (_list.GetChildCount() == 0) _list.AddChild(Vx.Gap(h: 24f));
        var row = new VxSettingRow(Host, s, Current, Changed, left: 36f);
        if (_parts.Count > 0 && _parts[^1].First is null) _parts[^1] = _parts[^1] with { First = row };
        _rows.Add(row);
        _list.AddChild(row);
    }

    /// <summary>Bring a section to the top of the list, and make its first line the current one.</summary>
    private void Jump(int part)
    {
        (Control head, _, VxSettingRow? first) = _parts[part];
        _scroll.ScrollVertical = (int)head.Position.Y;
        if (first is null) return;
        _scroll.FollowFocus = false;
        if (Vx.KeyNav) first.GrabFocus(); else Current(first);
        _scroll.FollowFocus = true;
    }

    private void ResetPage() => Host.Ask("Reset this page?", "Every setting in this list goes back to how it came. The other pages stay as they are.",
        ("Reset", () => { foreach (VxSettingRow r in _rows) if (r.It.Type != S.Kind.Key && r.It.CanReset) r.It.Reset(); Changed(); ShowHelp(); }), ("Keep mine", () => { }));

    // ------------------------------------------------------------------------------------------ the current row

    private void Current(VxSettingRow row)
    {
        if (ReferenceEquals(_cur, row)) return;
        if (_cur is not null && IsInstanceValid(_cur)) _cur.Selected = false;
        _cur = row;
        _curLabel = row.It.Label;
        row.Selected = true;
        First = row;
        int at = _rows.IndexOf(row), part = _parts.FindLastIndex(p => p.First is not null && _rows.IndexOf(p.First) <= at);
        for (int i = 0; i < _parts.Count; i++) _parts[i].Jump.Selected = i == part;
        ShowHelp();
        Host.RefreshHints();
    }

    private void Changed()
    {
        foreach (VxSettingRow r in _rows) r.Refresh();
        if (_value is not null && _cur is not null) _value.Text = _cur.It.DefaultText;
        _seen = State();
        ShowPending();
    }

    private void ShowHelp()
    {
        foreach (Node n in _help.GetChildren()) { _help.RemoveChild(n); n.QueueFree(); }
        _value = null;
        if (_cur?.It is not { } it) return;
        var p = new VxPanel(it.Label.Length > 0 ? it.Label : "Key", gap: 12f, fill: Vx.Solid);
        if (it.Help.Length > 0) p.Body.AddChild(Vx.T(it.Help, Vx.Face.Body, 19f, Vx.ChipText, wrap: true));
        if (it.TakesHelp is { Length: > 0 } when) p.Body.AddChild(Vx.T(when, Vx.Face.Body, 19f, Vx.Blue, wrap: true));
        if (it.Sample?.Invoke() is { } sample)
        {
            sample.MouseFilter = MouseFilterEnum.Ignore;
            sample.FocusMode = FocusModeEnum.None;
            p.Body.AddChild(Vx.Pad(sample, 0f, 8f, 0f, 0f));
        }
        if (it.DefaultText.Length > 0) p.Body.AddChild(Vx.Pad(_value = Vx.Data(it.DefaultText, Vx.Face.Semi, 19f, Vx.Muted), 0f, 6f, 0f, 0f));
        _help.AddChild(p);
    }

    /// <summary>Everything the rows show, so a change made elsewhere (the console, a dialog) is seen.</summary>
    private string State() => string.Join('\n', _rows.Select(r => r.It.Type == S.Kind.Key || r.It.Type == S.Kind.Do && r.It.Get is null ? "" : r.It.Value));

    public override void Tick(double delta)
    {
        Confirming(delta);
        if ((_since += delta) < 0.25) return;
        _since = 0;
        int cv = MenuState.Cvars.ChangeVersion;
        int btv = VortexArena.Engine.Console.BindTable.Version;
        int bv = VortexArena.Engine.Console.BindHints.Version;
        int lv = Localization.Version;
        DisplayServer.WindowMode wm = DisplayServer.WindowGetMode();
        Vector2I ws = DisplayServer.WindowGetSize();
        if (cv != 0 && cv == _tickCvarVer && btv == _tickBindTableVer && bv == _tickBindVer && lv == _tickLangVer
            && wm == _tickWinMode && ws == _tickWinSize && s_mode == _tickWantedMode && s_size == _tickWantedSize
            && _pending.Length == 0)
            return;
        _tickCvarVer = cv;
        _tickBindTableVer = btv;
        _tickBindVer = bv;
        _tickLangVer = lv;
        _tickWinMode = wm;
        _tickWinSize = ws;
        _tickWantedMode = s_mode;
        _tickWantedSize = s_size;
        string now = State();
        if (now != _seen) { _seen = now; foreach (VxSettingRow r in _rows) r.Refresh(); }
        ShowPending();
    }

    public override void Enter()
    {
        foreach (VxSettingRow r in _rows) r.Refresh();
    }

    public override void Leave()
    {
        Stale = true;                       // the search is gone, and a key may have been set in a dialog
        Settle();
    }

    /// <summary>Leaving a category: the search and a window shape nobody applied are dropped, the rest is saved.</summary>
    private void Settle()
    {
        _find = "";
        s_mode = null;
        s_size = null;
        MenuState.SaveUserConfig();
    }

    protected override bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.D when _cur is not null: _cur.Reset(); return true;
            case Key.A when _pending.Length > 0: Apply(); return true;
            default: return false;
        }
    }

    public override bool Back()
    {
        if (_find.Length == 0) return false;
        _find = "";
        Host.Rebuild();
        return true;
    }

    public override bool ShowsFirst => true;

    public override IReadOnlyList<(string Key, string Text)> Hints()
    {
        var l = new List<(string, string)>();
        switch (_cur?.It.Type)
        {
            case S.Kind.Do: l.Add(("Enter", "Open")); break;
            case S.Kind.Key: l.Add(("Enter", "Set a key")); l.Add(("D", "Clear")); break;
            case S.Kind.Slide: l.Add(("Left", "Less")); l.Add(("Right", "More")); break;
            default: l.Add(("Left", "Previous")); l.Add(("Right", "Next")); break;
        }
        if (_cur?.It is { Type: not S.Kind.Key, CanReset: true }) l.Add(("D", "Reset to default"));
        l.Add(("PgUp", "Previous page"));
        l.Add(("PgDn", "Next page"));
        l.Add(("Esc", _find.Length > 0 ? "Clear the search" : "Home"));
        return l;
    }
    public override string Status() => Localization.Tr("Changes save as you make them");

    // ------------------------------------------------------------------------------------------- the window

    // What is chosen but not applied. Shared by the pages, so a search on another tab sees the same.
    private static int? s_mode;
    private static Vector2I? s_size;

    private static int LiveMode => (int)S.Num("vid_fullscreen") switch { <= 0 => S.Num("vid_borderless") != 0f ? 1 : 0, 1 => 2, _ => 3 };
    private static Vector2I LiveSize => new((int)S.Num("vid_width"), (int)S.Num("vid_height"));
    private static int WantedMode => s_mode ?? LiveMode;
    private static Vector2I WantedSize => s_size ?? LiveSize;

    private static bool WindowWaits => WantedMode != LiveMode || WantedMode < 2 && WantedSize != LiveSize;
    private static bool MapWaits => VortexMenu.InMatch && ClientSettings.MapBuildApplyCvars.Any(AppliedState.IsPending);

    private static List<(string, string)> Sizes()
    {
        Vector2I desk = DisplayServer.ScreenGetSize(DisplayServer.WindowGetCurrentScreen());
        var all = new List<Vector2I>
        {
            new(1024, 768), new(1280, 720), new(1280, 800), new(1280, 1024), new(1366, 768), new(1440, 900), new(1600, 900), new(1680, 1050), new(1920, 1080),
            new(1920, 1200), new(2560, 1080), new(2560, 1440), new(2560, 1600), new(3440, 1440), new(3840, 1600), new(3840, 2160), new(5120, 1440), new(5120, 2880),
        };
        if (desk.X > 0) { all.RemoveAll(s => s.X > desk.X || s.Y > desk.Y); all.Add(desk); }
        if (LiveSize.X > 0) all.Add(LiveSize);
        return all.Distinct().OrderBy(s => s.X).ThenBy(s => s.Y).Select(s => ($"{s.X} x {s.Y}", $"{s.X} {s.Y}")).ToList();
    }

    /// <summary>The box at the top right: what has been chosen and is not in use yet.</summary>
    private void ShowPending()
    {
        string now = WindowWaits ? "window" : MapWaits ? "map" : "";
        if (now == _pending) return;
        _pending = now;
        foreach (Node n in _apply.GetChildren()) { _apply.RemoveChild(n); n.QueueFree(); }
        _apply.Visible = now.Length > 0;
        if (now.Length == 0) return;
        var p = new VxPanel(now == "window" ? "Window not changed yet" : "Waiting for the next map", gap: 16f, fill: Vx.Solid);
        p.Body.AddChild(Vx.T(now == "window" ? "The window changes when you apply it. You are asked to keep it, and it goes back by itself if you do not."
            : "Textures and curved surfaces are made when a map loads. Loading it again now keeps the match going.", Vx.Face.Body, 19f, Vx.ChipText, wrap: true));
        p.Body.AddChild(Vx.Row(12f, new VxButton(now == "window" ? "Apply" : "Load again now", VxButton.Kind.Primary, 2, Apply), new VxButton("Undo", VxButton.Kind.Plain, 2, Undo).With(b => b.Visible = now == "window")));
        _apply.AddChild(p);
    }

    private void Undo() { s_mode = null; s_size = null; Changed(); }

    private void Apply()
    {
        if (_pending == "map") { MenuCommand.Run("r_restart"); AppliedState.Record(ClientSettings.MapBuildApplyCvars); ShowPending(); return; }
        (int, Vector2I) before = (LiveMode, LiveSize);
        SetWindow(WantedMode, WantedSize);
        (s_mode, s_size) = (null, null);
        (s_before, s_left, s_answered) = (before, 15.6, false);
        Changed();
    }

    private static void SetWindow(int mode, Vector2I size)
    {
        VxServers.Save("vid_fullscreen", mode switch { 2 => "1", 3 => "2", _ => "0" });
        if (mode < 2)
        {
            VxServers.Save("vid_borderless", mode == 1 ? "1" : "0");
            VxServers.Save("vid_width", size.X.ToString());
            VxServers.Save("vid_height", size.Y.ToString());
        }
        MenuCommand.Run("menu_cmd update_conwidths_before_vid_restart; vid_restart; menu_cmd sync");
        if (mode >= 2) return;
        Rect2I screen = DisplayServer.ScreenGetUsableRect(DisplayServer.WindowGetCurrentScreen());
        if (screen.Size.X > 0) DisplayServer.WindowSetPosition(screen.Position + ((screen.Size - size) / 2).Max(Vector2I.Zero));
    }

    // The question whether to keep the new window. Changing size lays the menu out again, which closes what is over it,
    // so the question is kept here and put back until it is answered or runs out.
    private static (int Mode, Vector2I Size)? s_before;
    private static double s_left;
    private static bool s_answered;
    private VxPanel? _keep;
    private Label? _keepText;
    private Vector2 _keepWindow;

    private void Confirming(double delta)
    {
        if (s_before is not { } before) return;
        s_left -= delta;
        if (s_answered) { s_before = null; _keep = null; return; }
        bool shown = _keep is not null && IsInstanceValid(_keep) && !_keep.IsQueuedForDeletion() && _keep.IsInsideTree();
        // Escape, or a click away, closes the question without an answer: that is a no.
        bool refused = _keep is not null && !shown && _keepWindow == Host.Window;
        if (s_left <= 0 || refused)
        {
            s_before = null;
            _keep = null;
            if (shown) Host.CloseOverlay();
            SetWindow(before.Mode, before.Size);
            Changed();
            return;
        }
        if (!shown && s_left < 15.0) AskToKeep();
        string text = $"{Localization.Tr("It goes back by itself in")} {Math.Ceiling(s_left):0} s.";
        if (_keepText is not null && IsInstanceValid(_keepText) && _keepText.Text != text) _keepText.Text = text;
    }

    private void AskToKeep()
    {
        _keep = new VxPanel(gap: 18f, fill: Vx.Solid);
        _keep.Body.AddChild(Vx.T("Keep this window?", Vx.Face.Display, 27f));
        _keep.Body.AddChild(_keepText = Vx.Data(" ", Vx.Face.Body, 19f, Vx.ChipText));
        var back = new VxButton("Go back", VxButton.Kind.Plain, 2, () => { s_left = 0; }, 160f);
        _keep.Body.AddChild(Vx.Pad(Vx.Row(12f, new VxButton("Keep it", VxButton.Kind.Primary, 2, () => { s_answered = true; Host.CloseOverlay(); MenuState.SaveUserConfig(); }, 160f), back), 0f, 8f, 0f, 0f));
        _keepWindow = Host.Window;
        Host.Overlay(_keep, back);
    }

    // ------------------------------------------------------------------------------------------------ pickers

    /// <summary>A control of the classic menu (the crosshair shapes, the color picker) over the page.</summary>
    private void Dialog(string title, Control control, VxSettingRow row)
    {
        var p = new VxPanel(title, gap: 18f, fill: Vx.Solid);
        p.Body.AddChild(control);
        p.Body.AddChild(Vx.Row(12f, new VxButton("Done", VxButton.Kind.Primary, 2, () => { Host.CloseOverlay(); if (IsInstanceValid(row)) row.Changed(); }, 160f)));
        Host.Overlay(p, control);
    }

    private void OpenWeaponWheelEditor(VxSettingRow row)
    {
        var p = new VxPanel("Weapon wheel customizer", "Fixed-position multi-layer ring", gap: 10f, fill: Vx.Solid);
        var editor = new WeaponWheelEditor(() =>
        {
            Host.CloseOverlay();
            if (IsInstanceValid(row)) row.Changed();
            Changed();
        });
        p.Body.AddChild(editor);
        Host.Overlay(p, editor.InitialFocus);
    }

    private void OpenKeybindProfiles(VxSettingRow row)
    {
        var p = new VxPanel("Saved keybind profiles", "Personal bind snapshots", gap: 14f, fill: Vx.Solid);

        var nameEdit = new LineEdit
        {
            CustomMinimumSize = new Vector2(Vx.F(380), Vx.F(40)),
            PlaceholderText = "Profile name (e.g. Duel, CTF)",
            MaxLength = VortexArena.Common.Input.KeybindProfiles.MaxNameLength,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        Label feedback = Vx.Data(" ", Vx.Face.Body, 17f, Vx.Muted);
        VBoxContainer list = Vx.Col(4f);

        bool dirty = false;

        void MarkDirty() => dirty = true;

        void ShowFeedback(string message, Color color)
        {
            feedback.Text = message;
            feedback.AddThemeColorOverride("font_color", color);
        }

        void RebuildList()
        {
            foreach (Node n in list.GetChildren()) { list.RemoveChild(n); n.QueueFree(); }
            var profiles = MenuState.ListKeybindProfiles();
            string active = MenuState.CurrentKeybindPreset();

            if (profiles.Count == 0)
            {
                list.AddChild(Vx.Pad(Vx.T("No saved profiles yet. Customize your keys and save a snapshot above.", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 8f, 14f, 8f, 14f));
                return;
            }

            foreach (var profile in profiles)
            {
                string slug = profile.Slug;
                string title = profile.DisplayName;
                int count = profile.BindCount;
                bool isActive = string.Equals(active, VortexArena.Common.Input.KeybindProfiles.ProfileOptionId(slug), StringComparison.OrdinalIgnoreCase);

                var info = new VxItem(0f, 44f, x =>
                {
                    x.RowBack(line: true);
                    float cy = x.Size.Y * 0.5f;
                    float leftX = Vx.F(12);
                    if (isActive)
                    {
                        float cw = VxPaint.Chip(x, leftX, cy, "ACTIVE", VxPaint.Tone.Blue, size: 14f);
                        leftX += cw + Vx.F(10);
                    }
                    string meta = $"{count} binds";
                    float metaW = Vx.Width(meta, Vx.Face.Body, 16f);
                    x.Put(x.Size.X - metaW - Vx.F(12), cy, meta, Vx.Face.Body, 16f, x.Dim, metaW + 2f);
                    x.Put(leftX, cy, title, Vx.Face.Semi, 19f, x.Text, Mathf.Max(Vx.F(80), x.Size.X - leftX - metaW - Vx.F(24)));
                }, () =>
                {
                    if (MenuState.LoadKeybindProfile(slug))
                    {
                        MarkDirty();
                        ShowFeedback($"Loaded \"{title}\".", Vx.Green);
                        RebuildList();
                    }
                }) { SizeFlagsHorizontal = SizeFlags.ExpandFill };

                var loadBtn = new VxButton("Load", VxButton.Kind.Plain, 3, () =>
                {
                    if (MenuState.LoadKeybindProfile(slug))
                    {
                        MarkDirty();
                        ShowFeedback($"Loaded \"{title}\".", Vx.Green);
                        RebuildList();
                    }
                });
                var updateBtn = new VxButton("Update", VxButton.Kind.Plain, 3, () =>
                {
                    if (MenuState.SaveKeybindProfile(title, out var saved, out string err) && saved is not null)
                    {
                        MarkDirty();
                        ShowFeedback($"Updated \"{saved.DisplayName}\" ({saved.BindCount} binds).", Vx.Green);
                        RebuildList();
                    }
                    else
                    {
                        ShowFeedback(err, Vx.Red);
                    }
                });
                var deleteBtn = new VxButton("Delete", VxButton.Kind.Plain, 3, () =>
                {
                    if (MenuState.DeleteKeybindProfile(slug))
                    {
                        MarkDirty();
                        ShowFeedback($"Deleted \"{title}\".", Vx.Amber);
                        RebuildList();
                    }
                });

                list.AddChild(Vx.Row(8f, info, loadBtn, updateBtn, deleteBtn));
            }
        }

        void SaveFromInput()
        {
            if (MenuState.SaveKeybindProfile(nameEdit.Text, out var saved, out string err) && saved is not null)
            {
                MarkDirty();
                nameEdit.Text = "";
                ShowFeedback($"Saved \"{saved.DisplayName}\" ({saved.BindCount} binds).", Vx.Green);
                RebuildList();
            }
            else
            {
                ShowFeedback(err, Vx.Red);
            }
        }

        nameEdit.TextSubmitted += _ => SaveFromInput();
        var saveBtn = new VxButton("Save current binds", VxButton.Kind.Primary, 2, SaveFromInput);
        p.Body.AddChild(Vx.Row(10f, nameEdit, saveBtn));
        p.Body.AddChild(feedback);

        ScrollContainer scroll = Vx.Scroll(list);
        scroll.CustomMinimumSize = new Vector2(Vx.F(680), Vx.F(280));
        p.Body.AddChild(scroll);
        RebuildList();

        p.TreeExiting += () =>
        {
            if (dirty)
                Callable.From(() => { if (IsInstanceValid(this) && IsInsideTree()) Fill(); }).CallDeferred();
        };

        p.Body.AddChild(Vx.Pad(Vx.Row(12f,
            new VxButton("Done", VxButton.Kind.Primary, 2, () =>
            {
                Host.CloseOverlay();
            }, 160f),
            Vx.T("Console: keybind_profile list | save <name> | load <name> | delete <name>", Vx.Face.Body, 15f, Vx.Muted)), 0f, 6f, 0f, 0f));
        Host.Overlay(p, nameEdit);
    }

    private const string OrderCvar = "cl_weaponpriority";

    private static List<int> WeaponIds()
    {
        string s = WeaponOrder.FixWeaponOrder(WeaponOrder.NumberWeaponOrder(MenuState.Cvars.GetString(OrderCvar)), complete: true, menuRegistryView: true);
        return s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => int.TryParse(t, out int id) ? id : -1).Where(id => id >= 0 && id < Common.Gameplay.Weapons.Count).ToList();
    }

    /// <summary>The weapons, best first. A row moves with its arrows, or with Left and Right.</summary>
    private void OpenWeapons(VxSettingRow row)
    {
        List<int> ids = WeaponIds();
        var p = new VxPanel("Order of preference", "Best first", gap: 0f, fill: Vx.Solid);
        VBoxContainer list = Vx.Col(0f);
        var items = new List<VxItem>();

        void Move(int from, int by)
        {
            int to = from + by;
            if (to < 0 || to >= ids.Count) return;
            VxServers.Save(OrderCvar, WeaponOrder.NameWeaponOrder(WeaponOrder.SwapInPriorityList(string.Join(' ', ids), from, to)));
            ids = WeaponIds();
            foreach (VxItem i in items) i.QueueRedraw();
            items[to].GrabFocus();
        }

        for (int i = 0; i < ids.Count; i++)
        {
            int at = i;
            var it = new WeaponRow { Move = by => Move(at, by) };
            it.CustomMinimumSize = new Vector2(Vx.F(620), Vx.F(46));
            it.Painter = x =>
            {
                Weapon w = Common.Gameplay.Weapons.ById(ids[at]);
                float cy = x.Size.Y * 0.5f;
                x.RowBack(line: true);
                x.Put(Vx.F(12), cy, (at + 1).ToString(), Vx.Face.Semi, 20f, x.Dim, Vx.F(30), 1);
                if (WeaponHud.Icon(w) is { } icon)
                {
                    Vector2 s = icon.GetSize() * Mathf.Min(Vx.F(72) / icon.GetWidth(), Vx.F(34) / icon.GetHeight());
                    x.DrawTextureRect(icon, new Rect2((new Vector2(Vx.F(94), cy) - s * 0.5f).Round(), s), false);
                }
                x.Put(Vx.F(150), cy, Localization.Tr(w.DisplayName), Vx.Face.Semi, 21f, null, x.Size.X - Vx.F(260));
                Vx.Chevron(x, new Vector2(x.Size.X - Vx.F(74), cy), 9f, -2, at == 0 ? Vx.A(x.Text, 0.25f) : x.Text);
                Vx.Chevron(x, new Vector2(x.Size.X - Vx.F(28), cy), 9f, 2, at == ids.Count - 1 ? Vx.A(x.Text, 0.25f) : x.Text);
            };
            items.Add(it);
            list.AddChild(it);
        }
        ScrollContainer scroll = Vx.Scroll(list);
        scroll.CustomMinimumSize = new Vector2(Vx.F(632), Mathf.Min(Vx.F(46) * ids.Count, Host.Window.Y * 0.62f));
        p.Body.AddChild(scroll);
        p.Body.AddChild(Vx.Pad(Vx.Row(12f,
            new VxButton("Done", VxButton.Kind.Primary, 2, () => { Host.CloseOverlay(); MenuCommand.Run($"sendcvar {OrderCvar}"); if (IsInstanceValid(row)) row.Changed(); }, 160f),
            new VxButton("Back to the default", VxButton.Kind.Plain, 2, () =>
            {
                VxServers.Save(OrderCvar, MenuState.Cvars.GetDefault(OrderCvar) ?? "");
                ids = WeaponIds();
                foreach (VxItem i in items) i.QueueRedraw();
            })), 0f, 18f, 0f, 0f));
        Host.Overlay(p, items.FirstOrDefault());
    }

    private sealed partial class WeaponRow : VxItem
    {
        public Action<int> Move = _ => { };

        public override void _GuiInput(InputEvent e)
        {
            if (VxKey.Is(e, VxKey.Left, true)) { AcceptEvent(); Move(-1); return; }
            if (VxKey.Is(e, VxKey.Right, true)) { AcceptEvent(); Move(1); return; }
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } b)
            {
                if (b.Position.X > Size.X - Vx.F(52)) { AcceptEvent(); Move(1); return; }
                if (b.Position.X > Size.X - Vx.F(98)) { AcceptEvent(); Move(-1); return; }
            }
            base._GuiInput(e);
        }
    }
}
