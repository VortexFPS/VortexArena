using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Menu;
using VortexArena.Formats.Forge;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Picture cards: everything that can go into one slot of the character, to be seen before it is picked.</summary>
internal sealed partial class ForgePage
{
    private ForgeThumbs? _thumbs;
    private ForgeThumbs Thumbs
    {
        get
        {
            if (_thumbs == null)
                AddChild(_thumbs = new ForgeThumbs(Files));
            return _thumbs;
        }
    }

    private ForgePeople? _people;
    private ForgePeople People => _people ??= new(Files, _catalog);

    /// <summary>The folded parts of the panel that the player opened.</summary>
    private readonly HashSet<string> _unfolded = [];

    // What it is called to have nothing in a slot.
    private static string Nothing(string slot) =>
        slot switch
        {
            "Badge place" => "Chest",
            "Moves" => "Steady",
            "Stance" => "By movement",
            "Pattern" => "Plain",
            "Finish" => "Original",
            "Hair" => "Shaved",
            "Team coverage" => "Standard",
            _ when slot != "Badge" && ForgeCatalog.Signals.Contains(slot) => "Off",
            _ => "None",
        };

    /// <summary>What the design has in a slot, as the cards call it.</summary>
    private string WornTitle(string slot)
    {
        string id = _d.Parts.GetValueOrDefault(slot, "");
        var item = _catalog.Items.GetValueOrDefault(slot)?.FirstOrDefault(o => o[0] == id);
        return item == null ? Localization.Tr(Nothing(slot)) : Localization.Tr(People.Title(item));
    }

    // A person's clothes come in the colors of their picture: what the last piece was dyed stays with that one. Hair keeps
    // its color from style to style, unless the new one has strands of its own.
    private void PutOn(string slot, string id)
    {
        bool other = _d.Parts.GetValueOrDefault(slot, "") != id;
        _catalog.Select(_d, slot, id);
        if (other && _d.Human && (slot == "Hair" ? People.KeepColor.Contains(id) : slot != "Beard" && ForgePeople.Steps.Any(s => s != ForgePeople.Colors && ForgePeople.Slots(s).Contains(slot))))
            _d.Dye(slot, null);
    }

    /// <summary>Every item of a slot as a card with its picture, or as plain words where there is nothing to see. Pressing one
    /// wears it. Costumes and cruder pieces stay folded; what the body cannot wear is counted, not shown.</summary>
    private Control Choices(string slot, int across = 5)
    {
        var box = Vx.Col(8);
        var all = _catalog.Items.GetValueOrDefault(slot, []);
        var fitting = all.Where(o => _catalog.Fits(_d, slot, o[0])).ToList();
        string worn = _d.Parts.GetValueOrDefault(slot, "");
        fitting.RemoveAll(o => ForgeCatalog.Twin(o) && o[0] != worn);

        var now = Vx.Data(WornTitle(slot), Vx.Face.Semi, 19, Vx.Muted).Clip();
        var keep = new VxCheck("Lock", _d.Locked.Contains(slot), _ => Toggle(_d.Locked, slot))
        {
            TooltipText = Localization.Tr("Keep this when something is randomized or reset"),
        };
        box.AddChild(Vx.Row(12, Vx.T(Label(slot), Vx.Face.Bold, 22), now, keep));
        if (slot == "Skin" && _d.Human)
            // Those painted for this frame come first.
            fitting = [.. fitting.OrderByDescending(o => People.SkinFor(ForgePeople.Man(_d), o))];
        else if (_d.Human)
            fitting = [.. fitting.OrderBy(ForgeCatalog.Spare).ThenByDescending(o => ForgeCatalog.CutFor(_d, o[0]))];

        string fold = "more " + slot;
        bool Aside(string[] o) => o[0] != worn && (slot == "Skin" ? _d.Human && !People.SkinFor(ForgePeople.Man(_d), o) : ForgeCatalog.Spare(o));
        int aside = fitting.Count(Aside);
        bool open = _unfolded.Contains(fold);
        var shown = open ? fitting : fitting.Where(o => !Aside(o)).ToList();
        if (!_catalog.Needs(_d, slot))
            shown.Insert(0, ["", Nothing(slot)]);

        bool pictures = fitting.Any(o => Thumbs.Has(ForgeThumbs.Name(slot, o[0])));
        var grid = Grid(pictures ? across : Math.Min(across, 3));
        foreach (var item in shown)
        {
            string id = item[0];
            string title = Localization.Tr(id == "" ? item[1] : People.Title(item));
            grid.AddChild(
                Card(
                    title,
                    pictures ? id == "" ? "" : ForgeThumbs.Name(slot, id) : null,
                    pictures ? Tall(across) : 42,
                    () => _d.Parts.GetValueOrDefault(slot, "") == id,
                    () => Edit(() => PutOn(slot, id))
                )
            );
        }
        // "None" alone is no choice.
        grid.Visible = fitting.Count > 0;
        box.AddChild(grid);
        if (aside > 0)
            box.AddChild(Fold(fold, slot == "Skin" ? "More skins" : "More styles", aside));
        if (all.Count > fitting.Count && !_d.Human)
            box.AddChild(
                Vx.Data(
                    string.Format(Localization.Tr("{0} more are made for another body or need a bare face."), all.Count - fitting.Count),
                    Vx.Face.Body,
                    17,
                    Vx.Muted,
                    true
                )
            );
        return box;
    }

    /// <summary>How tall a card is, this many across, for its picture to be square (a lower one loses the top of the head) with
    /// a line of text below it. Before the first layout the panel has no width yet, and its usual one is taken.</summary>
    private float Tall(int across)
    {
        float wide = _scroll.Size.X > Vx.F(200) ? _scroll.Size.X / Vx.S - 20 : 690;
        return (wide - 8 * (across - 1)) / across + 26;
    }

    private static GridContainer Grid(int across)
    {
        var grid = new GridContainer { Columns = across, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", Vx.P(8));
        grid.AddThemeConstantOverride("v_separation", Vx.P(8));
        return grid;
    }

    /// <summary>One thing to pick.</summary>
    /// <param name="picture">Name of its picture; empty for a card of the same size that stands for nothing, null for a
    /// low card with words alone.</param>
    private VxItem Card(string title, string? picture, float height, Func<bool> active, Action pick) =>
        Expand(
            new VxItem(
                0,
                height,
                x =>
                {
                    bool on = active();
                    x.DrawRect(x.Box, on ? Vx.A(Vx.Blue, .24f) : x.Hot ? Vx.Light(.2f) : Vx.Fill);
                    Color ink = on ? Vx.Cyan : Vx.Frost;
                    if (picture == null)
                    {
                        if (on)
                            x.DrawRect(new Rect2(0, 0, Vx.F(4), x.Size.Y), Vx.Cyan);
                        x.Put(Vx.F(13), x.Size.Y / 2, title, Vx.Face.Semi, 19, ink, x.Size.X - Vx.F(20));
                        return;
                    }
                    float line = Vx.F(26);
                    var room = new Rect2(0, 0, x.Size.X, x.Size.Y - line);
                    if (picture == "")
                    {
                        // A ring with a bar through it.
                        var middle = room.GetCenter();
                        float r = Vx.F(17);
                        x.DrawArc(middle, r, 0, Mathf.Tau, 40, Vx.A(Vx.Muted, .7f), Vx.L(2.5f), true);
                        x.DrawLine(middle + new Vector2(-.7f, .7f) * r, middle + new Vector2(.7f, -.7f) * r, Vx.A(Vx.Muted, .7f), Vx.L(2.5f), true);
                    }
                    else if (Thumbs.Get(picture, x) is { } image)
                        x.Cover(image, room);
                    x.Put(Vx.F(5), x.Size.Y - line / 2, title, Vx.Face.Semi, 16, ink, x.Size.X - Vx.F(10), 0);
                    if (on)
                        Vx.Outline(x, x.Box, Vx.Cyan, Vx.L(2));
                },
                pick
            )
            {
                TooltipText = title,
            }
        );

    /// <summary>A line that opens and closes a part of the panel.</summary>
    private VxItem Fold(string key, string title, int count = 0) =>
        new(
            0,
            36,
            x =>
            {
                bool open = _unfolded.Contains(key);
                x.DrawRect(x.Box, x.Hot ? Vx.Light(.16f) : Vx.Light(.05f));
                Vx.Chevron(x, new(Vx.F(17), x.Size.Y / 2), Vx.F(9), open ? 2 : 1, Vx.Muted);
                string text = Localization.Tr(title) + (count > 0 ? $"  ({count})" : "");
                x.Put(Vx.F(34), x.Size.Y / 2, text, Vx.Face.Semi, 18, x.Hot ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(40));
            },
            () =>
            {
                Toggle(_unfolded, key);
                RenderPanel();
            }
        );
}
