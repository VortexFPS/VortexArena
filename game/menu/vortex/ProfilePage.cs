using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Forge;
using VortexArena.Game.Hud;
using VortexArena.Game.Menu.Stage;
using VortexArena.Legacy;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.XonStat;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The player's name, colors and characters, opened from the name at the top right. The player stands in the scene
/// behind the page (<see cref="MenuStage"/>), or during a match in a studio of their own (<see cref="HeroPreview"/>), in a
/// window the panels leave open for them, and wears whatever is pointed at or picked. The second tab holds what the
/// original game's servers and XonStat know the player by.
/// </summary>
/// <remarks>Everything is stored as it is changed. In a match it reaches the server a moment after the last change, and
/// never while the name is being typed, so that nobody is renamed letter by letter.</remarks>
public sealed partial class ProfilePage : VxPage
{
    private const float CaptionH = 40f, TileGap = 10f, SideW = 660f, LegacyW = 470f, ApplyAfter = 1f;
    private const int CharacterTab = 0, LegacyTab = 1, MaxName = 63;

    private static readonly string[] TabNames = { "Character & Identity", "Legacy & XonStat" };

    /// <summary>Whether the game is on a server of the original Xonotic now. Set by the shell.</summary>
    internal static Func<bool>? OnLegacyServer;
    /// <summary>The player's key as the legacy menu has it open, if it does. Set by the shell.</summary>
    internal static Func<LegacyIdentityStore?>? LegacyIdentity;

    public override string Shot => "profile";

    private int _tab = -1;
    private readonly List<VxItem> _tabItems = new();
    private readonly Control?[] _tabs = new Control?[TabNames.Length];

    // The character tab.
    private CvarLineEdit _name = null!;
    private Label _nameError = null!;
    private VxItem _preview = null!;
    private VxButton _symbolButton = null!;
    private VxItem _country = null!;
    private Control _symbols = null!;
    private Label _none = null!;
    private bool _symbolsOpen, _fromCursor;
    private int _symbolGroup;
    private string _accent = "^x3DF";
    private ForgeModelGroup _group;
    private string _search = "";
    private readonly List<(PlayerModelSelector.ModelEntry Model, VxItem Tile)> _forge = new();
    private static readonly string[] PartNames = { "Character", "Hat", "Cape" };
    private const int CapePart = 2;
    private readonly Control[] _parts = new Control[PartNames.Length];
    private Label? _ownHat;
    private int _part;

    // The legacy tab.
    private readonly XonStatBrowserState _statsState = new();
    private readonly List<VxSettingRow> _consent = new();
    private XonStatBrowser? _stats;

    // The player in the scene.
    private readonly List<VxItem> _looks = new();       // whatever shows what is worn
    private readonly List<(HeroStance Stance, VxItem Pill)> _stances = new();
    private readonly Control?[] _strips = new Control?[TabNames.Length];
    private readonly float[] _windowAt = new float[TabNames.Length];
    private readonly TextureRect?[] _screens = new TextureRect?[TabNames.Length];
    private MenuStage? _stage;
    private Control? _pointed;
    private int? _pointedColor;
    private (byte Hat, byte Cape)? _pointedWear;

    // What the server has been told.
    private (string, string, string, string) _applied;
    private bool _changed;
    private double _quiet;
    private bool _legacyServer;

    // --------------------------------------------------------------------------------------------------- layout

    protected override void Build()
    {
        _looks.Clear();
        _forge.Clear();
        _stances.Clear();
        _tabItems.Clear();
        _consent.Clear();
        _ownHat = null;
        Array.Clear(_tabs);
        Array.Clear(_strips);
        Array.Clear(_screens);
        _stats = null;
        _stage = null;
        EndPointing();
        _legacyServer = OnLegacyServer?.Invoke() == true;
        if (_tab < 0) _tab = _legacyServer ? LegacyTab : CharacterTab;
        BuildTabBar();
        Open(_tab);
        if (_tab == LegacyTab) _stats?.RefreshData();
    }

    private void BuildTabBar()
    {
        var bar = new Panel { MouseFilter = MouseFilterEnum.Stop }.At(0f, VortexMenu.TopBar, 0f, null, h: VortexMenu.SubBar);
        bar.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Side });
        AddChild(bar);
        HBoxContainer row = Vx.Row(32f).At(48f, 0f, 48f, null, h: VortexMenu.SubBar);
        bar.AddChild(row);
        string badge = Localization.Tr("Connected");
        for (int i = 0; i < TabNames.Length; i++)
        {
            int at = i;
            string text = Localization.Tr(TabNames[i]);
            float w = Vx.Width(text, Vx.Face.Semi, 21f);
            bool marked = i == LegacyTab && _legacyServer;
            var it = new VxItem(0f, VortexMenu.SubBar, x =>
            {
                float cy = x.Size.Y * 0.5f;
                x.Put(0f, cy, text, Vx.Face.Semi, 21f, x.Selected || x.Hot ? Vx.Frost : Vx.Muted);
                if (marked) VxPaint.Chip(x, w + Vx.F(10), cy, badge, VxPaint.Tone.Green);
                if (x.Selected) x.DrawRect(new Rect2(0f, x.Size.Y - Vx.L(3), x.Size.X, Vx.L(3)), Vx.Blue);
            }, () => SwitchTo(at));
            it.CustomMinimumSize = new Vector2(w + (marked ? Vx.F(10) + VxPaint.ChipWidth(badge) : 0f), Vx.F(VortexMenu.SubBar));
            _tabItems.Add(it);
            row.AddChild(it);
        }
    }

    /// <summary>The next or the previous tab, for the page keys and the triggers of a gamepad.</summary>
    public void Step(int by) => SwitchTo(Mathf.PosMod(_tab + by, TabNames.Length));

    private void SwitchTo(int tab)
    {
        if (tab == _tab) return;
        _tab = tab;
        EndPointing();
        Open(tab);
        Direct();
        if (tab == LegacyTab) _stats?.RefreshData();
        Host.RefreshHints();
        if (Vx.KeyNav && First is { } first) Callable.From(() => { if (IsInstanceValid(first) && first.IsVisibleInTree()) first.GrabFocus(); }).CallDeferred();
    }

    /// <summary>Both tabs stay as they are once they have been opened; one of them is shown.</summary>
    private void Open(int tab)
    {
        if (_tabs[tab] is null)
        {
            var page = new Control { MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
            AddChild(page);
            _tabs[tab] = page;
            if (tab == LegacyTab) BuildLegacy(page); else BuildCharacter(page);
        }
        for (int i = 0; i < _tabs.Length; i++)
        {
            if (_tabs[i] is { } t) t.Visible = i == tab;
            _tabItems[i].Selected = i == tab;
        }
        First = tab == CharacterTab ? _name : _tabItems[LegacyTab];
    }

    private static void Place(Control page, Control inner, float? left, float? right, float w, Color? fill = null)
    {
        PanelContainer p = new PanelContainer { MouseFilter = MouseFilterEnum.Stop }.At(left, Top, right, Bottom, w: w);
        p.AddThemeStyleboxOverride("panel", new CutBox { Fill = fill ?? Vx.Pane, Edge = Vx.Light(0.10f), Corner = 12f });
        p.AddChild(inner);
        page.AddChild(p);
    }

    // ------------------------------------------------------------------------------------- character & identity

    private void BuildCharacter(Control page)
    {
        VBoxContainer col = Vx.Col(0f, VxPanel.Heading("Name", null, out _));
        BuildName(col);
        col.AddChild(Vx.Gap(h: 28f));
        BuildCountry(col);
        col.AddChild(Vx.Gap(h: 28f));
        BuildColors(col);
        Place(page, Vx.Scroll(Vx.Pad(col, 48f, 28f, 36f, 24f)), Inset, null, SideW, Vx.Side);

        int across = Wide >= 2300f ? 4 : 3;
        float tileW = Wide >= 2300f ? 156f : 146f, gridW = across * (tileW + TileGap) - TileGap + 76f;
        Place(page, BuildLooks(across, tileW, gridW - 60f), null, Inset, gridW);
        BuildWindow(page, CharacterTab, Inset + SideW, Wide - Inset - gridW);
    }

    private void BuildName(VBoxContainer col)
    {
        col.AddChild(_preview = new VxItem(0f, 62f, PaintName) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore });
        _name = new CvarLineEdit("_cl_name")
        {
            PlaceholderText = Localization.Tr("Player"),
            MaxLength = MaxName,
            CustomMinimumSize = new Vector2(0f, Vx.F(44)),
            CaretBlink = true,
            ShouldCommit = text => PlayerNamePolicy.Validate(text).IsValid,
        };
        _name.TextChanged += OnNameTextChanged;
        _name.TextSubmitted += _ => _name.ReleaseFocus();
        _name.TreeEntered += () => UpdateNameValidation(_name.Text);
        col.AddChild(_name);
        _nameError = Vx.Data("", Vx.Face.Body, 16f, Vx.Red, wrap: true);
        _nameError.Visible = false;
        col.AddChild(_nameError);
        col.AddChild(Vx.Gap(h: 10f));

        HBoxContainer inks = Vx.Row(5f);
        for (int n = 1; n <= 9; n++)
            if (n != 7) inks.AddChild(InkChip($"^{n}"));
        inks.AddChild(new VxButton("Reset", VxButton.Kind.Plain, 3, () => InkName("^7")) { TooltipText = Localization.Tr("Back to the normal color") + " (^7)" });
        inks.AddChild(Vx.Spring());
        VxItem accent = null!;
        accent = new VxItem(0f, 33f, x =>
        {
            Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.Light(0.26f) : Vx.Button, Vx.F(9));
            float s = Vx.F(17);
            x.DrawRect(new Rect2(Vx.F(11), Mathf.Round((x.Size.Y - s) * 0.5f), s, s), InkOf(_accent));
            x.Put(Vx.F(36), x.Size.Y * 0.5f, _accent, Vx.Face.Semi, 18f, Vx.Frost);
        }, () => PickAccent(accent)) { TooltipText = Localization.Tr("Any color"), SizeFlagsVertical = SizeFlags.ShrinkCenter };
        accent.CustomMinimumSize = new Vector2(Vx.F(48) + Vx.Width("^xDDD", Vx.Face.Semi, 18f), Vx.F(33));
        inks.AddChild(accent);
        inks.AddChild(_symbolButton = new VxButton(SymbolCaption, VxButton.Kind.Plain, 3, ToggleSymbols, translate: false));
        col.AddChild(inks);

        col.AddChild(Vx.Pad(Vx.Row(12f, Vx.T("Colors apply to", Vx.Face.Body, 17f, Vx.Muted),
            new VxSegment(new[] { "The whole name", "What follows the cursor" }, _fromCursor ? 1 : 0, i => _fromCursor = i == 1, size: 16f, pad: 12f)), 0f, 10f, 0f, 0f));
        _symbols = Vx.Col(8f);
        col.AddChild(_symbols);
        FillSymbols();
    }

    private VxItem InkChip(string code)
    {
        Color ink = InkOf(code);
        return new VxItem(33f, 33f, x => Swatch(x, ink, false), () => InkName(code)) { TooltipText = code, SizeFlagsVertical = SizeFlags.ShrinkCenter };
    }

    /// <summary>What the game draws after this code.</summary>
    private static Color InkOf(string code) => MenuColorCodes.Segments(code + "x", Vx.White)[0].Color;

    private void OnNameTextChanged(string text)
    {
        UpdateNameValidation(text);
        _preview.QueueRedraw();
    }

    private void UpdateNameValidation(string text)
    {
        if (_nameError is null) return;
        PlayerNameValidationResult check = PlayerNamePolicy.Validate(text);
        _nameError.Visible = !check.IsValid;
        _nameError.Text = check.IsValid ? "" : Localization.Tr(check.ErrorReason ?? "Invalid player name.");
    }

    private void InkName(string code)
    {
        if (_fromCursor)
        {
            if (_name.Text.Length + code.Length > MaxName) return;
            _name.Deselect();       // a selection would be replaced by the code
            _name.ApplyColorAtCaret(code);
        }
        else
        {
            string painted = NameColorCodes.Paint(_name.Text, code, MaxName);
            if (PlayerNamePolicy.Validate(painted).IsValid)
                VxServers.Save("_cl_name", painted);
            else
            {
                _name.Text = painted;
                UpdateNameValidation(painted);
                _preview.QueueRedraw();
            }
        }
    }

    /// <summary>Every hue in a few shades, each as the code that comes nearest to it.</summary>
    private void PickAccent(Control from)
    {
        const int hues = 18;
        var panel = new VxPanel("Name color", null, 0f, Vx.Solid);
        var grid = new GridContainer { Columns = hues, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(3));
        grid.AddThemeConstantOverride("v_separation", Vx.P(3));
        Control? first = null;
        foreach ((float s, float v) in new[] { (0.25f, 1f), (0.5f, 1f), (0.75f, 1f), (1f, 1f), (1f, 0.75f), (1f, 0.5f), (0f, 0f) })
            for (int h = 0; h < hues; h++)
            {
                Color c = s > 0f ? Color.FromHsv(h / (float)hues, s, v) : Color.FromHsv(0f, 0f, h / (hues - 1f));
                string code = NameColorCodes.Accent(c.R, c.G, c.B);
                Color ink = InkOf(code);
                var it = new VxItem(38f, 38f, x => Swatch(x, ink, code == _accent), () =>
                {
                    _accent = code;
                    Host.CloseOverlay();
                    from.QueueRedraw();
                    InkName(code);
                }) { TooltipText = code };
                if (first is null || code == _accent) first = it;
                grid.AddChild(it);
            }
        panel.Body.AddChild(grid);
        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, new VxButton("Cancel", VxButton.Kind.Plain, 2, Host.CloseOverlay, 160f)), 0f, 18f, 0f, 0f));
        Host.Overlay(panel, first);
    }

    // The rows of the game's character map, sorted by what is in them.
    private static readonly (string Name, int From, int To)[] SymbolGroups = { ("Shapes", 0, 0), ("Space", 1, 1), ("Signs", 2, 2), ("Faces", 3, 4), ("Quake", 5, 9) };

    private string SymbolCaption => Localization.Tr("Symbols") + (_symbolsOpen ? "  –" : "  +");

    private void ToggleSymbols()
    {
        _symbolsOpen = !_symbolsOpen;
        _symbolButton.Caption = SymbolCaption;
        FillSymbols();
    }

    /// <summary>The symbols the game's font has (stars, faces, arrows), to put into the name where the cursor is.</summary>
    private void FillSymbols()
    {
        foreach (Node n in _symbols.GetChildren()) { _symbols.RemoveChild(n); n.QueueFree(); }
        _symbols.Visible = _symbolsOpen;
        if (!_symbolsOpen) return;
        var grid = new GridContainer { Columns = MenuPickerMath.CharmapColumns, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(4));
        grid.AddThemeConstantOverride("v_separation", Vx.P(4));
        (_, int from, int to) = SymbolGroups[_symbolGroup];
        int added = 0;
        for (int y = from; y <= to; y++)
            for (int c = 0; c < MenuPickerMath.CharmapColumns; c++)
            {
                string ch = MenuPickerMath.CharmapCellToChar(new PickerCell(c, y));
                if (ch.Length == 0 || !PlayerNamePolicy.Validate("abc" + ch).IsValid) continue;
                added++;
                grid.AddChild(new VxItem(36f, 36f, x =>
                {
                    x.DrawRect(x.Box, Vx.Light(x.Hot ? 0.28f : 0.08f));
                    x.Put(0f, x.Size.Y * 0.5f, ch, Vx.Face.Body, 22f, Vx.Frost, x.Size.X, 0);
                }, () => { if (_name.Text.Length + ch.Length <= MaxName) _name.InsertAtCaret(ch); }));
            }
        _symbols.AddChild(Vx.Pad(new VxSegment(Array.ConvertAll(SymbolGroups, g => g.Name), _symbolGroup,
            i => { _symbolGroup = i; Callable.From(FillSymbols).CallDeferred(); }, stretch: true, size: 17f, pad: 8f), 0f, 12f, 0f, 0f));
        if (added == 0)
            _symbols.AddChild(Vx.T("Special icon symbols and emojis are disabled in player names.", Vx.Face.Body, 16f, Vx.Muted, wrap: true));
        else
            _symbols.AddChild(grid);
    }

    private void BuildCountry(VBoxContainer col)
    {
        static string Mine() => Countries.Normalize(MenuState.Cvars.GetString("cl_country"));
        static bool Allowed() => MenuState.Cvars.GetFloat("cl_allow_country") != 0f;

        col.AddChild(VxPanel.Heading("Country", null, out _));
        col.AddChild(_country = new VxItem(0f, 44f, x =>
        {
            string code = Mine();
            x.DrawRect(x.Box, Vx.Light(x.Hot ? 0.18f : 0.08f));
            float at = Vx.F(14), cy = x.Size.Y * 0.5f;
            if (code.Length > 0) { CountryFlag.Draw(x, code, at, cy, Vx.F(21), Allowed() ? 1f : 0.35f); at += Vx.F(42); }
            x.Put(at, cy, Localization.Tr(code.Length > 0 ? Countries.NameOf(code) : "None"), Vx.Face.Semi, 20f, code.Length > 0 && Allowed() ? Vx.Frost : Vx.Muted, x.Size.X - at - Vx.F(14));
        }, () => VxCountryOverlay.Open(Host)) { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        col.AddChild(Vx.Gap(h: 8f));
        col.AddChild(new VxCheck("Let other players see it", Allowed(), on => VxServers.Save("cl_allow_country", on ? "1" : "0")));
    }

    private void BuildColors(VBoxContainer col)
    {
        col.AddChild(VxPanel.Heading("Player colors", null, out _));
        col.AddChild(ColorRow("Glow", "The lit parts of your armor", details: false));
        col.AddChild(Vx.Gap(h: 12f));
        col.AddChild(ColorRow("Details", "The painted parts of your armor", details: true));
        col.AddChild(Vx.Gap(h: 14f));

        var presets = new GridContainer { Columns = 3, MouseFilter = MouseFilterEnum.Ignore };
        presets.AddThemeConstantOverride("h_separation", Vx.P(6));
        presets.AddThemeConstantOverride("v_separation", Vx.P(6));
        foreach ((string name, PlayerColors pair) in PlayerColors.Presets)
        {
            string text = Localization.Tr(name);
            Color glow = PaletteInk(pair.Glow, false), details = PaletteInk(pair.Details, true);
            var it = new VxItem(0f, 38f, x =>
            {
                bool on = Colors_ == pair;
                float s = Vx.F(18), y = Mathf.Round((x.Size.Y - s) * 0.5f);
                x.DrawRect(x.Box, Vx.Light(on ? 0.24f : x.Hot ? 0.18f : 0.08f));
                x.DrawRect(new Rect2(Vx.F(10), y, s, s), glow);
                x.DrawRect(new Rect2(Vx.F(10) + s, y, s, s), details);
                x.Put(Vx.F(56), x.Size.Y * 0.5f, text, Vx.Face.Semi, 17f, Vx.Frost, x.Size.X - Vx.F(62));
                if (on) Vx.Outline(x, x.Box, Vx.Frost, Vx.L(2));
            }, () => SaveColors(pair)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            OnPointed(it, () => pair.Packed);
            _looks.Add(it);
            presets.AddChild(it);
        }
        col.AddChild(presets);
        col.AddChild(Vx.Pad(Vx.Row(10f,
            new VxButton("Randomize", VxButton.Kind.Plain, 3, () => SaveColors(PlayerColors.Shuffle(Random.Shared, Colors_))),
            new VxButton("Reset", VxButton.Kind.Plain, 3, () => VxServers.Save("_cl_color", MenuState.Cvars.GetDefault("_cl_color")))), 0f, 12f, 0f, 0f));
        Label team = Vx.T("In team modes everyone wears the team's color instead.", Vx.Face.Body, 17f, Vx.Muted);
        col.AddChild(Vx.Pad(team, 0f, 12f, 0f, 0f));
    }

    private static PlayerColors Colors_ => PlayerColors.Unpack((int)MenuState.Cvars.GetFloat("_cl_color"));

    private static void SaveColors(PlayerColors c) => VxServers.Save("_cl_color", VxSetting.Str(c.Packed));

    /// <summary>A palette color as the menu shows it. Only the rainbow, which is not offered, looks different on the two parts.</summary>
    private static Color PaletteInk(int value, bool details)
    {
        (float r, float g, float b) = CsqcModelAppearance.ColormapPaletteColor(value, details, 0f);
        return new Color(r, g, b);
    }

    private Control ColorRow(string label, string what, bool details)
    {
        HBoxContainer row = Vx.Row(1f);
        foreach (int v in PlayerColors.Palette)
        {
            int value = v;
            Color ink = PaletteInk(value, details);
            PlayerColors With() => details ? Colors_ with { Details = value } : Colors_ with { Glow = value };
            var it = new VxItem(37f, 37f, x => Swatch(x, ink, (details ? Colors_.Details : Colors_.Glow) == value), () => SaveColors(With()));
            OnPointed(it, () => With().Packed);
            _looks.Add(it);
            row.AddChild(it);
        }
        HBoxContainer head = Vx.Row(12f, Vx.T(label, Vx.Face.Semi, 20f), Vx.T(what, Vx.Face.Body, 17f, Vx.Muted));
        return Vx.Col(5f, head, row);
    }

    // ------------------------------------------------------------------------------------------------ characters

    /// <summary>The character, and what goes over it.</summary>
    private Control BuildLooks(int across, float tileW, float w)
    {
        _parts[0] = BuildModels(across, tileW, w);
        _parts[1] = BuildWear("Hat", PlayerCosmetics.Hats, PlayerCosmetics.HatCvar, PlayerCosmetics.HatId, id => WornNow with { Hat = id });
        _parts[CapePart] = BuildWear("Cape", PlayerCosmetics.Capes, PlayerCosmetics.CapeCvar, PlayerCosmetics.CapeId, id => WornNow with { Cape = id });
        VBoxContainer col = Vx.Col(16f, new VxSegment(PartNames, _part, ShowPart, stretch: true, size: 19f, pad: 5f));
        foreach (Control part in _parts)
        {
            part.SizeFlagsVertical = SizeFlags.ExpandFill;
            col.AddChild(part);
        }
        ShowPart(_part);
        return Vx.Pad(col, 30f, 28f, 30f, 24f);
    }

    private void ShowPart(int part)
    {
        // A cape is seen from behind.
        if (part != _part && Stage is { } stage)
        {
            stage.ResetHeroYaw();
            if (part == CapePart) stage.GlideHeroYaw(2.5f);
        }
        _part = part;
        for (int i = 0; i < _parts.Length; i++) _parts[i].Visible = i == part;
    }

    /// <summary>The hat and the cape in the settings, by their numbers.</summary>
    private static (byte Hat, byte Cape) WornNow => (PlayerCosmetics.HatId(MenuState.Cvars.GetString(PlayerCosmetics.HatCvar)),
        PlayerCosmetics.CapeId(MenuState.Cvars.GetString(PlayerCosmetics.CapeCvar)));

    /// <summary>Every hat, or every cape. The player in the scene tries on the one that is pointed at.</summary>
    private Control BuildWear(string title, IReadOnlyList<CosmeticItem> items, string cvar, Func<string?, byte> number, Func<byte, (byte, byte)> with)
    {
        GridContainer grid = Grid(2);
        void Tile(byte id, string slug, string name, string what)
        {
            (name, what) = (Localization.Tr(name), Localization.Tr(what));
            var it = new VxItem(0f, 66f, x =>
            {
                bool on = number(MenuState.Cvars.GetString(cvar)) == id;
                x.DrawRect(x.Box, Vx.Light(on ? 0.24f : x.Hot ? 0.18f : 0.08f));
                x.Put(Vx.F(14), Vx.F(22), name, Vx.Face.Semi, 20f, Vx.Frost, x.Size.X - Vx.F(24));
                x.Put(Vx.F(14), Vx.F(46), what, Vx.Face.Body, 16f, Vx.Muted, x.Size.X - Vx.F(24));
                if (on) Vx.Outline(x, x.Box, Vx.Frost, Vx.L(2));
            }, () => VxServers.Save(cvar, slug)) { SizeFlagsHorizontal = SizeFlags.ExpandFill, TooltipText = what };
            OnPointed(it, () => _pointedWear = with(id));
            _looks.Add(it);
            grid.AddChild(it);
        }
        Tile(0, PlayerCosmetics.None, "None", "Nothing over your character");
        foreach (CosmeticItem i in items) Tile(i.Id, i.Slug, i.Name, i.Summary);
        VBoxContainer col = Vx.Col(10f, VxPanel.Heading(title, $"{items.Count} {Localization.Tr("to choose from")}", out _));
        if (cvar == PlayerCosmetics.HatCvar)
        {
            col.AddChild(_ownHat = Vx.T("This character was made with a hat of its own, so no other is drawn on it.", Vx.Face.Body, 17f, Vx.Muted, wrap: true));
            _ownHat.Visible = false;
        }
        col.AddChild(Vx.Scroll(grid));
        col.AddChild(Vx.T("Servers of the original Xonotic cannot show hats and capes.", Vx.Face.Body, 17f, Vx.Muted, wrap: true));
        return col;
    }

    private Control BuildModels(int across, float tileW, float w)
    {
        List<PlayerModelSelector.ModelEntry> models = PlayerModelSelector.FindForgeModels();
        GridContainer grid = Grid(across);
        foreach (PlayerModelSelector.ModelEntry m in models)
        {
            VxItem tile = ModelTile(m, tileW, Mathf.Round(tileW * 1.24f));
            _looks.Add(tile);
            _forge.Add((m, tile));
            grid.AddChild(tile);
        }
        _none = Vx.T("", Vx.Face.Body, 18f, Vx.Muted, wrap: true);
        LineEdit search = VxControl.Search(_search, "Search", 0f, t => { _search = t; Filter(); });
        search.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        search.CustomMinimumSize = new Vector2(Vx.F(w), search.CustomMinimumSize.Y);
        var forge = new VxButton("Customize in Player Forge →", VxButton.Kind.Primary, 2, () => Host.Go("forge"))
        {
            TooltipText = Localization.Tr("Design, preview and wear a custom character"), SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        Filter();
        return Vx.Col(10f,
            VxPanel.Heading("Character", $"{models.Count} {Localization.Tr("models")}", out _),
            new VxSegment(ForgeModelFilter.Labels, (int)_group, i => { _group = (ForgeModelGroup)i; Filter(); }, stretch: true, size: 16f, pad: 5f),
            search, _none, Vx.Scroll(grid), forge);
    }

    private static GridContainer Grid(int across)
    {
        var grid = new GridContainer { Columns = across, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(TileGap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(TileGap));
        return grid;
    }

    private void Filter()
    {
        bool any = false;
        foreach ((PlayerModelSelector.ModelEntry m, VxItem tile) in _forge)
            any |= tile.Visible = ForgeModelFilter.Matches(_group, _search, m.Category, m.Title, m.Slug, m.Summary);
        _none.Visible = !any;
        _none.Text = any ? "" : Localization.Tr(_group == ForgeModelGroup.Custom && _search.Length == 0
            ? "Characters you make in the Player Forge appear here." : "No character matches.");
    }

    /// <summary>The models to choose from, for the page a new player sees.</summary>
    internal static List<PlayerModelSelector.ModelEntry> Models()
    {
        List<PlayerModelSelector.ModelEntry> models = PlayerModelSelector.FindModels();
        // The Overkill models have no picture and share names; that mode hands them out by itself.
        string worn = MenuState.Cvars.GetString("_cl_playermodel");
        models.RemoveAll(m => m.Model.StartsWith("models/ok_player/") && m.Model != worn);
        return models;
    }

    /// <summary>One model's picture and name; pressing it puts the model on.</summary>
    internal static VxItem ModelTile(PlayerModelSelector.ModelEntry it, float w, float pictureH) => ModelTile(it, w, pictureH, "_cl_playermodel", "_cl_playerskin");

    private static VxItem ModelTile(PlayerModelSelector.ModelEntry it, float w, float pictureH, string modelCvar, string skinCvar)
        => new(w, pictureH + CaptionH, x => PaintModel(x, it, Worn(modelCvar, skinCvar) == (it.Model, int.Parse(it.Skin))), () =>
        {
            VxServers.Save(modelCvar, it.Model);
            VxServers.Save(skinCvar, it.Skin);
        }) { TooltipText = Localization.Tr(it.Summary) };

    private static void PaintModel(VxItem x, PlayerModelSelector.ModelEntry it, bool on)
    {
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap;
        x.DrawRect(new Rect2(0f, 0f, x.Size.X, top), Vx.Light(on ? 0.2f : x.Hot ? 0.15f : 0.07f));
        PaintPortrait(x, new Rect2(0f, 0f, x.Size.X, top), it.ImageBase, it.Title, on || x.Hot ? 1f : 0.82f);
        var strip = new Rect2(0f, top, x.Size.X, cap);
        if (on) VxPaint.Picked(x, strip);
        else Vx.Cut(x.GetCanvasItem(), strip, x.Hot ? Vx.Light(0.26f) : new Color("1b212a"), Vx.F(11));
        x.Put(Vx.F(12), top + cap * 0.5f, it.Title, Vx.Face.Semi, 19f, Vx.Frost, x.Size.X - Vx.F(24));
        if (!on) return;
        Vx.Outline(x, new Rect2(0f, 0f, x.Size.X, top), Vx.Blue, Vx.L(2));
        VxPaint.Chip(x, Vx.F(8), Vx.F(20), Localization.Tr("Active"), VxPaint.Tone.Cyan);
    }

    /// <summary>A model's picture, or its initials while there is none.</summary>
    private static void PaintPortrait(VxItem x, Rect2 r, string image, string title, float light)
    {
        if (Vx.Later(image) is { } pic)
        {
            // Full-body pictures with room at the sides: fit the height.
            float k = (r.Size.Y - Vx.F(10)) / pic.GetHeight();
            Vector2 size = (pic.GetSize() * k).Round();
            float over = Mathf.Max(0f, size.X - r.Size.X);      // no wider than the tile
            Vector2 at = r.Position + new Vector2(Mathf.Round((r.Size.X - size.X + over) * 0.5f), Vx.F(10));
            var part = new Rect2(over * 0.5f / k, 0f, (size.X - over) / k, pic.GetHeight());
            x.DrawTextureRectRegion(pic, new Rect2(at, size - new Vector2(over, 0f)), part, new Color(light, light, light));
            return;
        }
        string initials = "";
        foreach (string word in title.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries))
            if (initials.Length < 2 && char.IsLetterOrDigit(word[0])) initials += char.ToUpperInvariant(word[0]);
        x.Put(r.Position.X, r.GetCenter().Y, initials, Vx.Face.Display, 46f, Vx.Light(0.45f * light), r.Size.X, 0);
    }

    // -------------------------------------------------------------------------------------------- legacy & stats

    private void BuildLegacy(Control page)
    {
        float free = Wide - Inset * 2f - LegacyW, wide = Mathf.Clamp(free - 600f, Mathf.Min(1260f, free - 360f), 1500f);
        List<PlayerModelSelector.ModelEntry> models = PlayerModelSelector.FindLegacyModels();
        GridContainer grid = Grid(3);
        foreach (PlayerModelSelector.ModelEntry m in models)
        {
            VxItem tile = ModelTile(m, 124f, 150f, LegacyPlayerCvars.LegacyModel, LegacyPlayerCvars.LegacySkin);
            _looks.Add(tile);
            grid.AddChild(tile);
        }
        Label what = Vx.T(_legacyServer
            ? "You are on a server of the original Xonotic. The others see you like this, and changes show at once."
            : "Servers of the original Xonotic do not have the Player Forge characters. There you look like this.", Vx.Face.Body, 17f, _legacyServer ? Vx.Green : Vx.Muted, wrap: true);
        VBoxContainer col = Vx.Col(10f, VxPanel.Heading("Legacy model", $"{models.Count} {Localization.Tr("models")}", out _), what, Vx.Scroll(grid),
            Vx.Gap(h: 6f), VxPanel.Heading("Statistics", null, out _));
        foreach (VxSetting s in new[]
        {
            VxSetting.Toggle("Keep statistics about how I play", "cl_allow_uidtracking", ""),
            VxSetting.Toggle("Show my name with them", "cl_allow_uid2name", "").If("cl_allow_uidtracking"),
            VxSetting.Toggle("List me on leaderboards", "cl_allow_uidranking", "").If("cl_allow_uidtracking"),
        })
        {
            var row = new VxSettingRow(Host, s, _ => { }, () => { foreach (VxSettingRow r in _consent) r.Refresh(); }, 0f, 0f, 110f, h: 44f, font: 18f);
            _consent.Add(row);
            col.AddChild(row);
        }
        Place(page, Vx.Pad(col, 28f, 28f, 22f, 20f), Inset, null, LegacyW, Vx.Side);

        _stats = new XonStatBrowser();
        _stats.Configure(LegacyIdentity?.Invoke(), null, _statsState);
        Place(page, Vx.Pad(_stats, 28f, 24f, 28f, 20f), null, Inset, wide);
        BuildWindow(page, LegacyTab, Inset + LegacyW, Wide - Inset - wide);
    }

    // ------------------------------------------------------------------------------------ the player in the scene

    /// <summary>The part of the page left open for the player: drag to turn them, and below it what they can do.</summary>
    private void BuildWindow(Control page, int tab, float from, float to)
    {
        float w = to - from;
        _windowAt[tab] = (from + to) / Wide - 1f;
        var window = new HeroWindow(this).At(from, Top, null, Bottom, w: w);
        page.AddChild(window);
        // In a match the scene is away, and this shows the player instead.
        window.AddChild((_screens[tab] = HeroPreview.MakeScreen()).At(0f, 0f, 0f, 0f));
        // With still pictures, or while a model loads, nobody stands there: a picture of the model does.
        var portrait = new VxItem(0f, 0f, x => PaintStandIn(x, tab)) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        window.AddChild(portrait.At(0f, 0f, 0f, 0f));
        _looks.Add(portrait);

        VBoxContainer strip = Vx.Col(8f);
        strip.Alignment = BoxContainer.AlignmentMode.End;
        Label hint = Vx.T("Drag to turn", Vx.Face.Body, 17f, Vx.ChipText);
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        strip.AddChild(hint);
        HBoxContainer turn = Vx.Row(6f, TurnButton(-1), TurnButton(1), new VxButton("Reset", VxButton.Kind.Plain, 3, () => Hero?.ResetHeroYaw()));
        turn.Alignment = BoxContainer.AlignmentMode.Center;
        strip.AddChild(turn);
        HeroStance[] all = Enum.GetValues<HeroStance>();
        int perRow = w >= 600f ? all.Length : 3;
        for (int i = 0; i < all.Length; i += perRow)
        {
            HBoxContainer row = Vx.Row(3f);
            row.Alignment = BoxContainer.AlignmentMode.Center;
            for (int n = i; n < Math.Min(all.Length, i + perRow); n++) row.AddChild(StancePill(all[n]));
            strip.AddChild(row);
        }
        window.AddChild(strip.At(0f, null, 0f, 14f, h: 190f));
        strip.MouseFilter = MouseFilterEnum.Ignore;
        _strips[tab] = strip;
    }

    private VxItem StancePill(HeroStance stance)
    {
        string text = Localization.Tr(stance.ToString());
        var it = new VxItem(0f, 34f, x =>
        {
            x.DrawRect(x.Box, x.Selected ? Vx.Look == Vx.Finish.Slipstream ? Vx.Frost : Vx.Blue : Vx.A(Vx.Solid, x.Hot ? 0.95f : 0.8f));
            if (x.Hot && !x.Selected) Vx.Outline(x, x.Box, Vx.Light(0.5f), Vx.L(1));
            x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Semi, 18f, null, x.Size.X, 0);
        }, () => Hero?.TriggerHeroStance(stance));
        it.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Semi, 18f) + Vx.F(30), Vx.F(34));
        _stances.Add((stance, it));
        return it;
    }

    /// <summary>A round arrow, drawn rather than written: not every font has it.</summary>
    private VxItem TurnButton(int dir) => new(48f, 33f, x =>
    {
        Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.Light(0.26f) : Vx.Button, Vx.F(9));
        Vector2 c = x.Size * 0.5f;
        float r = Vx.F(9), end = dir > 0 ? -0.35f : Mathf.Pi + 0.35f, start = end - dir * 4.7f;
        x.DrawArc(c, r, start, end, 24, Vx.Frost, Vx.L(2.5f), true);
        Vector2 outward = Vector2.FromAngle(end), tip = c + outward * r, along = outward.Orthogonal() * -dir;
        float a = Vx.F(5.5f);
        x.DrawColoredPolygon(new[] { tip + along * a * 1.3f, tip + outward * a, tip - outward * a }, Vx.Frost);
    }, () => Hero?.GlideHeroYaw(dir * HeroTurntable.Step)) { TooltipText = Localization.Tr(dir < 0 ? "Turn left" : "Turn right"), SizeFlagsVertical = SizeFlags.ShrinkCenter };

    private MenuStage? Stage => Host?.Stage;
    private HeroPreview? Preview => Stage is null ? Host?.Preview : null;
    private IPosableHero? Hero => Stage ?? (IPosableHero?)Preview;
    /// <summary>The player can be seen, or is about to be, and does what the buttons say.</summary>
    private bool HeroLive => Stage is { } stage ? stage.Live : Preview is { Live: true };

    /// <summary>The scene as it should be behind this page.</summary>
    private void Direct()
    {
        _stage = Stage;
        foreach (VxItem x in _looks) x.QueueRedraw();
        if (_stage is null) Host?.OpenPreview()?.ShowOn(_screens[_tab]);
        else
        {
            Host?.Preview?.Rest();
            _stage.FrameHero(_windowAt[_tab]);
        }
        Dress();
    }

    /// <summary>What the player wears in the scene: the color, hat or cape pointed at, on the model of this tab.</summary>
    private void Dress()
    {
        if (Hero is not { } hero) return;
        // The scene follows the settings by itself.
        if (_tab == CharacterTab && _pointedColor is null && _pointedWear is null && Stage is { } stage) { stage.ClearHeroPreview(); return; }
        (string model, int skin) = WornOn(_tab);
        // The original game's servers know no hats or capes, so there is none on their tab.
        (byte hat, byte cape) = _tab == LegacyTab ? default : _pointedWear ?? WornNow;
        hero.SetHeroPreview(model, skin, _pointedColor ?? Colors_.Packed, hat, cape);
    }

    private static (string Model, int Skin) Worn(string modelCvar, string skinCvar) => (MenuState.Cvars.GetString(modelCvar), (int)MenuState.Cvars.GetFloat(skinCvar));

    private static (string Model, int Skin) WornOn(int tab)
    {
        (string model, int skin) = tab == LegacyTab ? Worn(LegacyPlayerCvars.LegacyModel, LegacyPlayerCvars.LegacySkin) : Worn("_cl_playermodel", "_cl_playerskin");
        return model.Length > 0 ? (model, skin) : (ForgeModels.Default, 0);
    }

    private void PaintStandIn(VxItem x, int tab)
    {
        if (HeroLive) return;
        (string model, int skin) = WornOn(tab);
        string title = ForgeModels.IdOf(model) ?? System.IO.Path.GetFileNameWithoutExtension(model);
        PaintPortrait(x, new Rect2(0f, x.Size.Y * 0.06f, x.Size.X, x.Size.Y * 0.82f), $"{model}_{skin}", title, 1f);
    }

    /// <summary>While this is under the pointer (or has the keyboard), the player wears that color.</summary>
    private void OnPointed(VxItem it, Func<int> color) => OnPointed(it, () => { _pointedColor = color(); });

    private void OnPointed(VxItem it, Action choose)
    {
        void On() { EndPointing(); _pointed = it; choose(); Dress(); }
        void Off() { if (_pointed != it) return; EndPointing(); Dress(); }
        it.MouseEntered += On;
        it.MouseExited += Off;
        it.FocusEntered += () => { if (Vx.KeyNav) On(); };
        it.FocusExited += Off;
    }

    private void EndPointing() => (_pointed, _pointedColor, _pointedWear) = (null, null, null);

    /// <summary>The open part of the page. The mouse turns the player as if they stood on a plate.</summary>
    private sealed partial class HeroWindow : Control
    {
        private readonly ProfilePage _page;
        private bool _held;

        public HeroWindow(ProfilePage page)
        {
            _page = page;
            MouseFilter = MouseFilterEnum.Stop;
            MouseDefaultCursorShape = CursorShape.Drag;
        }

        public override void _GuiInput(InputEvent e)
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } b)
            {
                AcceptEvent();
                Hold(b.Pressed);
                if (b is { Pressed: true, DoubleClick: true }) _page.Hero?.ResetHeroYaw();
            }
            else if (e is InputEventMouseMotion m && _held)
            {
                AcceptEvent();
                _page.Hero?.AddHeroYaw(m.Relative.X / Vx.F(180f));
            }
        }

        public override void _Notification(int what)
        {
            if ((long)what == NotificationVisibilityChanged && !IsVisibleInTree()) Hold(false);
        }

        public override void _ExitTree() => Hold(false);

        private void Hold(bool on)
        {
            if (on == _held) return;
            _held = on;
            _page.Hero?.HoldHero(on);
        }
    }

    // ----------------------------------------------------------------------------------------------- life cycle

    public override void Enter()
    {
        _applied = Identity();
        bool legacy = OnLegacyServer?.Invoke() == true;
        if (legacy != _legacyServer) Rebuild();
        Direct();
        if (_tab == LegacyTab) _stats?.RefreshData();
    }

    public override void _EnterTree() => MenuState.Cvars.Changed += OnCvar;

    public override void _ExitTree()
    {
        MenuState.Cvars.Changed -= OnCvar;
        Apply();
        EndPointing();
        // The next page finds them in the middle, facing it, at rest.
        Stage?.RestHero();
        Host?.Preview?.Rest();
        _stage = null;
    }

    public override void Tick(double delta)
    {
        // It comes and goes with matches and the quality setting.
        if (!ReferenceEquals(Stage, _stage)) Direct();
        if (Hero is { } hero)
        {
            HeroStance now = hero.Stance;
            foreach ((HeroStance s, VxItem pill) in _stances) pill.Selected = s == now;
            if (Vx.OnPad && Host.Listening(this)) TurnByStick(hero, (float)delta);
        }
        if (_ownHat is not null) _ownHat.Visible = Hero is { HeroHasOwnHat: true };
        bool live = HeroLive;
        if (live != _live)
        {
            _live = live;
            foreach (VxItem x in _looks) x.QueueRedraw();
        }
        foreach (Control? strip in _strips)
            if (strip is not null && strip.Visible != live) strip.Visible = live;

        if (!_changed) return;
        if (_name.HasFocus()) { _quiet = ApplyAfter; return; }
        if ((_quiet -= delta) <= 0) Apply();
    }

    private bool _live;

    private static void TurnByStick(IPosableHero hero, float dt)
    {
        float turn = 0f;
        foreach (int pad in Input.GetConnectedJoypads())
        {
            float x = Input.GetJoyAxis(pad, JoyAxis.RightX);
            if (Mathf.Abs(x) > Mathf.Abs(turn)) turn = x;
        }
        if (Mathf.Abs(turn) > 0.2f) hero.AddHeroYaw(turn * 3.2f * dt);
    }

    private static (string, string, string, string) Identity() => (MenuState.Cvars.GetString("_cl_name"), MenuState.Cvars.GetString("_cl_color"),
        MenuState.Cvars.GetString("_cl_playermodel"), MenuState.Cvars.GetString("_cl_playerskin"));

    private void OnCvar(string name)
    {
        bool legacy = name is LegacyPlayerCvars.LegacyModel or LegacyPlayerCvars.LegacySkin;
        if (name is "cl_country" or "cl_allow_country")
        {
            if (!Stale) _country.QueueRedraw();
            return;
        }
        // The match looks after these by itself (NetGame), and so does the scene.
        if (name is PlayerCosmetics.HatCvar or PlayerCosmetics.CapeCvar)
        {
            if (!Stale) foreach (VxItem x in _looks) x.QueueRedraw();
            return;
        }
        if (!legacy && name is not ("_cl_name" or "_cl_color" or "_cl_playermodel" or "_cl_playerskin")) return;
        // The legacy model needs no telling: a legacy server's session follows it by itself.
        if (!legacy)
        {
            _changed = Identity() != _applied;
            _quiet = ApplyAfter;
        }
        if (Stale) return;
        if (_tab == LegacyTab || Stage is null) Dress();
        if (_tabs[CharacterTab] is not null) _preview.QueueRedraw();
        foreach (VxItem x in _looks) x.QueueRedraw();
    }

    /// <summary>In a match, tell the server.</summary>
    private void Apply()
    {
        if (!_changed) return;
        if (_name is not null && !PlayerNamePolicy.Validate(_name.Text).IsValid) return;
        _changed = false;
        _applied = Identity();
        if (VortexMenu.InMatch) MenuCommand.Run(DialogMultiplayerProfile.ApplyCommand);
    }

    public override void PictureLoaded() { foreach (VxItem x in _looks) x.QueueRedraw(); }

    /// <summary>Escape closes what is open in the statistics before it closes the page.</summary>
    public override bool Back() => _tab == LegacyTab && _stats?.GoBack() == true;

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[]
    {
        ("Enter", "Select"), ("PgDn", _tab == CharacterTab ? TabNames[LegacyTab] : TabNames[CharacterTab]), ("Q", "Previous tab"), ("E", "Next tab"),
        ("Esc", VortexMenu.InMatch ? "Back to the match" : "Home"),
    };
    public override string Status() => Localization.Tr(VortexMenu.InMatch ? "Others see your changes a moment after you make them" : "Changes save as you make them");

    // ------------------------------------------------------------------------------------------------- painting

    private void PaintName(VxItem x)
    {
        string name = _name is not null && _name.Text.Length > 0 ? _name.Text : MenuState.Cvars.GetString("_cl_name");
        float at = Vx.F(14), cy = x.Size.Y * 0.5f;
        x.DrawRect(x.Box, Vx.A(Vx.Ink, 0.55f));
        if (MenuColorCodes.Strip(name).Trim().Length == 0) name = Localization.Tr("Player");
        foreach ((string text, Color ink) in MenuColorCodes.Segments(name, Vx.White))
        {
            if (at >= x.Size.X - Vx.F(20)) break;
            at += x.Put(at, cy, text, Vx.Face.Bold, 34f, ink, x.Size.X - at);
        }
    }

    private static void Swatch(VxItem x, Color ink, bool on)
    {
        float edge = Vx.F(4);
        x.DrawRect(x.Box.Grow(-edge), ink);
        if (on) Vx.Outline(x, x.Box, Vx.Frost, Vx.L(3));
        else if (x.Hot) Vx.Outline(x, x.Box, Vx.Light(0.5f), Vx.L(2));
    }
}
