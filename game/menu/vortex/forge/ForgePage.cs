using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Vfs;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Native character workshop. Only Wear changes the player's profile.</summary>
internal sealed partial class ForgePage : VxPage
{
    private static VirtualFileSystem Files => MenuState.Vfs!;
    private readonly ForgeCatalog _catalog = new(Files);
    private readonly ForgeMesh _forge = new(Files);
    private ForgePaint _paint = new(Files);
    private Stack<ForgeDesign> _past = [],
        _future = [];
    private ForgeDesign _d;
    private List<ForgeLayer>? _import;
    private ForgeStage _stage = null!;
    private VBoxContainer _panel = null!,
        _rail = null!;
    private HBoxContainer _head = null!,
        _foot = null!,
        _teams = null!;
    private ScrollContainer _scroll = null!;
    private Label _status = null!,
        _stats = null!,
        _counter = null!,
        _state = null!;
    private LineEdit _name = null!;
    private Label _loading = null!;
    private HSlider _timeline = null!;
    private VxButton _pause = null!,
        _undo = null!,
        _redo = null!;
    private Control _idle = null!;
    private bool _pending;
    private double _still;

    // Shaping, unpacking and painting take longer than a frame, so one job at a time does them behind the page.
    private Task<IqmData>? _work;
    private (Task<long> Task, Action<long> Done)? _saving;
    private Action? _next;
    private bool _leaving;

    // What was being made when the page closed, and the model worn then: the page opens where the player left it.
    private static (string Model, ForgeDesign Design, Stack<ForgeDesign> Past, Stack<ForgeDesign> Future, ForgeDesign? Other)? _kept;

    // The character while a person is being made, and the person while a character is.
    private ForgeDesign? _other;

    // The design of the model the player wears, when it is one that can be edited here.
    private ForgeDesign? _wornDesign;
    private static string WornModel => MenuState.Cvars.GetString("_cl_playermodel");
    private string _lastExport = "",
        _source = "";
    private int _vertices;
    private bool _broken; // the last model could not be built, and the status line says why
    private static string Help =>
        Localization.Tr("Drag to turn    /    Right drag to move    /    Scroll to zoom    /    Q and E for the steps");

    // The team colour on show, or empty for the outfit's own paint.
    private string _team = "";
    private Color TeamColor => _team == "" ? Colors.White : new Color(_team);
    private static readonly string[] Actions =
    [
        "Inspect",
        "Idle",
        "Run",
        "Jump",
        "Taunt",
        "Crouch",
        "Draw",
        "Fire",
        "Strafe left",
        "Strafe right",
        "Melee",
        "Backpedal",
        "Crouch walk",
        "Crouch jump",
        "Hit",
        "Fall",
        "Collapse",
    ];
    private static readonly int[] Groups =
    [
        7,
        7,
        13,
        8,
        12,
        6,
        2,
        11,
        15,
        16,
        23,
        14,
        4,
        5,
        9,
        0,
        1,
    ];
    private static readonly string[] Weapons =
    [
        "",
        "laser",
        "shotgun",
        "uzi",
        "gl",
        "minelayer",
        "electro",
        "crylink",
        "nex",
        "hagar",
        "rl",
        "arc",
        "campingrifle",
        "fireball",
        "seeker",
    ];
    private static readonly string[] WeaponsText =
    [
        "No weapon",
        "Blaster",
        "Shotgun",
        "Machine gun",
        "Mortar",
        "Mine layer",
        "Electro",
        "Crylink",
        "Vortex",
        "Hagar",
        "Devastator",
        "Arc",
        "Rifle",
        "Fireball",
        "Seeker",
    ];
    private static readonly string[] Swatches =
    [
        "eff3fc",
        "98a6af",
        "354557",
        "171c22",
        "644938",
        "995237",
        "ff753c",
        "ffc54c",
        "b9383d",
        "bb3684",
        "9043db",
        "224ba0",
        "24878f",
        "659548",
    ];
    public ForgePage(string preset = "")
    {
        _wornDesign = ReadWorn();
        if (preset == "" && _kept is { } kept && kept.Model == WornModel)
        {
            (_, _d, _past, _future, _other) = kept;
            return;
        }
        if (preset.StartsWith('@'))
            LoadShots(preset[1..]);
        _d = _catalog
            .Presets.FirstOrDefault(k => k.Key.Equals(preset, StringComparison.OrdinalIgnoreCase))
            .Value?.Copy()
            ?? (preset == "" ? _wornDesign : null)?.Copy()
            ?? _catalog.Presets["Meridian"].Copy();
    }

    /// <summary>The character the player wears: a built-in one, or the recipe inside an exported pack.</summary>
    private ForgeDesign? ReadWorn()
    {
        string current = WornModel;
        if (ForgeModels.SlugOf(current) is { } slug)
            return _catalog.Presets.Values.FirstOrDefault(p => ForgeBuiltins.Slug(p.Name) == slug);
        if (
            !current.StartsWith("models/player/forge_")
            || !current.EndsWith(".iqm")
            || !Files.Exists(current[..^4] + ".forge")
        )
            return null;
        try
        {
            return _catalog.Decode(Files.ReadText(current[..^4] + ".forge"));
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Unable to edit current character: {ex.Message}");
            return null;
        }
    }

    private static VxButton Button(string title, Action run, bool primary = false, int size = 3) =>
        new(title, primary ? VxButton.Kind.Primary : VxButton.Kind.Plain, size, run);

    private static Label Title(string title) => Vx.T(title, Vx.Face.Bold, 23, Vx.Cyan);

    private static T Expand<T>(T c)
        where T : Control
    {
        c.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return c;
    }

    private static void Clear(Control c)
    {
        foreach (Node child in c.GetChildren())
        {
            c.RemoveChild(child);
            child.QueueFree();
        }
    }

    protected override void Build()
    {
        // The cards want room; a narrow window gives more of what it has to the character.
        float left = 330,
            right = Mathf.Clamp(Wide * .31f, 740, 784);
        AddChild(
            new ColorRect { Color = new Color("08111d"), MouseFilter = MouseFilterEnum.Ignore }.At(
                0,
                0,
                0,
                0
            )
        );
        _name = VxControl.Search(_d.Name, "Character name", 260, null);
        _name.CustomMinimumSize = new(Vx.F(260), Vx.F(44));
        _name.MaxLength = 24;
        _name.TextChanged += s => _d.Name = string.IsNullOrWhiteSpace(s) ? "Unnamed" : s;
        _name.TextSubmitted += _ => _name.ReleaseFocus();
        _name.TooltipText = Localization.Tr("The name of this character");
        _state = Vx.Data("", Vx.Face.Semi, 19, Vx.Muted);
        VxButton share = null!;
        share = Button("Share & export", () => Share(share), size: 2);
        var header = Vx.Row(
            14,
            Button("Profile", () => Back(), size: 2),
            Vx.Gap(6),
            Vx.T("PLAYER FORGE", Vx.Face.Display, 34),
            Vx.Gap(10),
            _name,
            _undo = Button("Undo", () => History(false), size: 2)
                .With(b => b.TooltipText = Localization.Tr("Take back the last change") + " (Ctrl+Z)"),
            _redo = Button("Redo", () => History(true), size: 2)
                .With(b => b.TooltipText = Localization.Tr("Bring the change back") + " (Ctrl+Y)"),
            Vx.Spring(),
            _state,
            Vx.Gap(6),
            Button("Randomize", () => Randomize(true), size: 2)
                .With(b => b.TooltipText = Localization.Tr("A whole new look") + " (R)"),
            share,
            Button("Wear", () => WhenReady(() => Save(true), true), true, 2)
                .With(b => b.TooltipText = Localization.Tr("Save this character and play as it"))
        );
        AddChild(header.At(32, 10, 32, null, h: 68));
        _rail = Vx.Col(6);
        _rail.SizeFlagsVertical = SizeFlags.ExpandFill;
        Area(
            Vx.Pad(Vx.Scroll(_rail), 14, 16, 14, 16),
            24,
            96,
            null,
            74,
            w: left - 24,
            fill: Vx.Side
        );
        _head = Vx.Row(10);
        _foot = Vx.Row(10);
        _panel = Vx.Col(14);
        _scroll = Vx.Scroll(Vx.Pad(_panel, 0, 0, 14, 0)); // room for the scroll bar beside the rows
        _scroll.SizeFlagsVertical = SizeFlags.ExpandFill;
        Area(
            Vx.Pad(Vx.Col(14, _head, _scroll, _foot), 24, 18, 12, 16),
            null,
            96,
            24,
            74,
            w: right - 24,
            fill: Vx.Side
        );

        var studio = new Control();
        var bg = new VxItem(0, 0, x =>
        {
            var center = x.Size * .5f;
            Vx.GradientFill(x, x.Box, new Color("243950"), new Color("0a1421"), true);
            float radius = x.Size.Y * .48f;
            for (int i = 0; i < 3; i++)
                x.DrawArc(
                    center,
                    radius * (.66f + i * .13f),
                    0,
                    Mathf.Tau,
                    128,
                    Vx.Light(.06f),
                    1,
                    true
                );
            for (int i = -1; i <= 1; i += 2)
            for (int j = -8; j <= 8; j++)
            {
                var p = center + new Vector2(i * (center.X - Vx.F(28)), j * Vx.F(34));
                x.DrawLine(p, p + new Vector2(i * Vx.F(j % 4 == 0 ? 15 : 6), 0), Vx.Light(.3f), 1);
            }
        }) { ClipContents = true, MouseFilter = MouseFilterEnum.Ignore };
        studio.AddChild(bg.At(0, 0, 0, 0));
        _stage = new ForgeStage();
        studio.AddChild(_stage.At(0, 0, 0, 0));
        _loading = Vx.T("Getting your character ready...", Vx.Face.Semi, 24, Vx.Muted);
        _loading.HorizontalAlignment = HorizontalAlignment.Center;
        _loading.VerticalAlignment = VerticalAlignment.Center;
        _loading.MouseFilter = MouseFilterEnum.Ignore;
        _loading.Visible = _vertices == 0;
        studio.AddChild(_loading.At(0, 0, 0, 0));
        _stats = Vx.Data("", Vx.Face.Semi, 19, Vx.Muted);
        _stats.Visible = false;
        studio.AddChild(_stats.At(22, 16, 12, null, h: 27));
        var controls = Vx.Row(
            7,
            Button("Front", () => _stage.Turn(0)),
            Button("Side", () => _stage.Turn(90)),
            Button("Back", () => _stage.Turn(180)),
            Button("Spin", () => _stage.Spin = !_stage.Spin),
            Button("Whole body", () => Aim("")),
            Vx.Spring(),
            Vx.T("Team color", Vx.Face.Semi, 18, Vx.Muted),
            Vx.Gap(4)
        );
        _teams = Vx.Row(5);
        foreach (var (hex, name) in TeamColors)
            _teams.AddChild(
                Chip(hex, () => _team == hex, () =>
                    {
                        SetTeam(hex);
                        if (Step == TeamLook)
                            RenderPanel();
                    })
                    .With(c => c.TooltipText = Localization.Tr(name))
            );
        controls.AddChild(_teams);
        // The figure may stand behind the tools, so they bring a ground of their own.
        studio.AddChild(
            new VxItem(0, 0, x => Vx.GradientFill(x, x.Box, new Color("0a142100"), new Color("0a1421e6"), true))
            {
                MouseFilter = MouseFilterEnum.Ignore,
            }.At(0, null, 0, 0, h: 92)
        );
        studio.AddChild(controls.At(18, null, 18, 18, h: 38));
        AddChild(studio.At(left + 16, 96, right + 16, 142));
        _pause = Button("Pause", Pause);
        _pause.TooltipText = Localization.Tr("Stop to look at a single moment") + " (Space)";
        _timeline = Expand(
            new HSlider
            {
                MinValue = 0,
                MaxValue = _stage.Frames - 1,
                Step = .01,
            }
        );
        _timeline.ValueChanged += v =>
        {
            _stage.Frame = (float)v;
            if (!_stage.Paused)
                Pause();
        };
        _counter = Vx.Data("", Vx.Face.Semi, 19);
        _timeline.Visible = _counter.Visible = false;
        _idle = Vx.Spring();
        var timeline = Vx.Row(12, _pause, Picker(Actions, 0, i =>
            {
                _stage.Relaxed = i == 0;
                _stage.Action = Groups[i];
                _stage.Frame = 0;
                _timeline.SetValueNoSignal(0); // a shorter range would move it, which counts as dragging it
                _timeline.MaxValue = _stage.Frames - 1;
            }), _timeline, _counter, _idle, Picker(WeaponsText, 0, i => _stage.Arm(Weapons[i])));
        AddChild(timeline.At(left + 20, null, right + 20, 78, h: 48));
        _status = Vx.Data(
            Help,
            Vx.Face.Semi,
            20,
            Vx.Muted
        );
        AddChild(_status.At(32, null, 32, 13, h: 40));
        RenderPanel();
        _stage.Team = TeamColor;
        _pending = true;
    }

    public override void _ExitTree()
    {
        if (_import == null && _shots == null)
            _kept = (WornModel, _d, _past, _future, _other);
    }

    // The menu takes the page out and puts it back when the window changes size, so only the end of the page counts.
    public override void _Notification(int what)
    {
        if (what != NotificationPredelete || _leaving)
            return;
        _leaving = true;
        // A pack has to be finished to be worn; a picture nobody will see does not.
        Quiet(_saving?.Task);
        Finish();
        _paint.Interrupt();
        // Release the stage's ArrayMeshes and SubViewport resources BEFORE disposing ForgePaint materials
        // so the meshes no longer hold native Ref<ShaderMaterial> keeping ~500 MB of 4K Forge textures pinned in VRAM.
        if (IsInstanceValid(_stage))
            _stage.ReleaseResources();
        var paint = _paint;
        if (_work is { IsCompleted: false } work)
            work.ContinueWith(_ => Callable.From(paint.Dispose).CallDeferred());
        else
            paint.Dispose();
    }

    /// <summary>Wait for the jobs that read the paint and the design, before either is replaced.</summary>
    private void Halt()
    {
        _paint.Interrupt();
        Quiet(_saving?.Task);
        Quiet(_work);
        _work = null;
    }

    /// <summary>Mount and wear the pack that has just been written.</summary>
    private void Finish()
    {
        if (_saving is not { Task.IsCompleted: true } saved)
            return;
        _saving = null;
        try
        {
            saved.Done(saved.Task.GetAwaiter().GetResult());
        }
        catch (Exception e)
        {
            ErrorMessage(e);
        }
    }

    /// <summary>Run this once the stage shows the design as it is now.</summary>
    /// <param name="bare">The job takes the character's portrait, which shows it without the hat and cape of the
    /// moment.</param>
    private void WhenReady(Action act, bool bare = false)
    {
        _next = act;
        _bare = bare ? 1 : 0;
        if (!Settled)
            _status.Text = Localization.Tr("Finishing the character first...");
    }

    // Pictures drawn since the hat and cape came off for a portrait, counting from 1; 0 while they may be on.
    private int _bare;

    private bool Settled => _work == null && !_pending && _saving == null && _still > .05;

    private static void Quiet(Task? task)
    {
        try
        {
            task?.Wait();
        }
        catch (AggregateException) { }
    }

    private void Details()
    {
        string origin = _import == null ? "Vortex Arena catalog" : _source;
        string info =
            $"{origin}\n{_stats.Text}\n{_vertices:N0} vertices   /   Erebus skeleton   /   {(_d.Pick("Moves") is { Length: > 0 } moves ? moves : "Steady")} movement";
        info +=
            "\n\nPlayer packs contain three levels of detail, equipment, textures and animation groups.";
        if (_import == null)
            info += " The pack includes an editable recipe.";
        else
            info += " Keep the source file to edit the imported mesh again.";
        if (_lastExport.Length > 0)
            info += "\n\nLast player pack\n" + _lastExport;
        info +=
            "\n\nInstall the same player pack on the server and other clients to share your look.";
        Host.Ask(
            "MODEL DETAILS",
            info,
            (_stats.Visible ? "Hide numbers" : "Show numbers", ToggleNumbers),
            ("Close", () => { })
        );
    }

    private void ToggleNumbers() => _stats.Visible = !_stats.Visible;

    /// <summary>What can be done with a character besides wearing it.</summary>
    private void Share(Control from)
    {
        (string Title, Action Do)[] ways =
        [
            ("Copy code", CopyCode),
            ("Paste code", Paste),
            ("Import a model or character file", Import),
            ("Save a picture", Picture),
            ("Export for a 3D editor (GLB)", () => WhenReady(ExportGlb)),
            ("Export player pack (PK3)", () => WhenReady(() => Save(false), true)),
            ("Try it in a test match", () => WhenReady(() => Save(false, true), true)),
            ("Model details", Details),
        ];
        Host.Pick(from, [.. ways.Select(w => Localization.Tr(w.Title))], -1, i => ways[i].Do());
    }

    /// <summary>Say beside Wear whether the character on show is the one the player has on.</summary>
    private void ShowState()
    {
        bool worn = _import == null && _wornDesign != null && Same(_d, _wornDesign);
        _state.Text = Localization.Tr(worn ? "You are wearing this" : "Not worn yet");
        _state.AddThemeColorOverride("font_color", worn ? Vx.Green : Vx.Muted);
        (_undo.Disabled, _redo.Disabled) = (_past.Count == 0, _future.Count == 0);
        _undo.QueueRedraw();
        _redo.QueueRedraw();
    }

    /// <summary>A color, or for an empty one the outfit's own paint.</summary>
    private static void Swatch(VxItem x, Rect2 box, string hex)
    {
        if (hex == "")
        {
            x.DrawColoredPolygon([box.Position, new(box.End.X, box.Position.Y), new(box.Position.X, box.End.Y)], Vx.Frost);
            Vx.Outline(x, box, Vx.A(Vx.Frost, .5f), 1);
        }
        else
            x.DrawRect(box, new Color(hex));
    }

    private static VxItem Chip(string hex, Func<bool> active, Action click) =>
        new(
            31,
            31,
            x =>
            {
                Swatch(x, x.Box.Grow(-Vx.F(4)), hex);
                if (active() || x.Hot)
                    Vx.Outline(x, x.Box, Vx.Frost, Vx.L(2));
            },
            click
        );

    private VxButton Picker(string[] labels, int current, Action<int> changed)
    {
        labels = [.. labels.Select(Localization.Tr)];
        string Face(int i) => Vx.Shorten(labels[i], Vx.Face.Display, 18, Vx.F(183)) + "  +";
        VxButton button = null!;
        button = new(Face(current), VxButton.Kind.Plain, 3, () =>
            Host.Pick(button, labels, current, i =>
            {
                current = i;
                button.Caption = Face(i);
                changed(i);
            }), translate: false);
        button.CustomMinimumSize = new Vector2(Vx.F(216), Vx.F(38));
        return button;
    }

    private void Pause()
    {
        _stage.Paused = !_stage.Paused;
        _pause.Caption = Localization.Tr(_stage.Paused ? "Play" : "Pause");
        // Single frames only matter while the picture stands still.
        _timeline.Visible = _counter.Visible = _stage.Paused;
        _idle.Visible = !_stage.Paused;
    }

    public override void Tick(double delta)
    {
        using var _ = Prof.Sample("forge.preview");
        if (Shoot())
            return;
        if (_work is { IsCompleted: true })
            Present();
        Finish();
        if (!IsVisibleInTree()) // that closed the page, or started a match
            return;
        if (_pending && _work == null && _saving == null)
            Refresh();
        // Once the player has left the controls alone for a moment, the close-up quality follows.
        _still = _work != null || _saving != null ? 0 : _still + delta;
        if (_next is { } act && Settled && _bare is 0 or > 3)
        {
            _next = null;
            act();
            _bare = 0;
            if (!IsVisibleInTree())
                return;
        }
        if (_still > .6)
            _paint.Sharpen();
        // Only on their own page: a cape hides the back of whoever is being dressed.
        bool worn = Step == HatCape && _bare == 0;
        _stage.Hat = worn ? PlayerCosmetics.HatId(MenuState.Cvars.GetString(PlayerCosmetics.HatCvar)) : 0;
        _stage.Cape = worn ? PlayerCosmetics.CapeId(MenuState.Cvars.GetString(PlayerCosmetics.CapeCvar)) : 0;
        if (_bare > 0)
            _bare++;
        _stage.Advance((float)delta, _d.Pick("Moves"), _d.Pick("Stance"));
        _timeline.SetValueNoSignal(_stage.Frame);
        _counter.Text = $"{(int)_stage.Frame + 1} / {_stage.Frames}";
    }

    private void Refresh()
    {
        _pending = false;
        _paint.Interrupt();
        var (d, paint, import) = (_d.Copy(), _paint, _import);
        if (_team == "")
            d.Team.Clear();
        _work = Task.Run(() =>
            _forge.Assemble(
                _forge.Dress(d, import),
                paint.Prepare(d, _forge, _catalog.Kits),
                d.Pick("Moves")
            )
        );
    }

    private void Present()
    {
        var work = _work!;
        _work = null;
        try
        {
            var mesh = work.GetAwaiter().GetResult();
            _stage.ShowModel(mesh, _paint.Upload(TeamColor));
            _vertices = mesh.VertexCount;
            _loading.Visible = false;
            if (_broken)
                Say(Help);
            _broken = false;
            ShowState();
            _stats.Text =
                $"{mesh.Triangles.Length / 3:N0} TRIANGLES     /     {mesh.Joints.Length} BONES     /     {mesh.Meshes.Length} MATERIALS";
        }
        catch (Exception e)
        {
            _broken = true;
            ErrorMessage(e);
        }
    }

    /// <summary>Bring the stage up to date now, for actions that read it.</summary>
    private void Settle()
    {
        Quiet(_saving?.Task);
        while (_work != null || _pending)
        {
            if (_work == null)
                Refresh();
            Quiet(_work);
            Present();
        }
    }

    private void ErrorMessage(Exception e)
    {
        Say(e.Message);
        GD.PushWarning(e.ToString());
    }

    private void Say(string text)
    {
        if (!_leaving)
            _status.Text = text;
    }

    private void Edit(Action change, bool rebuild = true)
    {
        _past.Push(_d.Copy());
        _future.Clear();
        change();
        _pending = true;
        if (rebuild)
            RenderPanel();
    }

    private void History(bool redo)
    {
        var from = redo ? _future : _past;
        if (!from.TryPop(out var prior))
            return;
        (redo ? _past : _future).Push(_d);
        bool person = Person;
        _d = prior;
        _pending = true;
        RenderPanel();
        if (Person != person)
            ShowStep();
    }

    public override bool Back()
    {
        Host.Go("profile");
        return true;
    }

    protected override bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.N:
                ToggleNumbers();
                break;
            case Key.D:
                Details();
                break;
            case Key.Space:
                Pause();
                break;
            case Key.R:
                Randomize(true);
                break;
            case Key.Key1:
                _stage.Turn(0);
                break;
            case Key.Key2:
                _stage.Turn(90);
                break;
            case Key.Key3:
                _stage.Turn(180);
                break;
            case Key.T:
                _stage.Spin = !_stage.Spin;
                break;
            case Key.Key0:
                Aim("");
                break;
            case Key.Q:
                Turn(-1);
                break;
            case Key.E:
                Turn(1);
                break;
            default:
                return false;
        }
        return true;
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (
            Host.Listening(this)
            && e is InputEventKey { Pressed: true, CtrlPressed: true, Echo: false } k
            && k.Keycode is Key.Z or Key.Y or Key.S or Key.O
        )
        {
            if (k.Keycode == Key.S)
                WhenReady(() => Save(false), true);
            else if (k.Keycode == Key.O)
                Import();
            else
                History(k.ShiftPressed || k.Keycode == Key.Y);
            GetViewport().SetInputAsHandled();
            return;
        }
        base._UnhandledKeyInput(e);
    }

    /// <summary>The shoulder buttons go through the steps, as they go through the tabs of other pages.</summary>
    public override void _UnhandledInput(InputEvent e)
    {
        if (
            e is not InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.LeftShoulder or JoyButton.RightShoulder } pad
            || !Host.Listening(this)
        )
            return;
        Turn(pad.ButtonIndex == JoyButton.LeftShoulder ? -1 : 1);
        GetViewport().SetInputAsHandled();
    }

    private void CopyCode()
    {
        if (_import != null)
        {
            _status.Text = Localization.Tr("Share imported characters as a PK3.");
            return;
        }
        DisplayServer.ClipboardSet(_d.Encode());
        _status.Text = Localization.Tr("Recipe copied. Paste it into Player Forge to recreate this character.");
    }

    private void Paste()
    {
        try
        {
            var design = _catalog.Decode(DisplayServer.ClipboardGet().Trim());
            ApplyDesign(design);
        }
        catch (Exception)
        {
            _status.Text = Localization.Tr("The clipboard does not contain a valid VF2 character code.");
        }
    }

    private void ExportGlb()
    {
        try
        {
            Settle();
            string path = UserPaths.Resolve("forge-" + Guid.NewGuid().ToString("N")[..10] + ".glb");
            _stage.ExportGlb(path, _paint.Portable(TeamColor));
            _status.Text = "Editable model saved to " + path;
        }
        catch (Exception e)
        {
            ErrorMessage(e);
        }
    }

    private void Picture()
    {
        try
        {
            string path = UserPaths.Resolve("forge-" + Guid.NewGuid().ToString("N")[..10] + ".png");
            using Image image = _stage.Shot();
            if (image.SavePng(path) != Error.Ok)
                throw new IOException("Could not save the picture.");
            _status.Text = "Picture saved to " + path;
        }
        catch (Exception e)
        {
            ErrorMessage(e);
        }
    }

    private void Save(bool wear, bool trial = false)
    {
        try
        {
            string? map = null;
            if (trial)
            {
                if (VortexMenu.InMatch)
                    throw new InvalidOperationException(
                        "Finish the current match before starting a test match."
                    );
                map = SingleplayerScreen.InstantMaps("dm").FirstOrDefault();
                if (map == null)
                    throw new InvalidOperationException(
                        "Test match needs a deathmatch map with bot waypoints."
                    );
            }
            if (_saving != null)
            {
                _status.Text = Localization.Tr("The last player pack is still being written.");
                return;
            }
            Settle();
            string id = Guid.NewGuid().ToString("N")[..14],
                stem = "models/player/forge_" + id;
            // A trial needs its pack for one match only: it stays out of the folder that is mounted at every start.
            string folder = trial ? UserPaths.Resolve("forgetrial") : UserPaths.GameDir;
            Directory.CreateDirectory(folder);
            if (trial)
                foreach (string old in Directory.GetFiles(folder, "forge_*.pk3*"))
                    Discard(old);
            string target = Path.Combine(folder, "forge_" + id + ".pk3");
            using var portrait = _stage.Shot();
            portrait.Resize(
                512,
                Math.Max(1, portrait.GetHeight() * 512 / portrait.GetWidth()),
                Image.Interpolation.Lanczos
            );
            byte[] face = portrait.SavePngToBuffer();
            var (d, paint, import) = (_d.Copy(), _paint, _import);
            _status.Text = Localization.Tr("Writing the player pack...");
            // The job names its materials after the pack; the stage is prepared again afterwards.
            _pending = true;
            _saving = (
                Task.Run(() =>
                {
                    var layers = _forge.Dress(d, import);
                    var name = paint.Prepare(d, _forge, _catalog.Kits, id);
                    var levels = new IqmData[3];
                    for (int i = 0; i < levels.Length; i++)
                        levels[i] = _forge.Assemble(layers, name, d.Pick("Moves"), i);
                    // Half a pack must never lie where the game would find it.
                    string part = target + ".part";
                    try
                    {
                        long length;
                        using (var file = new FileStream(part, FileMode.CreateNew, System.IO.FileAccess.ReadWrite))
                        {
                            ForgeExport.Pack(file, Files, _forge, levels, d, stem, paint.Encode(), face, import == null, trial);
                            length = file.Length;
                        }
                        File.Move(part, target);
                        return length;
                    }
                    catch
                    {
                        Discard(part);
                        throw;
                    }
                }),
                length => Saved(length, stem, target, wear, trial ? map : null)
            );
        }
        catch (Exception e)
        {
            ErrorMessage(e);
        }
    }

    private static void Discard(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still open somewhere
    }

    private void Saved(long length, string stem, string target, bool wear, string? map)
    {
        if (!Files.Mount(target))
            throw new IOException("Could not mount the player pack.");
        _lastExport = $"{length / 1048576f:F1} MB    /    {target}";
        Say("Saved " + _lastExport);
        if (map != null)
        {
            if (_leaving)
                return;
            CreateGameScreen.RaiseStartGame(
                new MatchConfig
                {
                    ForgeTrialModel = stem + ".iqm",
                    Map = map,
                    Gametype = "dm",
                    BotCount = 1,
                    TimeLimit = 5,
                }
            );
            return;
        }
        if (!wear)
            return;
        VxServers.Save("_cl_playermodel", stem + ".iqm");
        VxServers.Save("_cl_playerskin", "0");
        MenuState.SaveUserConfig();
        if (VortexMenu.InMatch)
            MenuCommand.Run(DialogMultiplayerProfile.ApplyCommand);
        if (!_leaving)
            Host.Go("profile");
    }
}
