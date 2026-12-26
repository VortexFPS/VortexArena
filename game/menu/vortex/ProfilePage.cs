using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The player's name, model and colors, opened from the name at the top right. Everything is stored as it is changed; in a
/// match it reaches the server when the page is closed, in one go, so typing a name does not rename the player letter by letter.
/// </summary>
public sealed partial class ProfilePage : VxPage
{
    private const float SideW = 660f, TileW = 176f, PictureH = 226f, CaptionH = 40f, TileGap = 12f;

    public override string Shot => "friends";

    /// <summary>What a name can be written in: DarkPlaces color codes. ^7 is "back to the normal color".</summary>
    private static readonly (string Name, string Code, string Html)[] Inks =
    {
        ("White", "^7", "ffffff"), ("Gray", "^xAAA", "aaaaaa"), ("Red", "^xF33", "ff3333"), ("Orange", "^xF80", "ff8800"), ("Yellow", "^xFE3", "ffee33"),
        ("Lime", "^xAF3", "aaff33"), ("Green", "^x3E6", "33ee66"), ("Cyan", "^x3DF", "33ddff"), ("Blue", "^x48F", "4488ff"), ("Purple", "^xA6F", "aa66ff"), ("Pink", "^xF6B", "ff66bb"),
    };

    // The palette in the order of the rainbow (xonotic/colorbutton.qc).
    private static readonly int[] Palette = { 0, 10, 4, 1, 14, 12, 7, 3, 2, 6, 5, 13, 11, 8, 9 };

    private CvarLineEdit _name = null!;
    private VxItem _preview = null!;
    private readonly List<VxItem> _looks = new();
    private readonly List<VxSettingRow> _stats = new();
    private bool _changed;

    protected override void Build()
    {
        VBoxContainer col = Vx.Col(0f, VxPanel.Heading("Name", null, out _));
        _name = new CvarLineEdit("_cl_name") { PlaceholderText = Localization.Tr("Player"), MaxLength = 63, CustomMinimumSize = new Vector2(0f, Vx.F(44)), CaretBlink = true };
        _name.TextSubmitted += _ => _name.ReleaseFocus();
        First = _name;
        col.AddChild(_name);
        col.AddChild(_preview = new VxItem(0f, 58f, PaintName) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore });

        HBoxContainer inks = Vx.Row(6f);
        foreach ((string name, string code, string html) in Inks)
        {
            var ink = new Color(html);
            inks.AddChild(new VxItem(34f, 34f, x => Swatch(x, ink, false), () => _name.ApplyColorAtCaret(code)) { TooltipText = Localization.Tr(name) });
        }
        inks.AddChild(Vx.Spring());
        inks.AddChild(new VxButton("Symbols", VxButton.Kind.Plain, 3, PickSymbol));
        col.AddChild(inks);
        Label hint = Vx.T("A color applies to what is typed after it.", Vx.Face.Body, 17f, Vx.Muted);
        col.AddChild(Vx.Pad(hint, 0f, 8f, 0f, 0f));
        col.AddChild(Vx.Gap(h: 30f));

        _looks.Clear();
        col.AddChild(VxPanel.Heading("Player colors", null, out _));
        col.AddChild(Colors_("Glow", "The lit parts of your armor", pants: false));
        col.AddChild(Vx.Gap(h: 12f));
        col.AddChild(Colors_("Details", "The painted parts of your armor", pants: true));
        Label team = Vx.T("In team modes everyone wears the team's color instead.", Vx.Face.Body, 17f, Vx.Muted);
        col.AddChild(Vx.Pad(team, 0f, 12f, 0f, 0f));
        col.AddChild(Vx.Gap(h: 30f));

        col.AddChild(VxPanel.Heading("Statistics", null, out _));
        _stats.Clear();
        foreach (VxSetting s in new[]
        {
            VxSetting.Toggle("Keep statistics about how I play", "cl_allow_uidtracking", ""),
            VxSetting.Toggle("Show my name with them", "cl_allow_uid2name", "").If("cl_allow_uidtracking"),
            VxSetting.Toggle("List me on leaderboards", "cl_allow_uidranking", "").If("cl_allow_uidtracking"),
        })
        {
            var row = new VxSettingRow(Host, s, _ => { }, () => { foreach (VxSettingRow r in _stats) r.Refresh(); }, 0f, 0f, 150f);
            _stats.Add(row);
            col.AddChild(row);
        }
        // ---- the models
        List<PlayerModelSelector.ModelEntry> models = Models();
        float room = Wide - SideW - 48f;
        int across = Mathf.Clamp((int)((room - 100f) / (TileW + TileGap)), 2, 6);
        float gridW = across * (TileW + TileGap) - TileGap + 84f, left = Mid(SideW + gridW);
        Area(Vx.Scroll(Vx.Pad(col, 48f, 30f, 36f, 24f)), left, SingleTop, null, Bottom, w: SideW, fill: Vx.Side);
        var grid = new GridContainer { Columns = across, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(TileGap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(TileGap));
        foreach (PlayerModelSelector.ModelEntry m in models)
        {
            VxItem tile = ModelTile(m, TileW, PictureH);
            _looks.Add(tile);
            grid.AddChild(tile);
        }
        var forge = new VxButton("Player Forge", VxButton.Kind.Primary, 2, () => Host.Go("forge"))
        {
            TooltipText = Localization.Tr("Design, preview and wear a custom character")
        };
        var side = Vx.Col(12f, forge, VxPanel.Heading("Player model", $"{models.Count} {Localization.Tr("models")}", out _), Vx.Scroll(Vx.Pad(grid, 0f, 0f, 0f, 24f)));
        Area(Vx.Pad(side, 36f, 30f, 36f, 0f), left + SideW, SingleTop, null, Bottom, w: gridW);
    }

    public override void _EnterTree() => MenuState.Cvars.Changed += OnCvar;

    public override void _ExitTree()
    {
        MenuState.Cvars.Changed -= OnCvar;
        if (_changed && VortexMenu.InMatch) MenuCommand.Run(DialogMultiplayerProfile.ApplyCommand);
        _changed = false;
    }

    private void OnCvar(string name)
    {
        if (name is not ("_cl_name" or "_cl_color" or "_cl_playermodel" or "_cl_playerskin")) return;
        _changed = true;
        if (Stale) return;
        _preview.QueueRedraw();
        foreach (VxItem x in _looks) x.QueueRedraw();
    }

    public override void PictureLoaded() { foreach (VxItem x in _looks) x.QueueRedraw(); }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", VortexMenu.InMatch ? "Back to the match" : "Home") };
    public override string Status() => Localization.Tr(VortexMenu.InMatch ? "Others see your changes when you close this page" : "Changes save as you make them");

    // ---------------------------------------------------------------------------------------------- painting

    private void PaintName(VxItem x)
    {
        string name = MenuState.Cvars.GetString("_cl_name");
        float at = Vx.F(14), cy = x.Size.Y * 0.5f;
        if (MenuColorCodes.Strip(name).Trim().Length == 0) name = "Player";
        foreach ((string text, Color ink) in MenuColorCodes.Segments(name, Vx.White))
        {
            if (at >= x.Size.X - Vx.F(20)) break;
            at += x.Put(at, cy, text, Vx.Face.Bold, 32f, ink, x.Size.X - at);
        }
    }

    private static void Swatch(VxItem x, Color ink, bool on)
    {
        float edge = Vx.F(4);
        x.DrawRect(x.Box.Grow(-edge), ink);
        if (on) Vx.Outline(x, x.Box, Vx.Frost, Vx.L(3));
        else if (x.Hot) Vx.Outline(x, x.Box, Vx.Light(0.5f), Vx.L(2));
    }

    private static int Packed => (int)MenuState.Cvars.GetFloat("_cl_color");

    private Control Colors_(string label, string what, bool pants)
    {
        HBoxContainer row = Vx.Row(1f);
        foreach (int v in Palette)
        {
            int value = v;
            (float r, float g, float b) = CsqcModelAppearance.ColormapPaletteColor(value, pants, 0f);
            var ink = new Color(r, g, b);
            var it = new VxItem(37f, 37f, x => Swatch(x, ink, (pants ? (Packed & 240) / 16 : Packed & 15) == value),
                () => VxServers.Save("_cl_color", VxSetting.Str(pants ? (Packed & 15) + value * 16 : (Packed & 240) + value)));
            _looks.Add(it);
            row.AddChild(it);
        }
        HBoxContainer head = Vx.Row(12f, Vx.T(label, Vx.Face.Semi, 20f), Vx.T(what, Vx.Face.Body, 17f, Vx.Muted));
        return Vx.Col(5f, head, row);
    }

    /// <summary>The models to choose from.</summary>
    internal static List<PlayerModelSelector.ModelEntry> Models()
    {
        List<PlayerModelSelector.ModelEntry> models = PlayerModelSelector.FindModels();
        // The Overkill models have no picture and share names; that mode hands them out by itself.
        string worn = MenuState.Cvars.GetString("_cl_playermodel");
        models.RemoveAll(m => m.Model.StartsWith("models/ok_player/") && m.Model != worn);
        return models;
    }

    /// <summary>One model's picture and name; pressing it puts the model on.</summary>
    internal static VxItem ModelTile(PlayerModelSelector.ModelEntry it, float w, float pictureH)
        => new(w, pictureH + CaptionH, x => PaintModel(x, it), () =>
        {
            VxServers.Save("_cl_playermodel", it.Model);
            VxServers.Save("_cl_playerskin", it.Skin);
        });

    private static void PaintModel(VxItem x, PlayerModelSelector.ModelEntry it)
    {
        bool on = MenuState.Cvars.GetString("_cl_playermodel") == it.Model && (int)MenuState.Cvars.GetFloat("_cl_playerskin") == int.Parse(it.Skin);
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap;
        x.DrawRect(new Rect2(0f, 0f, x.Size.X, top), Vx.Light(on ? 0.2f : x.Hot ? 0.15f : 0.07f));
        if (Vx.Later(it.ImageBase) is { } pic)
        {
            // Full-body pictures with room at the sides: fit the height.
            float k = (top - Vx.F(10)) / pic.GetHeight();
            Vector2 size = (pic.GetSize() * k).Round();
            x.DrawTextureRect(pic, new Rect2(new Vector2(Mathf.Round((x.Size.X - size.X) * 0.5f), Vx.F(10)), size), false, on || x.Hot ? Colors.White : new Color(0.82f, 0.82f, 0.82f));
        }
        Vx.Cut(x.GetCanvasItem(), new Rect2(0f, top, x.Size.X, cap), on ? Vx.Frost : x.Hot ? Vx.Light(0.26f) : new Color("1b212a"), Vx.F(11));
        x.Put(Vx.F(12), top + cap * 0.5f, it.Title, Vx.Face.Semi, 19f, on ? Vx.Ink : Vx.Frost, x.Size.X - Vx.F(24));
    }

    /// <summary>The symbols the game's font has (stars, faces, arrows), to put into a name.</summary>
    private void PickSymbol()
    {
        var panel = new VxPanel("Symbols", null, 0f, Vx.Solid);
        var grid = new GridContainer { Columns = MenuPickerMath.CharmapColumns, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(4));
        grid.AddThemeConstantOverride("v_separation", Vx.P(4));
        Control? first = null;
        for (int y = 0; y < MenuPickerMath.CharmapRows; y++)
            for (int c = 0; c < MenuPickerMath.CharmapColumns; c++)
            {
                string ch = MenuPickerMath.CharmapCellToChar(new PickerCell(c, y));
                if (ch.Length == 0) { grid.AddChild(Vx.Gap(42f, 42f)); continue; }
                var it = new VxItem(42f, 42f, x =>
                {
                    x.DrawRect(x.Box, Vx.Light(x.Hot ? 0.28f : 0.08f));
                    x.Put(0f, x.Size.Y * 0.5f, ch, Vx.Face.Body, 24f, Vx.Frost, x.Size.X, 0);
                }, () => _name.InsertAtCaret(ch));
                first ??= it;
                grid.AddChild(it);
            }
        panel.Body.AddChild(grid);
        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, new VxButton("Done", VxButton.Kind.Primary, 2, Host.CloseOverlay, 160f)), 0f, 18f, 0f, 0f));
        Host.Overlay(panel, first);
    }
}
