using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Forge;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The steps of the workshop: what they are, what each one offers, and where the camera looks meanwhile.</summary>
internal sealed partial class ForgePage
{
    private readonly Dictionary<string, Texture2D> _portraits = [];

    private Texture2D? Portrait(string title)
    {
        if (_portraits.TryGetValue(title, out var tex))
            return tex;
        string path = "forge/portraits/" + title.ToLowerInvariant().Replace(' ', '_') + ".webp";
        if (!Files.Exists(path))
            return null;
        using var image = new Image();
        if (image.LoadWebpFromBuffer(Files.ReadBytes(path)) != Error.Ok)
            return null;
        image.GenerateMipmaps();
        return _portraits[title] = ImageTexture.CreateFromImage(image);
    }

    // ------------------------------------------------------------------------------------------------- the steps

    private const string Characters = "Character",
        Paint = "Colors",
        Armor = "Armor",
        Gear = "Gear",
        HatCape = "Hat & cape",
        TeamLook = "Team look",
        BodyPose = "Body & pose",
        Layers = "Layers",
        FullSet = "Full set";

    /// <summary>What players come for first: pick somebody, recolor, swap the helmet.</summary>
    private static readonly string[] CharacterSteps = [Characters, Paint, Armor, Gear, HatCape, TeamLook, BodyPose],
        ImportSteps = [Layers, Paint, Gear, HatCape, TeamLook, BodyPose];

    /// <summary>The design is a person of the player's own making, not one of the characters.</summary>
    private bool Person => _d.Human && _import == null;

    private string[] Steps =>
        _import != null ? ImportSteps
        : Person ? [.. HumanSteps, HatCape, TeamLook]
        : CharacterSteps;

    private string _wanted = "";
    private string Step => Steps.Contains(_wanted) ? _wanted : Steps[0];

    /// <summary>The step is one of those the person creator fills.</summary>
    private bool Personal => Person && HumanSteps.Contains(Step);

    // The piece being chosen in the steps that have one page per piece.
    private string _piece = "Helmet";
    private readonly HashSet<string> _more = [];
    private readonly Dictionary<string, int> _style = [];
    private bool _onlyWorn,
        _newColors = true;

    // The finder of the character step.
    private int _group;
    private string _search = "";

    private static string About(string step, bool person) =>
        (step, person) switch
        {
            (Characters, _) => "Pick who you want to play. Everything about them can be changed in the next steps.",
            (Paint, false) => "One click recolors the whole outfit. Fine-tune single parts below.",
            (Armor, _) => "Choose a part, then a piece for it. Pieces of different outfits fit together.",
            (Gear, false) => "Visors, packs, wings and tails on top of the outfit.",
            (HatCape, _) => "Worn over whichever character you play, and not saved into this one. Others see them in matches.",
            (TeamLook, _) => "How much of you takes the team's color, seen here in the color you pick.",
            (BodyPose, _) => "The build of the body, and how you stand and move.",
            (Layers, _) => "The surfaces of your model. Hide what you do not need.",
            ("Body", _) => "Build, height and age, and how you stand and move.",
            ("Face", _) => "Features, skin and eyes.",
            ("Hair", _) => "Hair and beard.",
            ("Outfit", _) => "Clothes and shoes. A full set replaces the top and the bottom.",
            (Gear, true) => "Hats, glasses, gloves and everything else you can carry.",
            (Paint, true) => "The colors of everything you wear.",
            _ => "",
        };

    /// <summary>What the step is set to now, for the list of steps.</summary>
    private string Summary(string step)
    {
        string Named(string slot) =>
            _d.Pick(slot) is { Length: > 0 } id
                ? _catalog.Items.GetValueOrDefault(slot)?.Find(o => o[0] == id)?[1] ?? ""
                : "";
        string Join(IEnumerable<string> names) => string.Join(", ", names.Where(n => n != ""));
        string text = step switch
        {
            Characters => OriginName + (Same(_d, Origin) ? "" : ", " + Localization.Tr("edited")),
            Paint when !_d.Human =>
                Painted(Origin) ? Localization.Tr("Original")
                : ForgeCatalog.Schemes.FirstOrDefault(s => Painted(s.Colors)).Name ?? Localization.Tr("Your own"),
            Armor => Join(new[] { Named("Helmet"), Named("Chest") }.Distinct()),
            Gear => Join(Pieces(Gear).Select(Named)),
            HatCape => Join(
                [
                    Localization.Tr(PlayerCosmetics.Hats.FirstOrDefault(h => h.Id == HatNow)?.Name ?? ""),
                    Localization.Tr(PlayerCosmetics.Capes.FirstOrDefault(c => c.Id == CapeNow)?.Name ?? ""),
                ]
            ),
            TeamLook => _import != null ? "" : Localization.Tr(Covered),
            BodyPose when _import == null => Join(
                [Localization.Tr(_d.Pick("Body") == "female" ? "Female" : "Male"), Named("Stance")]
            ),
            _ => "",
        };
        return text != "" ? text
            : Localization.Tr(step switch
            {
                Gear or HatCape => "None",
                Layers => "Show and hide",
                TeamLook => "Team colors",
                BodyPose => "Build and stance",
                "Body" => "Build and age",
                "Face" => "Features and eyes",
                "Hair" => "Hair and beard",
                "Outfit" => "Clothes and shoes",
                Paint => "Paint and pattern",
                _ => "",
            });
    }

    private static byte HatNow => PlayerCosmetics.HatId(MenuState.Cvars.GetString(PlayerCosmetics.HatCvar));
    private static byte CapeNow => PlayerCosmetics.CapeId(MenuState.Cvars.GetString(PlayerCosmetics.CapeCvar));

    /// <summary>The slots that have a page of their own in a step.</summary>
    private string[] Pieces(string step) =>
        step == Armor
            ? [.. ForgeKit.Slots.Append("Undersuit").Where(Available)]
            : [.. _catalog.Sections["Equipment"].Concat(_catalog.Sections["Fantasy"]).Where(Available)];

    /// <summary>The slots a step is about: what its Reset and Shuffle change.</summary>
    private string[] Slots =>
        Step switch
        {
            Armor => ["Undersuit", .. ForgeKit.Slots],
            Gear => [.. _catalog.Sections["Equipment"], .. _catalog.Sections["Fantasy"]],
            TeamLook =>
            [
                .. _catalog.Items.ContainsKey("Team coverage") ? ["Team coverage"] : Array.Empty<string>(),
                .. _catalog.Sections["Team"].Where(s => s != "Team coverage"),
            ],
            BodyPose => ["Stance", "Moves"],
            Paint => ["Pattern", "Finish"],
            "Body" => _catalog.Sections["Body"],
            "Face" => [.. _catalog.Sections["Face & hair"].Except(["Hair", "Beard"])],
            "Hair" => ["Hair", "Beard"],
            "Outfit" => _catalog.Sections["Outfit"],
            _ => [],
        };

    private string[] Sliders =>
        Step switch
        {
            BodyPose => ["Width", "Bulk", "Waist", "Thighs", "Helmet size"],
            "Body" => ForgeCatalog.Physique,
            "Face" => ForgeCatalog.Face,
            Armor => ["Wear", "Seed"],
            TeamLook when _d.Pick("Badge") == "Number" => ["Number"],
            _ => [],
        };

    private string[] Styles =>
        _import != null ? []
        : Step switch
        {
            Gear => ["Any gear", "Minimal", "Layered", "Fighter", "Animal", "Robot", "Winged"],
            _ => [],
        };

    // What the page calls a slot, a color or a slider; designs keep the older name.
    private static string Label(string slot) =>
        slot switch
        {
            "Badge" => "Emblem",
            "Badge place" => "Emblem on",
            "Markings" => "Face paint",
            "Coat" => "Main color",
            "Trim" => "Second color",
            "Accent" => "Accents",
            "Webbing" => "Straps",
            "Iris" => "Eyes",
            "Moves" => "Movement",
            "Wear" => "Battle wear",
            "Seed" => "Scratches",
            "Team coverage" => "Coverage",
            "Accents" => "Team accents",
            "Ear gear" => "Ears",
            "Belt kit" => "Belt",
            _ => slot,
        };

    private bool Available(string slot) =>
        slot switch
        {
            "Hair"
            or "Brows"
            or "Lashes"
            or "Beard"
            or "Teeth"
            or "Iris"
            or "Skin"
            or "Suit"
            or "Top"
            or "Bottom"
            or "Under top"
            or "Under bottom"
            or "Socks"
            or "Shoes"
            or "Gloves"
            or "Hat"
            or "Glasses"
            or "Horns"
            or "Earrings"
            or "Neck"
            or "Wrist"
            or "Knee pads"
            or "Cyber arm"
            or "Cyber legs" => _d.Human && _import == null,
            "Markings" => _import == null && (_d.Human || _catalog.Bare(_d)),
            "Badge place" => _import == null && !_d.Human && _d.Pick("Badge") is not ("" or "Number"),
            "Undersuit" => !_d.Human && _import == null,
            _ when ForgeKit.Slots.Contains(slot) => !_d.Human && _import == null,
            _ when ForgeKit.Extras.Contains(slot) => _catalog.Items[slot].Any(o => _catalog.Fits(_d, slot, o[0])),
            _ => true,
        };

    /// <summary>The character a design was made from: the one of its name, or the one it shares most with.</summary>
    private string OriginName =>
        _catalog.Roster.ContainsKey(_d.Name) || _d.Name == ForgeCatalog.HighVis
            ? _d.Name
            : _catalog.Roster.Keys.MaxBy(name =>
            {
                var p = _catalog.Presets[name];
                return (p.Pick("Body") == _d.Pick("Body") ? 3 : 0)
                    + p.Parts.Count(kv => _d.Parts.GetValueOrDefault(kv.Key) == kv.Value)
                    + p.Colors.Count(kv => _d.Colors.GetValueOrDefault(kv.Key) == kv.Value);
            })!;

    private ForgeDesign Origin =>
        _d.Human ? _catalog.Everyday(_d.Amount("Build") > 0) : _catalog.Presets[OriginName];

    /// <summary>Whether two designs look the same. Locks are a tool of the page, and a slider at zero is none.</summary>
    private static bool Same(ForgeDesign a, ForgeDesign b)
    {
        static bool Alike<T>(Dictionary<string, T> x, Dictionary<string, T> y, T none)
            where T : notnull =>
            x.Keys.Union(y.Keys).All(k => x.GetValueOrDefault(k, none).Equals(y.GetValueOrDefault(k, none)));
        return Alike(a.Parts, b.Parts, "")
            && Alike(a.Colors, b.Colors, "")
            && Alike(a.Shape, b.Shape, 0)
            && a.Team.SetEquals(b.Team)
            && a.Hidden.SetEquals(b.Hidden);
    }

    private bool Painted(ForgeDesign d) => _d.Colors.Count == d.Colors.Count && !_d.Colors.Except(d.Colors).Any();

    private bool Painted(string[] colors) =>
        colors.Zip(ForgeCatalog.Schemed).All(c => _d.Colors.GetValueOrDefault(c.Second) == c.First);

    // ------------------------------------------------------------------------------------------------ the camera

    /// <summary>Turn to whatever this slot or step is about: degrees, height, and how much of the figure is seen.</summary>
    private void Aim(string what)
    {
        (float yaw, float y, float span) = what switch
        {
            "Helmet" or "Visor" or "Mask" or "Glasses" or "Face" or "Markings" => (18, 32, 27),
            "Hair" or "Hat" or "Ear gear" or "Horns" or "Earrings" => (28, 33, 30),
            "Neck" => (12, 27, 26),
            "Chest" => (16, 20, 38),
            "Shoulders" => (30, 24, 40),
            "Arms" => (48, 17, 42),
            "Gauntlets" or "Gloves" or "Wrist" => (52, 8, 36),
            "Waist" => (14, 8, 34),
            "Thighs" => (18, 1, 38),
            "Knees" or "Knee pads" => (22, -7, 32),
            "Shins" => (26, -12, 32),
            "Boots" or "Shoes" or "Socks" => (34, -17, 28),
            "Back" => (152, 20, 48),
            "Belt kit" => (150, 8, 42),
            "Tail" => (140, 2, 62),
            "Wings" => (158, 12, 92),
            "Cape" => (150, 7, 80),
            _ => (20, 7, 76),
        };
        if (Person && span <= 30 && y > 20)
            y -= 2.5f; // a person is not as tall as a helmet
        _stage.Glide(yaw, y, span);
    }

    private void ShowStep() =>
        Aim(
            Step switch
            {
                Armor or Gear when !Personal => _piece,
                "Face" or "Hair" => Step,
                HatCape when HatNow != 0 || CapeNow == 0 => "Hat",
                HatCape => "Cape",
                _ => "",
            }
        );

    /// <summary>Go to a step, or to one piece of it.</summary>
    private void Open(string step, string? piece = null)
    {
        if (_lentTeam && step != TeamLook)
            SetTeam("");
        _wanted = step;
        if (piece != null)
            _piece = piece;
        if (Step is Armor or Gear && !Personal && _piece != FullSet && !Pieces(Step).Contains(_piece))
            _piece = Pieces(Step).FirstOrDefault("");
        // Without a team there would be nothing to see.
        if (Step == TeamLook && _team == "")
        {
            SetTeam("3270ff");
            _lentTeam = true;
        }
        RenderPanel();
        _scroll.ScrollVertical = 0;
        ShowStep();
    }

    private void Turn(int by)
    {
        int to = Array.IndexOf(Steps, Step) + by;
        if (to >= 0 && to < Steps.Length)
            Open(Steps[to]);
    }

    /// <summary>To the characters or to the person creator. The other design waits as it was, and Undo leads back too.</summary>
    private void TakePath(bool person)
    {
        if (_import != null)
        {
            Host.Ask(
                "Leave the imported model?",
                Localization.Tr("It can only be edited again by importing the file once more."),
                ("Leave it", () =>
                {
                    ExitImport();
                    _d = (_other is { } kept && kept.Human == person ? kept : Fresh(person)).Copy();
                    _pending = true;
                    Open("");
                }),
                ("Stay", () => { })
            );
            return;
        }
        if (Person == person)
            return;
        var next = _other is { } other && other.Human == person ? other : Fresh(person);
        _other = _d.Copy();
        Edit(() => _d = next.Copy(), false);
        Open("");
    }

    private ForgeDesign Fresh(bool person)
    {
        if (!person)
            return _catalog.Presets["Meridian"];
        var d = _catalog.Everyday(false).Copy();
        d.Name = "My character";
        return d;
    }

    // ------------------------------------------------------------------------------------------------- the panels

    private void RenderPanel()
    {
        // The control in use is replaced by its like: a keyboard or gamepad has to stay where it was.
        var used = Vx.KeyNav ? GetViewport()?.GuiGetFocusOwner() : null;
        Control? column =
            used == null ? null
            : new Control[] { _rail, _head, _panel, _foot }.FirstOrDefault(c => c.IsAncestorOf(used));
        var steps = new List<int>();
        for (Node? n = column == null ? null : used; n != null && n != column; n = n.GetParent())
            steps.Insert(0, n.GetIndex());
        FillPanel();
        Node? at = column;
        foreach (int step in steps)
            at = at != null && at.GetChildCount() is > 0 and var count ? at.GetChild(Math.Min(step, count - 1)) : null;
        if (at is Control { FocusMode: FocusModeEnum.All } same)
            same.GrabFocus();
    }

    private static void CardBack(VxItem x, bool on)
    {
        x.DrawRect(x.Box, on ? Vx.A(Vx.Blue, .26f) : Vx.Light(x.Hot ? .2f : .08f));
        if (on)
            Vx.Outline(x, x.Box, Vx.Blue, Vx.L(2));
    }

    private static GridContainer Tiles(int across, float gap)
    {
        var grid = new GridContainer { Columns = across, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", Vx.P(gap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(gap));
        return grid;
    }

    private static Label Note(string text) => Vx.T(text, Vx.Face.Body, 18, Vx.Muted, true);

    private void FillPanel()
    {
        Clear(_rail);
        Clear(_head);
        Clear(_panel);
        Clear(_foot);
        _name.Text = _d.Name;
        string step = Step;
        FillRail(step);
        FillHead(step);
        if (Personal)
        {
            FillHuman(_panel, step);
        }
        else
            switch (step)
            {
                case Characters:
                    FillCharacters();
                    break;
                case Paint:
                    FillPaint();
                    break;
                case Armor:
                case Gear:
                    FillPieces(step);
                    break;
                case HatCape:
                    FillWear();
                    break;
                case TeamLook:
                    FillTeam();
                    break;
                case BodyPose:
                    FillPose();
                    break;
                case Layers:
                    FillLayers();
                    break;
            }
        int at = Array.IndexOf(Steps, step);
        if (at > 0)
            _foot.AddChild(Button("Back", () => Turn(-1), size: 2));
        _foot.AddChild(Vx.Spring());
        if (at < Steps.Length - 1)
            _foot.AddChild(
                new VxButton(
                    $"{Localization.Tr("Next")}: {Localization.Tr(Steps[at + 1])}",
                    VxButton.Kind.Plain,
                    2,
                    () => Turn(1),
                    translate: false
                )
            );
        else
            _foot.AddChild(Button("Wear", () => WhenReady(() => Save(true), true), true, 2));
        ShowState();
    }

    private void FillRail(string current)
    {
        var paths = new[]
        {
            (Name: "Characters", What: "Pick one and change it", On: !Person && _import == null, Person: false),
            (Name: "Create a person", What: "Your face, hair, clothes", On: Person, Person: true),
        };
        foreach (var path in paths)
        {
            string name = Localization.Tr(path.Name),
                what = Localization.Tr(path.What);
            _rail.AddChild(
                new VxItem(
                    0,
                    78,
                    x =>
                    {
                        CardBack(x, path.On);
                        x.Put(Vx.F(18), Vx.F(27), name, Vx.Face.Display, 24, Vx.Frost, x.Size.X - Vx.F(28));
                        x.Put(Vx.F(18), Vx.F(55), what, Vx.Face.Body, 17, path.On ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(28));
                    },
                    () => TakePath(path.Person)
                )
                {
                    TooltipText = Localization.Tr(
                        path.Person
                            ? "Design a person from scratch. Your character waits as you left it."
                            : "Start from one of the finished characters. Your person waits as you left it."
                    ),
                }
            );
        }
        _rail.AddChild(Vx.Pad(Vx.Rule(), 0, 12, 0, 12));
        for (int i = 0; i < Steps.Length; i++)
        {
            string step = Steps[i],
                number = (i + 1).ToString(),
                name = Localization.Tr(step),
                about = Summary(step);
            bool on = step == current;
            var item = new VxItem(
                0,
                64,
                x =>
                {
                    if (on)
                        x.DrawRect(x.Box, Vx.Blue);
                    else if (x.Hot)
                        x.DrawRect(x.Box, Vx.Fill);
                    Color ink = on ? Vx.OnBlue : Vx.Frost,
                        dim = on ? Vx.A(Vx.OnBlue, .8f) : Vx.Muted;
                    x.Put(Vx.F(4), x.Size.Y / 2, number, Vx.Face.Display, 22, dim, Vx.F(38), 0);
                    x.Put(Vx.F(50), Vx.F(22), name, Vx.Face.Bold, 23, ink, x.Size.X - Vx.F(58));
                    x.Put(Vx.F(50), Vx.F(46), about, Vx.Face.Body, 17, dim, x.Size.X - Vx.F(58));
                },
                () => Open(step)
            )
            {
                TooltipText = Localization.Tr(About(step, Person)),
            };
            if (on)
                First = item;
            _rail.AddChild(item);
        }
        _rail.AddChild(Vx.Spring());
        _rail.AddChild(
            Expand(Button("Start over", StartOver, size: 2))
                .With(b => b.TooltipText = Localization.Tr("Put this character back to how it came. Undo brings your changes back."))
        );
    }

    private void StartOver()
    {
        if (_import != null)
        {
            TakePath(false);
            return;
        }
        var fresh = Person ? Fresh(true) : Origin;
        Edit(() => _d = fresh.Copy());
        ShowStep();
        Say(Localization.Tr("Back to the start. Undo brings your changes back."));
    }

    private void FillHead(string step)
    {
        _head.AddChild(Vx.T(step.ToUpperInvariant(), Vx.Face.Display, 31));
        _head.AddChild(Vx.Spring());
        if (step is Characters or HatCape or Layers)
            return;
        _head.AddChild(
            Button("Shuffle", () => Randomize(false))
                .With(b => b.TooltipText = Localization.Tr("Random choices for this step only"))
        );
        _head.AddChild(
            Button("Reset", ResetSection)
                .With(b =>
                {
                    b.TooltipText = Localization.Tr("Put this step back to how the character came");
                    b.Disabled = Untouched();
                })
        );
    }

    /// <summary>Everything a player rarely needs, behind one row that opens it.</summary>
    private void More(Action fill, string title = "More options")
    {
        string key = Step + title,
            text = Localization.Tr(title);
        bool open = _openAll || _more.Contains(key);
        _panel.AddChild(
            new VxItem(
                0,
                46,
                x =>
                {
                    x.DrawRect(x.Box, Vx.Light(x.Hot ? .16f : .06f));
                    x.Put(Vx.F(16), x.Size.Y / 2, text, Vx.Face.Semi, 20);
                    Vx.Chevron(x, new(x.Size.X - Vx.F(24), x.Size.Y / 2), Vx.F(16), open ? 2 : 1, Vx.Muted);
                },
                () =>
                {
                    Toggle(_more, key);
                    RenderPanel();
                }
            )
        );
        if (open)
            fill();
    }

    private void RandomOptions()
    {
        _panel.AddChild(Title("WHAT SHUFFLE DOES"));
        var styles = Styles;
        string step = Step;
        var row = Vx.Row(18);
        if (styles.Length > 0)
            row.AddChild(Picker(styles, _style.GetValueOrDefault(step), i => _style[step] = i));
        row.AddChild(new VxCheck("Worn only", _onlyWorn, b => _onlyWorn = b));
        if (step is not Gear)
            row.AddChild(new VxCheck("New colors", _newColors, b => _newColors = b));
        _panel.AddChild(row);
    }

    // ---------------------------------------------------------------------------------------------- the characters

    private void FillCharacters()
    {
        _panel.AddChild(Note(About(Characters, false)));
        var grid = Tiles(3, 10);
        var none = Note("Nobody of that name. Try another word or group.");
        void Fill()
        {
            Clear(grid);
            foreach (var (title, (group, role)) in _catalog.Roster)
                if (ForgeModelFilter.Matches((ForgeModelGroup)_group, _search, group, title, role))
                    grid.AddChild(
                        Expand(
                            Card(
                                title,
                                role,
                                () => OriginName == title,
                                () =>
                                {
                                    bool lost = !Same(_d, Origin);
                                    string before = _d.Name;
                                    Preset(_catalog.Presets[title]);
                                    if (lost)
                                        Say(string.Format(Localization.Tr("Undo brings back your changes to {0}."), before));
                                }
                            )
                        )
                    );
            none.Visible = grid.GetChildCount() == 0;
        }
        var search = Expand(VxControl.Search(_search, "Search", 0, t =>
            {
                _search = t;
                Fill();
            }));
        var groups = new VxSegment(
            [.. ForgeModelFilter.Labels.Take(4)],
            _group,
            i =>
            {
                _group = i;
                Fill();
            }
        );
        _panel.AddChild(Vx.Row(14, groups, search));
        _panel.AddChild(grid);
        _panel.AddChild(none);
        Fill();
    }

    /// <summary>A character to choose, with a picture as wide as the card.</summary>
    private VxItem Card(string title, string role, Func<bool> active, Action press)
    {
        var icon = Portrait(title);
        role = Localization.Tr(role);
        return new(
            190,
            286,
            x =>
            {
                bool on = active();
                float cap = Vx.F(60),
                    top = x.Size.Y - cap;
                x.DrawRect(new Rect2(0, 0, x.Size.X, top), on ? Vx.A(Vx.Blue, .3f) : Vx.Light(x.Hot ? .2f : .07f));
                if (icon != null)
                {
                    float side = Mathf.Min(x.Size.X, top);
                    x.DrawTextureRect(icon, new Rect2((x.Size.X - side) / 2, top - side, side, side), false);
                }
                x.DrawRect(new Rect2(0, top, x.Size.X, cap), on ? Vx.Blue : Vx.Light(x.Hot ? .24f : .13f));
                x.Put(Vx.F(14), top + Vx.F(21), title, Vx.Face.Bold, 22, on ? Vx.OnBlue : Vx.Frost, x.Size.X - Vx.F(20));
                x.Put(Vx.F(14), top + Vx.F(44), role, Vx.Face.Semi, 17, on ? Vx.A(Vx.OnBlue, .85f) : Vx.Muted, x.Size.X - Vx.F(20));
                if (on)
                    Vx.Outline(x, x.Box, Vx.Blue, Vx.L(2));
            },
            press
        )
        {
            TooltipText = $"{title}: {role}",
        };
    }

    // -------------------------------------------------------------------------------------------------- the colors

    private void FillPaint()
    {
        if (!_d.Human && _import == null)
        {
            _panel.AddChild(Note(About(Paint, false)));
            _panel.AddChild(Title("SCHEMES"));
            var grid = Tiles(3, 10);
            var origin = Origin;
            // The outfit's own colors, as far as the paint does not say otherwise.
            var factory = ForgeCatalog.Schemed.Select(part => Factory(origin, part)).ToArray();
            grid.AddChild(
                Expand(
                    Scheme("Original", factory, () => Painted(origin), () =>
                        _d.Colors = new(origin.Colors))
                )
            );
            foreach (var (name, colors) in ForgeCatalog.Schemes)
                grid.AddChild(Expand(Scheme(name, colors, () => Painted(colors), () => Wear(colors))));
            _panel.AddChild(grid);
        }
        _panel.AddChild(Title("PART BY PART"));
        string[] parts = _d.Human
            ? ["Trim", "Lights"]
            : ["Coat", "Trim", "Accent", "Metal", "Undersuit", "Webbing", "Visor", "Lights"];
        foreach (string slot in parts.Concat(_catalog.Bare(_d) ? ["Skin", "Hair", "Iris"] : []))
            PaintRow(slot);
        More(() =>
        {
            _panel.AddChild(Choices("Finish"));
            _panel.AddChild(Choices("Pattern"));
            _panel.AddChild(Title("SINGLE PIECES"));
            foreach (string slot in Worn().Except(parts))
                PaintRow(slot);
        }, "Finish, pattern and single pieces");
    }

    /// <summary>The color a part has while nobody painted it.</summary>
    private string Factory(ForgeDesign d, string part) =>
        d.Colors.TryGetValue(part, out string? painted) ? painted
        : ForgeKit.Slots.Contains(part) ? Factory(d, "Coat")
        : ForgeLook.Covers.TryGetValue(part, out var covers)
        && _catalog.Kits.TryGetValue(d.Parts.GetValueOrDefault("Undersuit", ""), out var kit)
        && covers.Where(kit.Look.ContainsKey).Select(c => kit.Look[c].Color).FirstOrDefault() is { } own
            ? own.TrimStart('#')
        : "8899aa";

    private VxItem Scheme(string name, string[] colors, Func<bool> active, Action wear)
    {
        name = Localization.Tr(name);
        return new(
            190,
            84,
            x =>
            {
                bool on = active();
                CardBack(x, on);
                // As much of each color as the outfit shows of it.
                float[] share = [.4f, .2f, .16f, .06f, .1f, .08f];
                float pad = Vx.F(8),
                    at = pad,
                    width = x.Size.X - 2 * pad;
                for (int i = 0; i < colors.Length; i++)
                {
                    x.DrawRect(new Rect2(at, pad, share[i] * width + 1, Vx.F(40)), new Color(colors[i]));
                    at += share[i] * width;
                }
                x.Put(Vx.F(12), Vx.F(66), name, Vx.Face.Semi, 20, null, x.Size.X - Vx.F(20));
            },
            () => Edit(wear)
        )
        {
            TooltipText = Localization.Tr("Recolor the whole outfit"),
        };
    }

    private void Wear(string[] colors)
    {
        foreach (var (color, part) in colors.Zip(ForgeCatalog.Schemed))
            _d.Dye(part, color);
    }

    private void PaintRow(string key, string? title = null)
    {
        bool dyed = _d.Colors.TryGetValue(key, out string? now);
        var pick = new ColorPickerButton
        {
            Color = new Color(now ?? ForgeLook.Factory(_catalog.Kits, _d, key) ?? Factory(Origin, key)),
            EditAlpha = false,
            CustomMinimumSize = new(Vx.F(54), Vx.F(31)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            TooltipText = Localization.Tr("Any color you like"),
        };
        // All of the button is the color, with a rim that says it can be pressed.
        foreach (string state in new[] { "normal", "hover", "pressed", "hover_pressed", "focus" })
        {
            var rim = new StyleBoxFlat { BgColor = Colors.Transparent, BorderColor = Vx.A(Vx.Frost, state == "normal" ? .45f : 1), DrawCenter = false };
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
        var name = Expand(Vx.T(title ?? Label(key), Vx.Face.Semi, 20).Clip());
        var row = Vx.Row(1, name);
        var own = Chip("", () => !dyed, () => Edit(() => _d.Dye(key, null)));
        own.TooltipText = Localization.Tr("Its own color");
        row.AddChild(own);
        foreach (string swatch in Swatches)
            row.AddChild(Chip(swatch, () => now == swatch, () => Edit(() => _d.Dye(key, swatch))));
        row.AddChild(Vx.Gap(8));
        row.AddChild(pick);
        _panel.AddChild(row);
    }

    // -------------------------------------------------------------------------------------------- armor and gear

    private void FillPieces(string step)
    {
        string[] pieces = Pieces(step);
        if (step == Armor)
            pieces = [FullSet, .. pieces];
        if (!pieces.Contains(_piece))
            _piece = pieces.ElementAtOrDefault(step == Armor ? 1 : 0) ?? "";
        _panel.AddChild(Note(About(step, false)));
        if (_piece == "")
            return;
        var tabs = Tiles(4, 8);
        var origin = Origin; // what is not as the character came stands out
        foreach (string piece in pieces)
        {
            bool own = piece != FullSet && _d.Parts.GetValueOrDefault(piece, "") == origin.Parts.GetValueOrDefault(piece, "");
            string id = piece == FullSet ? "" : _d.Pick(piece),
                name = Localization.Tr(Label(piece)),
                what =
                    piece == FullSet ? Localization.Tr("All parts at once")
                    : id == "" ? Localization.Tr(_d.Hidden.Contains(piece) ? "Hidden" : "None")
                    : _catalog.Items[piece].Find(o => o[0] == id)?[1] ?? "";
            tabs.AddChild(
                Expand(
                    new VxItem(
                        160,
                        58,
                        x =>
                        {
                            bool on = piece == _piece;
                            CardBack(x, on);
                            x.Put(Vx.F(12), Vx.F(20), name, Vx.Face.Semi, 19, null, x.Size.X - Vx.F(18));
                            x.Put(Vx.F(12), Vx.F(42), what, Vx.Face.Body, 16, on ? Vx.Frost : own || piece == FullSet ? Vx.Muted : Vx.Cyan, x.Size.X - Vx.F(18));
                        },
                        () =>
                        {
                            _piece = piece;
                            RenderPanel();
                            Aim(piece);
                        }
                    )
                )
            );
        }
        _panel.AddChild(tabs);
        string slot = _piece;
        if (slot == FullSet)
        {
            FillSets();
            return;
        }
        _panel.AddChild(Choices(slot));
        if (_d.Parts.GetValueOrDefault(slot, "") != "")
            PaintRow(slot, "Its color");
        More(() =>
        {
            var row = Vx.Row(24);
            if (!_catalog.Needs(_d, slot) && _d.Parts.ContainsKey(slot))
                row.AddChild(
                    new VxCheck("Hide it for now", _d.Hidden.Contains(slot), _ => Edit(() => Toggle(_d.Hidden, slot)))
                );
            if (_d.Parts.ContainsKey(slot))
                row.AddChild(
                new VxCheck("Paint it in the team color", _d.Team.Contains(slot), _ => Edit(() => Toggle(_d.Team, slot)))
            );
            if (row.GetChildCount() > 0)
                _panel.AddChild(row);
            foreach (string key in Sliders)
                SliderRow(key);
            RandomOptions();
        });
    }

    /// <summary>The plates of a whole outfit, in the colors the design already has.</summary>
    private void FillSets()
    {
        var grid = Tiles(3, 10);
        string[] slots = ["Undersuit", .. ForgeKit.Slots];
        var seen = new HashSet<string>();
        // Of the two characters of one outfit, the one with the body of the design stands for it.
        foreach (
            var (title, (_, role)) in _catalog
                .Roster.Where(r => r.Value.Group == "Outfits")
                .OrderBy(r => _catalog.Presets[r.Key].Pick("Body") != _d.Pick("Body"))
        )
        {
            var set = _catalog.Presets[title];
            if (!slots.All(s => set.Pick(s) == "" || _catalog.Fits(_d, s, set.Pick(s))) || !seen.Add(set.Pick("Undersuit")))
                continue;
            bool Keeps(string s) => s == "Helmet" && _catalog.Bare(_d) || _d.Locked.Contains(s);
            grid.AddChild(
                Expand(
                    Card(
                        title,
                        role,
                        () => slots.All(s => Keeps(s) || _d.Pick(s) == set.Pick(s)),
                        () =>
                            Edit(() =>
                            {
                                foreach (string s in slots.Where(s => !Keeps(s)))
                                    _catalog.Select(_d, s, set.Pick(s));
                            })
                    )
                )
            );
        }
        _panel.AddChild(grid);
    }

    // --------------------------------------------------------------------------------------------------- hat and cape

    /// <summary>The hat and cape the player wears over any character. The same choice as on the profile page, saved as it
    /// is made, and no part of the design.</summary>
    private void FillWear()
    {
        _panel.AddChild(Note(About(HatCape, false)));
        if (_stage.HasOwnHat)
            _panel.AddChild(Note("This character has a hat of its own, so no other is drawn on it."));
        void Shelf(string title, string view, string cvar, IReadOnlyList<CosmeticItem> items, Func<string, byte> id)
        {
            _panel.AddChild(Title(title));
            var grid = Tiles(2, 8);
            foreach (var item in items.Prepend(null))
            {
                string name = Localization.Tr(item?.Name ?? "None"),
                    what = Localization.Tr(item?.Summary ?? "Nothing over your character");
                grid.AddChild(
                    Expand(
                        new VxItem(
                            0,
                            64,
                            x =>
                            {
                                bool on = id(MenuState.Cvars.GetString(cvar)) == (item?.Id ?? 0);
                                CardBack(x, on);
                                x.Put(Vx.F(14), Vx.F(21), name, Vx.Face.Semi, 20, null, x.Size.X - Vx.F(24));
                                x.Put(Vx.F(14), Vx.F(45), what, Vx.Face.Body, 16, on ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(24));
                            },
                            () =>
                            {
                                VxServers.Save(cvar, item?.Slug ?? PlayerCosmetics.None);
                                RenderPanel();
                                if (item != null)
                                    Aim(view); // from where it is seen
                            }
                        )
                        {
                            TooltipText = what,
                        }
                    )
                );
            }
            _panel.AddChild(grid);
        }
        Shelf("CAPES", "Cape", PlayerCosmetics.CapeCvar, PlayerCosmetics.Capes, PlayerCosmetics.CapeId);
        Shelf("HATS", "Hat", PlayerCosmetics.HatCvar, PlayerCosmetics.Hats, PlayerCosmetics.HatId);
    }

    // ------------------------------------------------------------------------------------------------------- the team

    /// <summary>The colors a character can be seen in, and what they are called.</summary>
    private static readonly (string Hex, string Name)[] TeamColors =
    [
        ("", "No team"),
        ("ff3531", "Red team"),
        ("3270ff", "Blue team"),
        ("ffe02c", "Yellow team"),
        ("ff66ba", "Pink team"),
        ("39ff14", "High-vis green"),
    ];

    // The team look lends the preview a color when there was none, and takes it back.
    private bool _lentTeam;

    private void SetTeam(string hex)
    {
        _lentTeam = false;
        _team = hex;
        _stage.Team = TeamColor;
        // Kit materials take the colour as they are; painted equipment is coloured again.
        _pending = true;
        foreach (Control chip in _teams.GetChildren())
            chip.QueueRedraw();
    }

    private void FillTeam()
    {
        _panel.AddChild(Note(About(TeamLook, false)));
        var preview = Tiles(3, 8);
        foreach (var (hex, title) in TeamColors)
        {
            string name = Localization.Tr(title);
            preview.AddChild(
                Expand(
                    new VxItem(
                        0,
                        46,
                        x =>
                        {
                            CardBack(x, _team == hex);
                            var box = new Rect2(Vx.F(12), (x.Size.Y - Vx.F(22)) / 2, Vx.F(22), Vx.F(22));
                            Swatch(x, box, hex);
                            x.Put(Vx.F(46), x.Size.Y / 2, name, Vx.Face.Semi, 19, null, x.Size.X - Vx.F(52));
                        },
                        () =>
                        {
                            SetTeam(hex);
                            foreach (Control tile in preview.GetChildren())
                                tile.QueueRedraw();
                        }
                    )
                )
            );
        }
        _panel.AddChild(Title("SEE IT AS"));
        _panel.AddChild(preview);
        bool covers = _catalog.Items.ContainsKey("Team coverage");
        if (covers)
            FillCoverage();
        void Signals()
        {
            foreach (string slot in ForgeCatalog.Signals.Where(s => s != "Badge" && Available(s)))
                _panel.AddChild(
                    new VxCheck(
                        slot switch
                        {
                            "Accents" => "Accent parts",
                            "Lights" => "Glowing lights",
                            "Panels" => "Armor panels",
                            _ => "The whole outfit",
                        },
                        _d.Pick(slot) != "",
                        on => Edit(() => _catalog.Select(_d, slot, on ? _catalog.Items[slot][0][0] : ""))
                    )
                );
        }
        if (!covers)
        {
            _panel.AddChild(Title("WHAT TAKES THE COLOR"));
            Signals();
        }
        if (_import == null)
        {
            _panel.AddChild(Choices("Badge"));
            if (_d.Pick("Badge") == "Number")
                SliderRow("Number");
            if (Available("Badge place"))
                _panel.AddChild(Choices("Badge place"));
        }
        More(() =>
        {
            if (covers)
            {
                _panel.AddChild(Title("TEAM SIGNALS"));
                Signals();
            }
            _panel.AddChild(Title("PIECE BY PIECE"));
            _panel.AddChild(Note("Hide a piece without losing it, or paint it in the team color."));
            FillLayers();
        });
    }

    /// <summary>The coverage a design has, which is never nothing: one that names none wears the standard one.</summary>
    private string Covered => _d.Team.Contains("Panels") ? ForgeLook.Coverage(_d) : OwnColors;

    private const string OwnColors = "Own colors";

    private void FillCoverage()
    {
        const string slot = "Team coverage";
        var rows = Vx.Col(6);
        foreach (var (name, says) in ForgeLook.Coverages.Append((OwnColors, "Only accents and lights take the team's color")))
            rows.AddChild(
                new VxItem(
                    0,
                    64,
                    x =>
                    {
                        CardBack(x, Covered == name);
                        x.Put(Vx.F(14), Vx.F(21), name, Vx.Face.Semi, 20, null, x.Size.X - Vx.F(28));
                        x.Put(Vx.F(14), Vx.F(45), says, Vx.Face.Body, 17, Covered == name ? Vx.Frost : Vx.Muted, x.Size.X - Vx.F(28));
                    },
                    () =>
                        Edit(() =>
                        {
                            if (name == OwnColors)
                                _d.Team.Remove("Panels");
                            else
                            {
                                _d.Team.Add("Panels");
                                _catalog.Select(_d, slot, name);
                            }
                        })
                )
            );
        var keep = new VxCheck("Lock", _d.Locked.Contains(slot), _ => Toggle(_d.Locked, slot))
        {
            TooltipText = Localization.Tr("Keep this when something is randomized or reset"),
        };
        _panel.AddChild(Vx.Col(8, Vx.Row(12, Expand(Vx.T(Label(slot), Vx.Face.Bold, 22)), keep), rows));
    }

    private void FillLayers()
    {
        if (Step == Layers)
            _panel.AddChild(Note(About(Layers, false)));
        foreach (string slot in Worn())
        {
            if (_catalog.Needs(_d, slot))
                continue;
            void Visibility()
            {
                if (
                    _import != null
                    && !_d.Hidden.Contains(slot)
                    && _import.Count(l => !_d.Hidden.Contains(l.Slot)) <= 1
                )
                {
                    Say(Localization.Tr("Keep at least one imported surface visible."));
                    RenderPanel();
                    return;
                }
                Edit(() => Toggle(_d.Hidden, slot));
            }
            _panel.AddChild(
                Vx.Row(
                    12,
                    Expand(new VxCheck(Label(slot), !_d.Hidden.Contains(slot), _ => Visibility())),
                    new VxCheck("Team color", _d.Team.Contains(slot), _ => Edit(() => Toggle(_d.Team, slot)))
                )
            );
        }
    }

    private IEnumerable<string> Worn() =>
        (_import?.Select(x => x.Slot) ?? []).Concat(
            _d.Parts.Keys.Where(s =>
                Available(s)
                && s
                    is not (
                        "Pattern"
                        or "Badge place"
                        or "Finish"
                        or "Moves"
                        or "Stance"
                        or "Whole outfit"
                        or "Accents"
                        or "Lights"
                        or "Undersuit"
                        or "Body"
                        or "Skin"
                        or "Team coverage"
                    )
            )
        );

    private static void Toggle(HashSet<string> set, string key)
    {
        if (!set.Remove(key))
            set.Add(key);
    }

    // ------------------------------------------------------------------------------------------------ body and pose

    private void FillPose()
    {
        _panel.AddChild(Note(About(BodyPose, false)));
        if (_import == null)
        {
            _panel.AddChild(Title("FRAME"));
            string[] frames = ["male", "female"];
            _panel.AddChild(
                new VxSegment(
                    ["Male", "Female"],
                    Array.IndexOf(frames, _d.Parts.GetValueOrDefault("Body")),
                    i => Edit(() => _catalog.Select(_d, "Body", frames[i])),
                    stretch: true
                )
            );
        }
        _panel.AddChild(Title("BUILD"));
        foreach (string key in Sliders)
            SliderRow(key);
        _panel.AddChild(Choices("Stance"));
        _panel.AddChild(Note("The stance shows here and in your picture. It has no effect in a match."));
        _panel.AddChild(Choices("Moves"));
    }

    private void SliderRow(string key)
    {
        int v = _d.Shape.GetValueOrDefault(key);
        var slider = Expand(
            new HSlider
            {
                MinValue = key is "Age" or "Wear" or "Seed" or "Number" ? 0 : -100,
                MaxValue = key == "Number" ? 99 : 100,
                Step = 1,
                Value = v,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            }
        );
        string Value(int n) => key == "Age" ? (20 + n / 2).ToString() : n.ToString();
        var number = Vx.Data(Value(v), Vx.Face.Bold, 21, Vx.Cyan);
        number.HorizontalAlignment = HorizontalAlignment.Right;
        number.CustomMinimumSize = new(Vx.F(53), 0);
        var label = Vx.T(Label(key), Vx.Face.Semi, 20);
        label.CustomMinimumSize = new(Vx.F(150), 0);
        int home = Origin.Shape.GetValueOrDefault(key);
        var reset = Button("Reset", () => slider.Value = home);
        reset.Disabled = v == home;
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
            reset.Disabled = (int)value == home;
            reset.QueueRedraw();
            number.Text = Value((int)value);
            _pending = true;
        };
        _panel.AddChild(Vx.Row(12, label, slider, number, reset));
    }

    private void ExitImport()
    {
        if (_import == null)
            return;
        Halt();
        _past.Clear();
        _future.Clear();
        _import = null;
        _paint.Dispose();
        _paint = new(Files);
    }

    private void Preset(ForgeDesign design)
    {
        ApplyDesign(design.Copy());
        Aim("");
    }

    private void ApplyDesign(ForgeDesign design)
    {
        if (_import == null)
            Edit(() => _d = design);
        else
        {
            ExitImport();
            _d = design;
            _pending = true;
            RenderPanel();
        }
    }

    private void ResetSection() =>
        Edit(() =>
        {
            var baseline = Origin;
            if (Step == Paint)
                _d.Colors = new(baseline.Colors);
            foreach (string key in Slots.Where(s => s != "Body" && !_d.Locked.Contains(s)))
            {
                if (baseline.Parts.GetValueOrDefault(key, "") is var id && (Available(key) || id != "" && _import == null))
                    _catalog.Select(_d, key, id);
                if (Step == Paint)
                    continue;
                _d.Dye(key, baseline.Colors.GetValueOrDefault(key));
                _d.Team.Remove(key);
                if (baseline.Team.Contains(key))
                    _d.Team.Add(key);
            }
            foreach (string key in Sliders)
                if (baseline.Shape.TryGetValue(key, out int amount))
                    _d.Shape[key] = amount;
                else
                    _d.Shape.Remove(key);
        });

    /// <summary>Whether Reset would change nothing.</summary>
    private bool Untouched()
    {
        var baseline = Origin;
        return (Step != Paint || Painted(baseline))
            && Slots.Where(s => s != "Body" && !_d.Locked.Contains(s)).All(s =>
                _d.Pick(s) == baseline.Pick(s)
                && _d.Team.Contains(s) == baseline.Team.Contains(s)
                && (Step == Paint || _d.Colors.GetValueOrDefault(s) == baseline.Colors.GetValueOrDefault(s))
            )
            && Sliders.All(s => _d.Shape.GetValueOrDefault(s) == baseline.Shape.GetValueOrDefault(s));
    }

    /// <summary>Plates that look like one thing together, for mixing two outfits.</summary>
    private static readonly string[][] Matching =
    [
        ["Helmet"],
        ["Shoulders"],
        ["Chest", "Waist"],
        ["Arms", "Gauntlets"],
        ["Thighs", "Knees", "Shins", "Boots"],
    ];

    private void Randomize(bool all)
    {
        var rng = Random.Shared;
        if (Person && (all || Personal))
        {
            Edit(() =>
            {
                if (all)
                    People.Randomize(_d, rng);
                else
                    People.Randomize(_d, Step, rng);
            });
            return;
        }
        string style =
            all || Styles.Length == 0 || _import != null
                ? ""
                : Styles[_style.GetValueOrDefault(Step)];
        bool CanChange(string key) =>
            !_d.Locked.Contains(key) && (!_onlyWorn || _d.Pick(key) != "");
        string Choose(string slot, Func<string, bool>? match = null)
        {
            var source = _catalog.Items[slot].Where(o => _catalog.Fits(_d, slot, o[0])).ToList();
            var subset = match == null
                ? source.Where(x => !ForgeCatalog.Spare(x) && ForgeCatalog.CutFor(_d, x[0])).ToList()
                : source.Where(x => match(x[0])).ToList();
            if (subset.Count == 0)
                subset = source;
            return subset[rng.Next(subset.Count)][0];
        }
        Edit(() =>
        {
            if (all && _import == null && CanChange("Body"))
            {
                var source = _catalog
                    .Presets.Values.Where(p =>
                        !p.Human
                        && p.Name != ForgeCatalog.HighVis // made to be seen, not to be dressed up
                    )
                    .ToArray();
                var next = source[rng.Next(source.Length)];
                _d.Name = next.Name;
                _catalog.Select(_d, "Body", next.Pick("Body"));
                // Every outfit has a build of its own; the sliders below only play around it.
                foreach (string key in ForgeCatalog.Finish)
                    _d.Shape[key] = next.Shape.GetValueOrDefault(key);
                foreach (string slot in ForgeKit.Slots.Append("Undersuit"))
                    if (CanChange(slot))
                        _catalog.Select(_d, slot, next.Pick(slot));
                // A second outfit lends whole groups of plates that belong together, never single ones.
                var lender = source[rng.Next(source.Length)];
                foreach (string[] group in Matching)
                    if (rng.NextDouble() < .28 && group.All(s => CanChange(s) && _catalog.Fits(_d, s, lender.Pick(s))))
                        foreach (string slot in group)
                            _catalog.Select(_d, slot, lender.Pick(slot));
            }
            // How a team shows is a choice about being seen, not about looks, so only its own step deals it anew.
            var slots = all ? _catalog.Sections.Values.SelectMany(x => x).Where(s => s != "Team coverage") : Slots;
            int count = 0;
            foreach (string slot in slots.OrderBy(_ => style == "Minimal" ? rng.Next() : 0))
            {
                if (slot == "Body" || !CanChange(slot) || !Available(slot))
                    continue;
                if (ForgeKit.Slots.Contains(slot) || slot == "Undersuit")
                {
                    if (!all)
                        _catalog.Select(_d, slot, Choose(slot));
                    continue;
                }
                if (slot == "Suit" && (_d.Locked.Contains("Top") || _d.Locked.Contains("Bottom")))
                    continue;
                if (
                    slot is "Top" or "Bottom"
                    && (_d.Pick("Suit") != "" || _d.Locked.Contains("Suit"))
                )
                    continue;
                bool required =
                    ForgeCatalog.Required(slot)
                    || slot is "Hair" or "Brows" or "Shoes" or "Top" or "Bottom";
                bool pick = required || rng.NextDouble() < (all ? .14 : .42);
                if (style == "Minimal")
                    pick = count++ < 2;
                if (style == "Layered")
                    pick = rng.NextDouble() < .7;
                if (style == "Robot")
                    pick = slot is "Cyber arm" or "Cyber legs" or "Visor";
                if (style == "Animal")
                    pick = slot is "Ear gear" or "Tail" or "Horns";
                if (style == "Winged")
                    pick = slot is "Wings" or "Markings";
                if (style == "Fighter" && Step == Gear)
                    pick = slot is "Knee pads" or "Back" or "Belt kit" or "Gloves";
                string id = pick ? Choose(slot) : "";
                _catalog.Select(_d, slot, id);
                if (
                    _newColors
                    && id != ""
                    && slot is "Hair" or "Suit" or "Top" or "Bottom" or "Shoes" or "Wings"
                )
                    _d.Colors[slot] = Swatches[rng.Next(Swatches.Length)];
            }
            if (style == "Fighter")
                foreach (string key in new[] { "Back", "Belt kit", "Knee pads" })
                    if (CanChange(key) && Available(key))
                        _catalog.Select(_d, key, Choose(key));
            string[] sliders = !all ? Sliders : _import != null ? ["Width", "Bulk"] : ForgeCatalog.Finish;
            foreach (string key in sliders)
                _d.Shape[key] = key switch
                {
                    "Number" => rng.Next(100),
                    "Wear" => rng.Next(8, 60),
                    "Age" or "Seed" => rng.Next(55),
                    _ => Math.Clamp((all ? _d.Shape.GetValueOrDefault(key) : 0) + rng.Next(-18, 19), -100, 100),
                };
            if (_import == null && (_newColors || Step == Paint) && (all || Step == Paint))
                Wear(ForgeCatalog.Schemes[rng.Next(ForgeCatalog.Schemes.Length)].Colors);
            if (!all && Step == Paint && _import != null)
                foreach (string slot in Worn())
                    _d.Dye(slot, Swatches[rng.Next(Swatches.Length)]);
        });
    }
}
