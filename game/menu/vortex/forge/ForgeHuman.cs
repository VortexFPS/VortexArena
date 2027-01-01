using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Menu;
using VortexArena.Formats.Forge;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Making a person from nothing, in steps. Each one starts with pictures of finished things to like one of, then
/// has the few sliders and colors that matter for it; the finer ones are folded below.</summary>
internal sealed partial class ForgePage
{
    /// <summary>In the order in which the page shows them: the texts of <see cref="ForgePeople.Steps"/>.</summary>
    private static readonly string[] HumanSteps = ["Body", "Face", "Hair", "Outfit", "Gear", "Colors"];

    // Which slot is open in the steps that show one at a time, and which color is being changed.
    private readonly Dictionary<string, string> _openSlot = new() { ["Outfit"] = "Top", ["Gear"] = "Hat", ["Colors"] = "Top" };
    private bool _shapeOnly;
    private string _framed = "";

    /// <summary>Cards that show whether the sliders still are as they were made: drawn again when one moves.</summary>
    private readonly List<VxItem> _readyCards = [];

    private void FillHuman(VBoxContainer col, string step)
    {
        _readyCards.Clear();
        if (!_d.Human || _import != null)
        {
            col.AddChild(Vx.T("Start from an everyday person. Everything about them can be changed.", Vx.Face.Body, 20, Vx.Muted, true));
            foreach (bool man in new[] { false, true })
                col.AddChild(Button(man ? "Masculine" : "Feminine", () => Preset(_catalog.Everyday(man)), true, 2));
            return;
        }
        LookAt(step is ForgePeople.Gear ? _openSlot[step] : step is ForgePeople.Outfit && _openSlot[step] == "Shoes" ? "Shoes" : step);
        switch (step)
        {
            case ForgePeople.Body:
                col.AddChild(
                    new VxSegment(["Feminine", "Masculine"], ForgePeople.Man(_d) ? 1 : 0, i => Edit(() => People.Frame(_d, i == 1)), true)
                );
                col.AddChild(Title("BUILD"));
                col.AddChild(ReadyCards(step, 6, 168));
                Dials(col, step);
                col.AddChild(Title("SKIN"));
                col.AddChild(Swatch("Skin", ForgePeople.SkinTones));
                col.AddChild(Choices("Skin", 5));
                col.AddChild(Title("BEARING"));
                col.AddChild(Choices("Moves"));
                col.AddChild(Choices("Stance"));
                break;
            case ForgePeople.Face:
                col.AddChild(Title("FACES"));
                col.AddChild(
                    new VxCheck("Only the shape: keep my skin, eyes and hair", _shapeOnly, on =>
                    {
                        _shapeOnly = on;
                        foreach (var card in _readyCards)
                            card.QueueRedraw();
                    })
                );
                col.AddChild(ReadyCards(step, 5, Tall(5)));
                Dials(col, step);
                col.AddChild(Title("EYES"));
                col.AddChild(EyeRow());
                col.AddChild(Choices("Brows", 5));
                col.AddChild(Choices("Lashes", 5));
                col.AddChild(Title("DETAILS"));
                col.AddChild(Choices("Markings", 5));
                col.AddChild(Choices("Teeth", 3));
                break;
            case ForgePeople.Hair:
                col.AddChild(Title("HAIR COLOR"));
                col.AddChild(Swatch("Hair", ForgePeople.HairColors));
                if (_d.Colors.ContainsKey("Hair") && People.KeepColor.Contains(_d.Pick("Hair")))
                    col.AddChild(Vx.T("This style has strands of its own color and looks best in its own color, the first box.", Vx.Face.Body, 17, Vx.Muted, true));
                col.AddChild(Choices("Hair"));
                col.AddChild(Choices("Beard"));
                if (_d.Pick("Beard") != "")
                    col.AddChild(Swatch("Beard", ForgePeople.HairColors));
                break;
            case ForgePeople.Outfit:
                col.AddChild(Title("SETS"));
                col.AddChild(ReadyCards(step, 4, Tall(4)));
                col.AddChild(Title("PIECE BY PIECE"));
                OneSlot(col, step, 4);
                break;
            case ForgePeople.Gear:
                OneSlot(col, step, 5);
                break;
            case ForgePeople.Colors:
                FillColors(col);
                break;
        }
    }

    // Brings what is being changed into view, once: from then on the camera is the player's.
    private void LookAt(string what)
    {
        if (_framed == what)
            return;
        _framed = what;
        var (yaw, y, span) = what switch
        {
            "Face" or "Glasses" or "Visor" or "Mask" or "Earrings" or "Neck" => (what == "Earrings" ? 55f : 18f, 31.5f, 24f),
            "Hair" or "Hat" or "Horns" or "Ear gear" => (30f, 31f, 30f),
            "Gloves" or "Wrist" => (50f, 6f, 40f),
            "Cyber arm" => (20f, 12f, 48f),
            "Knee pads" or "Cyber legs" => (25f, -6f, 48f),
            "Shoes" => (40f, -15f, 32f),
            "Back" or "Belt kit" => (205f, 14f, 54f),
            "Wings" or "Tail" => (205f, 7f, 84f),
            _ => (20f, 7f, 76f),
        };
        _stage.Look(yaw);
        _stage.FocusOn(y, span);
    }

    private Control ReadyCards(string step, int across, float height)
    {
        bool man = ForgePeople.Man(_d);
        var grid = Grid(across);
        string group = step switch { ForgePeople.Body => "Bodies", ForgePeople.Face => "Faces", _ => "Outfits" };
        foreach (var ready in People.Ready(step).Where(r => r.Man == man))
        {
            var card = Card(
                Localization.Tr(ready.Name),
                ForgeThumbs.Name(group, (man ? "m_" : "f_") + ready.Name),
                height,
                () => People.Wears(_d, step, ready, _shapeOnly && step == ForgePeople.Face),
                () => Edit(() => People.Wear(_d, step, ready, _shapeOnly && step == ForgePeople.Face))
            );
            _readyCards.Add(card);
            grid.AddChild(card);
        }
        return grid;
    }

    // ---- sliders ------------------------------------------------------------------------------------------

    private void Dials(VBoxContainer col, string step)
    {
        var (main, fine) = ForgePeople.Sliders(step);
        foreach (string key in main)
            col.AddChild(Dial(key));
        string fold = "fine " + step;
        col.AddChild(Fold(fold, "Fine-tune"));
        if (_unfolded.Contains(fold))
            foreach (string key in fine)
                col.AddChild(Dial(key));
    }

    private Control Dial(string key)
    {
        var (name, low, high) = ForgePeople.Words(key);
        int v = _d.Shape.GetValueOrDefault(key);
        var slider = Expand(
            new HSlider
            {
                MinValue = key == "Age" ? 0 : -100,
                MaxValue = 100,
                Step = 1,
                Value = v,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            }
        );
        string Number(int n) => key == "Age" ? (20 + n / 2).ToString() : n.ToString("+0;-0;0");
        var label = Vx.T(name, Vx.Face.Semi, 20);
        label.CustomMinimumSize = new(Vx.F(104), 0);
        var from = Vx.T(low, Vx.Face.Medium, 16, Vx.Muted);
        from.CustomMinimumSize = new(Vx.F(72), 0);
        from.HorizontalAlignment = HorizontalAlignment.Right;
        var to = Vx.T(high, Vx.Face.Medium, 16, Vx.Muted);
        to.CustomMinimumSize = new(Vx.F(74), 0);
        // The value, and the way back to the middle.
        int normal = _catalog.Everyday(ForgePeople.Man(_d)).Shape.GetValueOrDefault(key);
        var number = new VxItem(
            46,
            30,
            x =>
            {
                int n = (int)slider.Value;
                if (x.Hot)
                    x.DrawRect(x.Box, Vx.Light(.2f));
                x.Put(0, x.Size.Y / 2, Number(n), Vx.Face.Bold, 18, n == normal ? Vx.Muted : Vx.Cyan, x.Size.X, 0);
            },
            () => slider.Value = normal
        )
        {
            TooltipText = Localization.Tr("Back to normal"),
        };
        bool captured = false,
            drag = false;
        slider.DragStarted += () => drag = true;
        slider.DragEnded += _ => drag = captured = false;
        slider.ValueChanged += value =>
        {
            if (!captured)
            {
                _past.Push(_d.Copy());
                _future.Clear();
                captured = drag;
            }
            _d.Shape[key] = (int)value;
            number.QueueRedraw();
            foreach (var card in _readyCards)
                card.QueueRedraw();
            _pending = true;
        };
        return Vx.Row(8, label, from, slider, to, number);
    }

    // ---- colors -------------------------------------------------------------------------------------------

    /// <summary>Ready colors for one thing, the way back to its own, and a mixer for any other.</summary>
    private Control Swatch(string key, IEnumerable<(string Name, string Hex)> colors)
    {
        var flow = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        flow.AddThemeConstantOverride("h_separation", Vx.P(2));
        flow.AddThemeConstantOverride("v_separation", Vx.P(4));
        var own = Chip("", () => !_d.Colors.ContainsKey(key), () => Edit(() => _d.Dye(key, null)));
        own.TooltipText = Localization.Tr("Its own color");
        flow.AddChild(own);
        foreach (var (name, hex) in colors)
        {
            var chip = Chip(hex, () => _d.Colors.GetValueOrDefault(key) == hex, () => Edit(() => _d.Dye(key, hex)));
            chip.TooltipText = Localization.Tr(name);
            flow.AddChild(chip);
        }
        flow.AddChild(Vx.Gap(4));
        flow.AddChild(Mixer(key));
        return flow;
    }

    private ColorPickerButton Mixer(string key)
    {
        var pick = new ColorPickerButton
        {
            Color = new Color(_d.Colors.GetValueOrDefault(key, "8899aa")),
            EditAlpha = false,
            CustomMinimumSize = new(Vx.F(52), Vx.F(31)),
            TooltipText = Localization.Tr("Any color you like"),
        };
        // All of the button is the color, with a rim that says it can be pressed.
        foreach (string state in new[] { "normal", "hover", "pressed", "hover_pressed", "focus" })
        {
            var rim = new StyleBoxFlat { BorderColor = Vx.A(Vx.Frost, state == "normal" ? .45f : 1), DrawCenter = false };
            rim.SetBorderWidthAll(Math.Max(1, Vx.P(2)));
            rim.SetContentMarginAll(Vx.F(5));
            pick.AddThemeStyleboxOverride(state, rim);
        }
        // One step back undoes the whole visit to the picker, not one shade on the way.
        bool fresh = true;
        pick.Pressed += () => fresh = true;
        pick.ColorChanged += c =>
        {
            if (fresh)
                Edit(() => _d.Dye(key, c.ToHtml(false)), false);
            else
                _d.Dye(key, c.ToHtml(false));
            _pending = true;
            fresh = false;
        };
        return pick;
    }

    private Control EyeRow()
    {
        var flow = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        flow.AddThemeConstantOverride("h_separation", Vx.P(2));
        foreach (var (id, hex) in ForgePeople.Eyes)
        {
            var chip = Chip(
                hex,
                () => _d.Pick("Iris") == id && !_d.Colors.ContainsKey("Iris"),
                () =>
                    Edit(() =>
                    {
                        _catalog.Select(_d, "Iris", id);
                        _d.Dye("Iris", null);
                    })
            );
            chip.TooltipText = Localization.Tr(People.Title([id, id]));
            flow.AddChild(chip);
        }
        flow.AddChild(Vx.Gap(4));
        flow.AddChild(Mixer("Iris"));
        flow.AddChild(Vx.Gap(8));
        flow.AddChild(new VxCheck("Lock", _d.Locked.Contains("Iris"), _ => Toggle(_d.Locked, "Iris")));
        return flow;
    }

    private static IEnumerable<(string, string)> ClothColors => ForgePeople.Cloth.Select(c => ("#" + c, c));

    // ---- one slot at a time ---------------------------------------------------------------------------------

    /// <summary>A tile for each place something can be worn, with what is there now; below them the choices for one.</summary>
    private void OneSlot(VBoxContainer col, string step, int across)
    {
        string[] slots = [.. ForgePeople.Slots(step).Where(Available)];
        string open = slots.Contains(_openSlot[step]) ? _openSlot[step] : slots[0];
        var grid = Grid(across);
        foreach (string slot in slots)
        {
            string id = _d.Pick(slot);
            grid.AddChild(
                Expand(
                    new VxItem(
                        0,
                        70,
                        x =>
                        {
                            bool on = open == slot;
                            x.DrawRect(x.Box, on ? Vx.A(Vx.Blue, .3f) : x.Hot ? Vx.Light(.2f) : Vx.Fill);
                            var picture = new Rect2(Mathf.Round((x.Size.X - Vx.F(46)) / 2), Vx.F(1), Vx.F(46), Vx.F(46));
                            if (id != "" && Thumbs.Get(ForgeThumbs.Name(slot, id), x) is { } image)
                                x.Cover(image, picture);
                            else
                                x.DrawRect(new Rect2(picture.GetCenter() - new Vector2(Vx.F(7), Vx.L(1)), Vx.F(14), Vx.L(2)), Vx.A(Vx.Muted, .6f));
                            x.Put(Vx.F(3), x.Size.Y - Vx.F(13), Localization.Tr(Label(slot)), Vx.Face.Semi, 16, on ? Vx.Cyan : id != "" ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(6), 0);
                            if (on)
                                x.DrawRect(new Rect2(0, x.Size.Y - Vx.L(3), x.Size.X, Vx.L(3)), Vx.Cyan);
                        },
                        () =>
                        {
                            _openSlot[step] = slot;
                            RenderPanel();
                        }
                    )
                    {
                        TooltipText = Localization.Tr(Label(slot)) + ": " + WornTitle(slot),
                    }
                )
            );
        }
        col.AddChild(grid);
        col.AddChild(Vx.Rule());
        col.AddChild(Choices(open));
        if (_d.Pick(open) != "")
            col.AddChild(Swatch(open, ClothColors));
    }

    // ---- the last step --------------------------------------------------------------------------------------

    private void FillColors(VBoxContainer col)
    {
        col.AddChild(Title("EVERYTHING WORN"));
        col.AddChild(
            Vx.T("Pick a row to color it. Team gives it the player's color, Show hides it without losing it.", Vx.Face.Body, 17, Vx.Muted, true)
        );
        string[] keys = [.. new[] { "Skin", "Hair" }.Concat(Worn()).Concat(["Trim", "Lights"]).Distinct().Where(k => k is not ("Panels" or "Team coverage"))];
        foreach (string key in keys)
        {
            bool open = _openSlot["Colors"] == key;
            var row = Expand(
                new VxItem(
                    0,
                    38,
                    x =>
                    {
                        x.DrawRect(x.Box, open ? Vx.A(Vx.Blue, .24f) : x.Hot ? Vx.Light(.2f) : Vx.Fill);
                        var box = new Rect2(Vx.F(9), Vx.F(8), Vx.F(22), x.Size.Y - Vx.F(16));
                        if (_d.Colors.TryGetValue(key, out string? hex))
                            x.DrawRect(box, new Color(hex));
                        else
                            Vx.Outline(x, box, Vx.Muted, Vx.L(1.5f));
                        x.Put(Vx.F(42), x.Size.Y / 2, Localization.Tr(Label(key)), Vx.Face.Semi, 19, open ? Vx.Cyan : _d.Hidden.Contains(key) ? Vx.Muted : Vx.Frost, x.Size.X - Vx.F(48));
                    },
                    () =>
                    {
                        _openSlot["Colors"] = open ? "" : key;
                        RenderPanel();
                    }
                )
            );
            bool item = _catalog.Items.ContainsKey(key) && key != "Lights";
            var team = new VxCheck("Team", _d.Team.Contains(key), _ => Edit(() => Toggle(_d.Team, key))) { Visible = item };
            var show = new VxCheck("Show", !_d.Hidden.Contains(key), _ => Edit(() => Toggle(_d.Hidden, key)))
            {
                Visible = item && !_catalog.Needs(_d, key),
            };
            // Hidden ones keep their width, so that the boxes stand in columns.
            col.AddChild(Vx.Row(10, row, Slot(team), Slot(show)));
            if (open)
                col.AddChild(
                    Swatch(key, key is "Skin" ? ForgePeople.SkinTones : key is "Hair" or "Brows" or "Beard" or "Lashes" ? ForgePeople.HairColors : ClothColors)
                );
        }
        col.AddChild(Title("CLOTH"));
        col.AddChild(Choices("Pattern", 3));
        col.AddChild(Choices("Finish", 3));
    }

    private static Control Slot(VxCheck check)
    {
        var place = new Control { CustomMinimumSize = new(Vx.F(76), check.CustomMinimumSize.Y), MouseFilter = MouseFilterEnum.Ignore, SizeFlagsVertical = SizeFlags.ShrinkCenter };
        check.Size = check.CustomMinimumSize;
        place.AddChild(check);
        return place;
    }
}
