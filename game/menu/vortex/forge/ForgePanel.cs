using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Forge;

namespace VortexArena.Game.Menu.Vortex;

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

    private readonly Dictionary<string, int> _style = [];
    private bool _onlyWorn,
        _brightHair,
        _newColors = true;
    private string[] Styles =>
        Category switch
        {
            "Body" => ["Any build", "Feminine", "Masculine"],
            "Face & hair" => ["Any hair", "Short", "Long or tied"],
            "Outfit" =>
            [
                "Any outfit",
                "Casual",
                "Sport",
                "Smart",
                "Workwear",
                "Fighter",
                "Night out",
                "Armor",
            ],
            "Equipment" => ["Any gear", "Minimal", "Layered", "Fighter"],
            "Fantasy" => ["Any fantasy", "Animal", "Robot", "Winged"],
            _ => [],
        };
    private string[] Slots => _catalog.Sections.GetValueOrDefault(Category, []);
    private string[] Sliders =>
        Category switch
        {
            "Body" => _d.Human && _import == null
                ? ForgeCatalog.Physique
                : ["Width", "Bulk", "Waist", "Thighs", "Helmet size"],
            "Face & hair" => ForgeCatalog.Face,
            "Armor" => ["Wear", "Seed"],
            "Team" when _d.Pick("Badge") == "Number" => ["Number"],
            _ => [],
        };

    // What the page calls a slot; designs keep the older name.
    private static string Label(string slot) =>
        slot switch
        {
            "Badge" => "Emblem",
            "Badge place" => "Emblem on",
            "Markings" => "Face paint",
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

    private void RenderPanel()
    {
        // The control in use is replaced by its like: a keyboard or gamepad has to stay where it was.
        var used = Vx.KeyNav ? GetViewport()?.GuiGetFocusOwner() : null;
        Control? column =
            used == null ? null
            : _rail.IsAncestorOf(used) ? _rail
            : _panel.IsAncestorOf(used) ? _panel
            : null;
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

    private void FillPanel()
    {
        Clear(_rail);
        Clear(_panel);
        _name.Text = _d.Name;
        _rail.AddChild(Title("CUSTOMIZE"));
        string[] categories = [.. ForgeCatalog.Categories, "Paint", "Worn", "Hat & cape"];
        for (int i = 0; i < categories.Length; i++)
        {
            int at = i;
            var item = new VxItem(
                0,
                56,
                x =>
                {
                    if (x.Hot || at == _tab)
                        x.DrawRect(x.Box, at == _tab ? Vx.Blue : Vx.Fill);
                    x.Put(
                        Vx.F(14),
                        x.Size.Y / 2,
                        $"{at + 1:00}",
                        Vx.Face.Semi,
                        18,
                        at == _tab ? Vx.Ink : Vx.Muted
                    );
                    x.Put(
                        Vx.F(54),
                        x.Size.Y / 2,
                        categories[at],
                        Vx.Face.Bold,
                        24,
                        at == _tab ? Vx.Ink : Vx.Frost
                    );
                },
                () =>
                {
                    _tab = at;
                    if (at == 2)
                        _stage.FocusOn(32, 28);
                    else if (at == 6)
                        _stage.FocusOn(22, 52);
                    else
                        _stage.FocusOn();
                    RenderPanel();
                    _scroll.ScrollVertical = 0;
                }
            );
            _rail.AddChild(item);
        }
        _rail.AddChild(Vx.Gap(h: 18));
        _rail.AddChild(Button("Surprise me", () => Randomize(true), true, 2));
        _rail.AddChild(Button("Start over", () => Preset(_catalog.Presets["Meridian"]), size: 2));
        _panel.AddChild(Vx.T(Category.ToUpperInvariant(), Vx.Face.Display, 31));
        if (_tab == 0)
        {
            _panel.AddChild(
                Vx.T(
                    "Choose a starting character, then customize each layer.",
                    Vx.Face.Body,
                    18,
                    Vx.Muted,
                    true
                )
            );
            foreach (var group in _catalog.Roster.GroupBy(p => p.Value.Group))
            {
                _panel.AddChild(Title(group.Key.ToUpperInvariant()));
                var grid = new GridContainer { Columns = 2 };
                grid.AddThemeConstantOverride("h_separation", Vx.P(8));
                grid.AddThemeConstantOverride("v_separation", Vx.P(8));
                foreach (var (title, (_, role)) in group)
                {
                    var d = _catalog.Presets[title];
                    var icon = Portrait(title);
                    var card = new VxItem(
                        226,
                        90,
                        x =>
                        {
                            bool on = _d.Name == title;
                            x.DrawRect(
                                x.Box,
                                on ? Vx.A(Vx.Blue, .24f)
                                    : x.Hot ? Vx.Light(.2f)
                                    : Vx.Fill
                            );
                            if (on)
                                x.DrawRect(new Rect2(0, 0, Vx.F(4), x.Size.Y), Vx.Cyan);
                            if (icon != null)
                                x.DrawTextureRect(
                                    icon,
                                    new Rect2(Vx.F(5), 0, Vx.F(90), Vx.F(90)),
                                    false
                                );
                            x.Put(
                                Vx.F(99),
                                Vx.F(32),
                                title,
                                Vx.Face.Bold,
                                22,
                                on ? Vx.Cyan : Vx.Frost
                            );
                            x.Put(
                                Vx.F(99),
                                Vx.F(61),
                                role,
                                Vx.Face.Semi,
                                18,
                                Vx.Muted
                            );
                        },
                        () => Preset(d)
                    );
                    grid.AddChild(Expand(card));
                }
                _panel.AddChild(grid);
            }
            return;
        }
        if (_tab == WearTab)
        {
            FillWear();
            return;
        }
        if (_tab == 9)
        {
            _panel.AddChild(
                Vx.T(
                    "Toggle a layer to hide it without losing your choices. Team marks a layer for the player's colors.",
                    Vx.Face.Body,
                    18,
                    Vx.Muted,
                    true
                )
            );
            foreach (var slot in Worn())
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
                        _status.Text = "Keep at least one imported surface visible.";
                        RenderPanel();
                        return;
                    }
                    Edit(() => Toggle(_d.Hidden, slot));
                }
                _panel.AddChild(
                    Vx.Row(
                        12,
                        Expand(new VxCheck(Label(slot), !_d.Hidden.Contains(slot), _ => Visibility())),
                        new VxCheck("Team", _d.Team.Contains(slot), _ =>
                            Edit(() => Toggle(_d.Team, slot))
                        )
                    )
                );
            }
            return;
        }
        if (_tab == 8)
        {
            if (!_d.Human && _import == null)
            {
                _panel.AddChild(Title("COLOR SCHEMES"));
                var grid = new GridContainer { Columns = 2 };
                grid.AddThemeConstantOverride("h_separation", Vx.P(8));
                grid.AddThemeConstantOverride("v_separation", Vx.P(6));
                foreach (var (name, colors) in ForgeCatalog.Schemes)
                    grid.AddChild(Expand(Scheme(name, colors)));
                _panel.AddChild(grid);
                _panel.AddChild(Vx.Rule());
            }
            foreach (string key in new[] { "Pattern", "Finish" })
            {
                var choices = _catalog.Items[key].Prepend(new[] { "", "Original" }).ToList();
                int at = choices.FindIndex(o => o[0] == _d.Pick(key));
                _panel.AddChild(
                    Vx.Row(
                        10,
                        Expand(Vx.T(key, Vx.Face.Semi, 22)),
                        Picker(choices.Select(o => o[1]).ToArray(), at, i =>
                            Edit(() => _catalog.Select(_d, key, choices[i][0]))
                        )
                    )
                );
            }
            _panel.AddChild(Vx.Rule());
            foreach (
                var slot in (
                    _d.Human
                        ? new[] { "Skin", "Trim", "Lights" }
                        : new[]
                        {
                            "Coat",
                            "Trim",
                            "Accent",
                            "Metal",
                            "Undersuit",
                            "Webbing",
                            "Visor",
                            "Lights",
                        }
                )
                    .Concat(_catalog.Bare(_d) ? ["Skin", "Hair", "Iris"] : [])
                    .Concat(Worn())
                    .Distinct()
            )
                PaintRow(slot);
            return;
        }
        if (_tab == 7)
            _panel.AddChild(
                Vx.T(
                    "Preview team colors below the model. Choose individual layers under Worn.",
                    Vx.Face.Body,
                    18,
                    Vx.Muted,
                    true
                )
            );
        if ((_tab is 2 or 3 && (!_d.Human || _import != null)) || _tab == 6 && _d.Human)
        {
            bool armor = _tab == 6;
            _panel.AddChild(
                Vx.T(
                    armor
                        ? "Fitted armor needs a suit or synthetic body."
                        : "These clothes and faces belong to the everyday body. Sculpted outfits have their own.",
                    Vx.Face.Body,
                    20,
                    Vx.Muted,
                    true
                )
            );
            if (armor)
                _panel.AddChild(Button("Use Meridian", () => Preset(_catalog.Presets["Meridian"]), true, 2));
            else
                foreach (bool man in new[] { false, true })
                    _panel.AddChild(
                        Button($"Everyday clothes, {(man ? "masculine" : "feminine")}", () => Preset(_catalog.Everyday(man)), true, 2)
                    );
            return;
        }
        _panel.AddChild(
            Vx.Row(
                8,
                Button("Random", () => Randomize(false)),
                Button("Reset section", ResetSection),
                Vx.Spring(),
                Vx.T("Lock to keep", Vx.Face.Semi, 18, Vx.Muted)
            )
        );
        if (Styles.Length > 0 && _import == null)
        {
            var styles = Styles;
            _panel.AddChild(
                Vx.Row(
                    10,
                    Picker(styles, _style.GetValueOrDefault(Category), i => _style[Category] = i),
                    new VxCheck("Worn only", _onlyWorn, b => _onlyWorn = b)
                )
            );
            _panel.AddChild(
                Vx.Row(
                    12,
                    new VxCheck("New colors", _newColors, b => _newColors = b),
                    new VxCheck("Bold hair", _brightHair, b => _brightHair = b)
                )
            );
        }
        foreach (string slot in Slots.Where(Available))
        {
            if (slot == "Body" && _import != null)
                continue;
            var options = _catalog.Items[slot].Where(o => _catalog.Fits(_d, slot, o[0])).ToList();
            if (!_catalog.Needs(_d, slot))
                options.Insert(0, ["", slot switch { "Badge place" => "Chest", "Moves" => "Steady", "Stance" => "By movement", _ => "None" }]);
            string id = _d.Parts.GetValueOrDefault(slot, "");
            var field = Picker(
                options.Select(o => o[1]).ToArray(),
                Math.Max(0, options.FindIndex(o => o[0] == id)),
                i => Edit(() => _catalog.Select(_d, slot, options[i][0]))
            );
            _panel.AddChild(
                Vx.Row(
                    9,
                    Expand(Vx.T(Label(slot), Vx.Face.Semi, 22)),
                    field,
                    new VxCheck("Lock", _d.Locked.Contains(slot), _ => Toggle(_d.Locked, slot))
                )
            );
        }
        if (Sliders.Length > 0)
            _panel.AddChild(Vx.Rule());
        foreach (string key in Sliders)
        {
            int v = _d.Shape.GetValueOrDefault(key);
            var slider = Expand(
                new HSlider
                {
                    MinValue = key is "Age" or "Wear" or "Seed" or "Number" ? 0 : -100,
                    MaxValue = key == "Number" ? 99 : 100,
                    Step = 1,
                    Value = v,
                }
            );
            string Value(int n) => key == "Age" ? (20 + n / 2).ToString() : n.ToString();
            var number = Vx.Data(Value(v), Vx.Face.Bold, 21, Vx.Cyan);
            number.Visible = _stats.Visible;
            number.CustomMinimumSize = new(Vx.F(53), 0);
            var label = Vx.T(key, Vx.Face.Semi, 21);
            label.CustomMinimumSize = new(Vx.F(144), 0);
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
                number.Text = Value((int)value);
                _pending = true;
            };
            _panel.AddChild(Vx.Row(10, label, slider, number, Button("0", () => slider.Value = 0)));
        }
    }

    /// <summary>The hat and cape the player wears over any character. The same choice as on the profile page, saved as it
    /// is made, and no part of the design.</summary>
    private void FillWear()
    {
        _panel.AddChild(
            Vx.T(
                "These go over whichever character you play and are not saved into this one. Others see them in matches.",
                Vx.Face.Body,
                18,
                Vx.Muted,
                true
            )
        );
        void Choices(string title, string cvar, IReadOnlyList<CosmeticItem> items, Func<string, byte> id, float look)
        {
            _panel.AddChild(Title(title));
            var grid = new GridContainer { Columns = 2 };
            grid.AddThemeConstantOverride("h_separation", Vx.P(8));
            grid.AddThemeConstantOverride("v_separation", Vx.P(6));
            foreach (var item in items.Prepend(null))
            {
                string name = Localization.Tr(item?.Name ?? "None");
                grid.AddChild(
                    Expand(
                        new VxItem(
                            0,
                            44,
                            x =>
                            {
                                bool on = id(MenuState.Cvars.GetString(cvar)) == (item?.Id ?? 0);
                                x.DrawRect(x.Box, on ? Vx.A(Vx.Blue, .24f) : x.Hot ? Vx.Light(.2f) : Vx.Fill);
                                if (on)
                                    x.DrawRect(new Rect2(0, 0, Vx.F(4), x.Size.Y), Vx.Cyan);
                                x.Put(Vx.F(16), x.Size.Y / 2, name, Vx.Face.Semi, 20, on ? Vx.Cyan : Vx.Frost, x.Size.X - Vx.F(24));
                            },
                            () =>
                            {
                                VxServers.Save(cvar, item?.Slug ?? PlayerCosmetics.None);
                                if (item != null)
                                    _stage.Look(look); // from where it is seen
                                foreach (var tile in grid.GetChildren())
                                    ((Control)tile).QueueRedraw();
                            }
                        )
                        {
                            TooltipText = Localization.Tr(item?.Summary ?? ""),
                        }
                    )
                );
            }
            _panel.AddChild(grid);
        }
        Choices("CAPES", PlayerCosmetics.CapeCvar, PlayerCosmetics.Capes, PlayerCosmetics.CapeId, 150);
        Choices("HATS", PlayerCosmetics.HatCvar, PlayerCosmetics.Hats, PlayerCosmetics.HatId, 20);
        if (_stage.HasOwnHat)
            _panel.AddChild(
                Vx.T("This character has a hat of its own, so no other is drawn on it.", Vx.Face.Body, 18, Vx.Muted, true)
            );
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
                    )
            )
        );

    private static void Toggle(HashSet<string> set, string key)
    {
        if (!set.Remove(key))
            set.Add(key);
    }

    private VxItem Scheme(string name, string[] colors) =>
        new(
            226,
            46,
            x =>
            {
                bool on = colors.Zip(ForgeCatalog.Schemed).All(c => _d.Colors.GetValueOrDefault(c.Second) == c.First);
                x.DrawRect(x.Box, on ? Vx.A(Vx.Blue, .24f) : x.Hot ? Vx.Light(.2f) : Vx.Fill);
                // As much of each color as the outfit shows of it.
                float[] share = [.4f, .2f, .16f, .06f, .1f, .08f];
                float at = 0,
                    width = x.Size.X;
                for (int i = 0; i < colors.Length; i++)
                {
                    x.DrawRect(new Rect2(at, x.Size.Y - Vx.F(12), share[i] * width, Vx.F(12)), new Color(colors[i]));
                    at += share[i] * width;
                }
                x.Put(Vx.F(10), Vx.F(17), name, Vx.Face.Semi, 19, on ? Vx.Cyan : Vx.Frost);
            },
            () => Edit(() => Wear(colors))
        );

    private void Wear(string[] colors)
    {
        foreach (var (color, part) in colors.Zip(ForgeCatalog.Schemed))
            _d.Dye(part, color);
    }

    private void PaintRow(string key)
    {
        var pick = new ColorPickerButton
        {
            Color = new Color(_d.Colors.GetValueOrDefault(key, "8899aa")),
            EditAlpha = false,
            CustomMinimumSize = new(Vx.F(64), Vx.F(31)),
        };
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
        _panel.AddChild(
            Vx.Row(
                12,
                Expand(Vx.T(Label(key), Vx.Face.Semi, 22)),
                pick,
                Button("Original", () => Edit(() => _d.Dye(key, null)))
            )
        );
        var row = Vx.Row(1);
        foreach (string swatch in Swatches)
            row.AddChild(
                Chip(
                    swatch,
                    () => _d.Colors.GetValueOrDefault(key) == swatch,
                    () => Edit(() => _d.Dye(key, swatch))
                )
            );
        _panel.AddChild(row);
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
        _stage.Look(20);
        _stage.FocusOn();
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
            var baseline = _d.Human
                ? _catalog.Everyday(_d.Amount("Build") > 0)
                : _catalog.Presets.Values.FirstOrDefault(x =>
                    x.Pick("Body") == _d.Pick("Body") && x.Pick("Undersuit") == _d.Pick("Undersuit")
                ) ?? _catalog.Presets["Meridian"];
            foreach (
                string key in Slots.Where(s => Available(s) && !(s == "Body" && _import != null))
            )
            {
                _catalog.Select(_d, key, baseline.Pick(key));
                _d.Dye(key, null);
            }
            foreach (string key in Sliders)
                _d.Shape.Remove(key);
        });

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
        string style =
            all || Styles.Length == 0 || _import != null
                ? ""
                : Styles[_style.GetValueOrDefault(Category)];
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
            if ((all || Category == "Body") && _import == null && CanChange("Body"))
            {
                // Everyday clothes only for someone who wears them already.
                var source = _catalog
                    .Presets.Values.Where(p =>
                        p.Human == _d.Human
                        && p.Name != ForgeCatalog.HighVis // made to be seen, not to be dressed up
                        && (p.Human || style == "Any build" || style == "" || p.Pick("Body") == (style == "Feminine" ? "female" : "male"))
                    )
                    .ToArray();
                var next = source[rng.Next(source.Length)];
                if (all)
                    _d.Name = next.Name;
                _catalog.Select(_d, "Body", next.Pick("Body"));
                if (!next.Human)
                {
                    // Every outfit has a build of its own; the sliders below only play around it.
                    foreach (string key in ForgeCatalog.Finish)
                        _d.Shape[key] = next.Shape.GetValueOrDefault(key);
                    foreach (string slot in ForgeKit.Slots.Append("Undersuit"))
                        if (CanChange(slot))
                            _catalog.Select(_d, slot, next.Pick(slot));
                    // A second outfit lends whole groups of plates that belong together, never single ones.
                    var lender = source[rng.Next(source.Length)];
                    if (all)
                        foreach (string[] group in Matching)
                            if (rng.NextDouble() < .28 && group.All(s => CanChange(s) && _catalog.Fits(_d, s, lender.Pick(s))))
                                foreach (string slot in group)
                                    _catalog.Select(_d, slot, lender.Pick(slot));
                }
            }
            // Clothes are chosen for the build, so that comes first.
            if (all && _d.Human && _import == null)
                _d.Shape["Build"] = rng.Next(46, 101) * (rng.Next(2) * 2 - 1);
            var slots = all ? _catalog.Sections.Values.SelectMany(x => x) : Slots;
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
                if (style == "Fighter" && Category == "Equipment")
                    pick = slot is "Knee pads" or "Back" or "Belt kit" or "Gloves";
                string id = pick ? Choose(slot) : "";
                if (slot == "Suit")
                    id = style switch
                    {
                        "Sport" => "female_sportsuit01",
                        "Workwear" => "male_worksuit01",
                        "Smart" => Choose(slot, x =>
                            x.Contains("elegant") || x.Contains("breasted")
                        ),
                        "Casual" => Choose(slot, x => x.Contains("casual")),
                        "Night out" => Choose(slot, x => x.Contains("dress")),
                        "Fighter" or "Armor" => "male_casualsuit05",
                        _ => id,
                    };
                if (slot == "Hair" && style is "Short" or "Long or tied")
                    id = Choose(slot, x =>
                        (x.Contains("short") || x.Contains("bob") || x.Contains("afro"))
                        == (style == "Short")
                    );
                _catalog.Select(_d, slot, id);
                if (
                    _newColors
                    && id != ""
                    && slot is "Hair" or "Suit" or "Top" or "Bottom" or "Shoes" or "Wings"
                )
                    _d.Colors[slot] =
                        slot == "Hair" && !_brightHair
                            ? Swatches[rng.Next(2, 6)]
                            : Swatches[rng.Next(Swatches.Length)];
            }
            if (style is "Fighter" or "Armor")
                foreach (string key in new[] { "Back", "Belt kit", "Knee pads" })
                    if (CanChange(key) && Available(key))
                        _catalog.Select(_d, key, Choose(key));
            string[] sliders = all
                ? (
                    _import != null ? ["Width", "Bulk"]
                    : _d.Human ? [.. ForgeCatalog.Physique, .. ForgeCatalog.Face]
                    : ForgeCatalog.Finish
                )
                : Sliders;
            foreach (string key in sliders)
                _d.Shape[key] = key switch
                {
                    "Number" => rng.Next(100),
                    "Wear" => rng.Next(8, 60),
                    "Age" or "Seed" => rng.Next(55),
                    "Build" when all && _import == null => _d.Shape[key],
                    _ when _d.Human => rng.Next(-54, 55),
                    _ => Math.Clamp((all ? _d.Shape.GetValueOrDefault(key) : 0) + rng.Next(-18, 19), -100, 100),
                };
            if (_d.Human && style is "Feminine" or "Masculine")
                _d.Shape["Build"] = (style == "Feminine" ? -1 : 1) * rng.Next(46, 101);
            if (!_d.Human && _newColors && (all || Category == "Armor"))
                Wear(ForgeCatalog.Schemes[rng.Next(ForgeCatalog.Schemes.Length)].Colors);
        });
    }
}
