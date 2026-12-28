using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Common.Services;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Asked once, between the title screen and Home, of a player who has no name yet: the name, the player model and how
/// large the menus are. Everything on it can be left as it is, and all of it is in the menus later.
/// </summary>
public sealed partial class WelcomePage : VxPage
{
    public const string DoneCvar = "menu_welcome_done";
    private const float SideW = 560f, TileW = 164f, PictureH = 210f, TileGap = 12f, Split = 56f;
    private static readonly int[] Sizes = { 65, 75, 85 };

    public override string Shot => "friends";

    private CvarLineEdit _name = null!;
    private readonly List<VxItem> _looks = new();

    public static void RegisterDefaults(CvarService c)
        => c.Register(DoneCvar, "0", CvarFlags.Save, "1 once the first-start page (name, player model, menu size) has been shown");

    /// <summary>Whether this player still has to be asked. Someone who already has a name has been here before.</summary>
    public static bool Due => MenuState.Cvars.GetFloat(DoneCvar) == 0f && NoName;

    // A name of nothing but color codes is somebody's choice, so only an empty one counts.
    private static bool NoName => MenuState.Cvars.GetString("_cl_name").Trim().Length == 0;

    protected override void Build()
    {
        AddChild(new ColorRect { Color = Vx.A(Vx.Ink, 0.55f), MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f));

        VBoxContainer left = Vx.Col(0f, VxPanel.Heading("Your name", null, out _));
        _name = new CvarLineEdit("_cl_name") { PlaceholderText = Localization.Tr("Player"), MaxLength = 63, CustomMinimumSize = new Vector2(0f, Vx.F(48)), CaretBlink = true };
        _name.TextSubmitted += _ => Finish();
        First = _name;
        left.AddChild(_name);
        left.AddChild(Note("This is what other players see. Colors and symbols for it are on your profile page."));
        left.AddChild(Vx.Gap(h: 36f));

        left.AddChild(VxPanel.Heading("Menu size", null, out _));
        int at = System.Array.IndexOf(Sizes, (int)MenuState.Cvars.GetFloat(Vx.SizeCvar));
        left.AddChild(new VxSegment(new[] { "Small", "Medium", "Large" }, at, i => VxServers.Save(Vx.SizeCvar, Sizes[i].ToString()), stretch: true));
        left.AddChild(Note("Pick the one you can read comfortably. It changes nothing in a match."));
        left.AddChild(Vx.Gap(h: 24f));
        left.AddChild(new VxButton("Import from a Xonotic folder…", VxButton.Kind.Plain, 3, () => Host.Go("migrate")) { SizeFlagsHorizontal = SizeFlags.ShrinkBegin });
        left.AddChild(Vx.Spring());
        var go = new VxButton("Continue", VxButton.Kind.Primary, 1, Finish, SideW);
        left.AddChild(go);
        left.AddChild(Note("You can change all of this later: your name and model at the top right, the rest in Settings."));

        // ---- the models
        List<PlayerModelSelector.ModelEntry> models = ProfilePage.Models();
        int across = Mathf.Clamp((int)((Wide - SideW - Split - 200f) / (TileW + TileGap)), 2, 5);
        float gridW = across * (TileW + TileGap) - TileGap + 24f;
        var grid = new GridContainer { Columns = across, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(TileGap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(TileGap));
        _looks.Clear();
        foreach (PlayerModelSelector.ModelEntry m in models)
        {
            VxItem tile = ProfilePage.ModelTile(m, TileW, PictureH);
            _looks.Add(tile);
            grid.AddChild(tile);
        }
        VBoxContainer right = Vx.Col(0f, VxPanel.Heading("Player model", $"{models.Count} {Localization.Tr("models")}", out _), Vx.Scroll(grid));
        right.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        left.CustomMinimumSize = new Vector2(Vx.F(SideW), 0f);

        float w = SideW + Split + gridW, h = Mathf.Min(High - 120f, 900f), y = Mathf.Round((High - h) * 0.5f);
        VBoxContainer all = Vx.Col(0f,
            Vx.T("Welcome to Vortex Arena", Vx.Face.Display, 40f), Vx.Gap(h: 8f),
            Vx.T("Three things before you start.", Vx.Face.Body, 20f, Vx.ChipText), Vx.Gap(h: 32f));
        HBoxContainer row = Vx.Row(Split, left, right);
        row.SizeFlagsVertical = SizeFlags.ExpandFill;
        all.AddChild(row);
        Area(Vx.Pad(all, 48f, 40f, 48f, 40f), Mid(w + 96f), y, null, y, w: w + 96f, fill: Vx.Solid);
    }

    private static Control Note(string text) => Vx.Pad(Vx.T(text, Vx.Face.Body, 17f, Vx.Muted, wrap: true), 0f, 10f, 0f, 0f);

    public override void _EnterTree() => MenuState.Cvars.Changed += OnCvar;
    public override void _ExitTree() => MenuState.Cvars.Changed -= OnCvar;

    private void OnCvar(string name)
    {
        if (!Stale && name is "_cl_playermodel" or "_cl_playerskin") PictureLoaded();
    }

    public override void PictureLoaded() { foreach (VxItem x in _looks) if (IsInstanceValid(x)) x.QueueRedraw(); }

    private void Finish()
    {
        // An empty name would show as nothing at all in a match.
        if (NoName) VxServers.Save("_cl_name", "Player");
        VxServers.Save(DoneCvar, "1");
        MenuState.SaveUserConfig();
        Host.Go("home");
    }

    public override bool Back() { Finish(); return true; }
}
