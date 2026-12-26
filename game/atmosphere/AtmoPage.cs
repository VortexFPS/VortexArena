// One tab of the editor's Sky and Weather panel: a gallery of looks, and a control for every value of the chosen one.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>
/// Shows a <see cref="AtmoCatalog"/>. It holds no state of its own beyond what is on screen: the map's text goes in
/// through <see cref="Show"/>, and every finished change comes out of <see cref="Committed"/>.
/// </summary>
internal sealed partial class AtmoPage : VBoxContainer
{
    private const string AllLooks = "All", Mine = "Mine";

    private readonly AtmoCatalog _catalog;
    private readonly AtmoMyPresets _mine;
    private readonly AtmoThumbs? _thumbs;
    private readonly string _noun;

    private readonly LineEdit _search = new(), _name = new();
    private readonly HFlowContainer _categories = new();
    private readonly GridContainer _grid = new();
    private readonly Label _none = new(), _title = new(), _help = new();
    private readonly VBoxContainer _settings = new();
    private readonly ScrollContainer _settingsScroll;
    private readonly EditorHudButton _reset, _shuffle, _remove, _save, _delete;
    private readonly HBoxContainer _nameRow = new();
    private readonly List<Card> _cards = new();
    private readonly List<Row> _rows = new();
    private readonly List<(EditorHudButton Button, string Category)> _chips = new();

    private string _category = AllLooks, _text = "\0";
    private AtmoPreset? _preset;
    private AtmoValues? _values;
    private float _scale = 1f;
    private bool _quiet;

    private sealed record Card(EditorHudButton Button, string Text, string Title, string Category, string Words);

    /// <summary>A value is being dragged. Null means that the drag is over.</summary>
    public event Action<string?>? Previewed;

    /// <summary>The mapper chose this text for the map. Empty removes the sky or the weather.</summary>
    public event Action<string>? Committed;

    public AtmoPage(string noun, AtmoCatalog catalog, AtmoMyPresets mine, AtmoThumbs? thumbs, int columns)
    {
        _noun = noun;
        _catalog = catalog;
        _mine = mine;
        _thumbs = thumbs;
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ExpandFill;

        _search.PlaceholderText = $"Search {catalog.Presets.Count} {noun} presets";
        _search.ClearButtonEnabled = true;
        _search.TextChanged += _ => Filter();
        AddChild(_search);
        _categories.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(_categories);

        _grid.Columns = columns;
        _grid.MouseFilter = MouseFilterEnum.Ignore;
        _grid.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var gallery = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        gallery.AddChild(_grid);
        _none.Text = "Nothing matches. Try another word or category.";
        _none.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        gallery.AddChild(_none);
        AddChild(Scroll(gallery, 1f));
        AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _title.ClipText = true;
        _title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddChild(_title);
        _help.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        AddChild(_help);

        var actions = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(actions);
        EditorHudButton Action(string label, string tip, Action run)
        {
            var b = new EditorHudButton(label, compact: true) { TooltipText = tip };
            b.Pressed += run;
            actions.AddChild(b);
            return b;
        }
        _reset = Action("Reset", "Put every value back to the preset's own.", () => Commit(_preset?.Id));
        _shuffle = Action("Shuffle", "Another arrangement of the same kind of world.", Shuffle);
        _shuffle.Visible = catalog.Schema.Find("seed") is not null;
        _save = Action("Save as…", "Keep this look under a name of your own.", () => ToggleName(!_nameRow.Visible));
        _delete = Action("Delete saved", "Remove this saved look from your list. Maps that use it keep it.", DeleteSaved);
        _remove = Action("Remove", noun == "sky" ? "Show the map's own sky again." : "No weather on this map.", () => Commit(""));

        _name.PlaceholderText = "Name";
        _name.MaxLength = 40;
        _name.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _name.TextSubmitted += _ => SaveMine();
        _nameRow.AddChild(_name);
        var keep = new EditorHudButton("Save", compact: true);
        keep.Pressed += SaveMine;
        _nameRow.AddChild(keep);
        _nameRow.Visible = false;
        AddChild(_nameRow);

        _settings.MouseFilter = MouseFilterEnum.Ignore;
        _settings.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddChild(_settingsScroll = Scroll(_settings, 1.15f));

        BuildSettings();
        BuildCards();
    }

    /// <summary>Put another row of controls above the values.</summary>
    public HFlowContainer AddRow()
    {
        var row = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(row);
        MoveChild(row, _nameRow.GetIndex());
        return row;
    }

    /// <summary>The chosen look with some of its values replaced, or null when there is none.</summary>
    public string? With(params ReadOnlySpan<(string Key, float Value)> changes)
    {
        if (_values is null || _preset is null)
            return null;
        AtmoValues next = _values.Clone();
        foreach ((string key, float value) in changes)
            next.Set(key, value);
        return TextOf(next);
    }

    private static ScrollContainer Scroll(Control content, float share)
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = share,
            CustomMinimumSize = new Vector2(0f, 90f),
        };
        scroll.AddChild(content);
        return scroll;
    }

    // ---- gallery -----------------------------------------------------------------------------------------------

    private void BuildCards()
    {
        foreach (Card c in _cards)
            c.Button.QueueFree();
        foreach ((EditorHudButton b, _) in _chips)
            b.QueueFree();
        _cards.Clear();
        _chips.Clear();
        foreach (AtmoPreset p in _catalog.Presets)
            AddCard(p.Id, p.Title, p.Category, p.Help, p.Id);
        foreach (AtmoSaved s in _mine.All)
            AddCard(s.Text, s.Name, Mine, "Your own look.", AtmoChoice.TryParse(s.Text, _catalog, out AtmoChoice c) ? c.PresetId : "");
        IEnumerable<string> names = _catalog.Categories.Prepend(AllLooks);
        if (_mine.All.Count > 0)
            names = names.Append(Mine);
        else if (_category == Mine)
            _category = AllLooks;
        foreach (string name in names)
        {
            var chip = new EditorHudButton(name, compact: true, scale: _scale);
            chip.Pressed += () =>
            {
                _category = name;
                Filter();
            };
            _categories.AddChild(chip);
            _chips.Add((chip, name));
        }
        Filter();
        Mark();
    }

    private void AddCard(string text, string title, string category, string help, string picture)
    {
        var button = new EditorHudButton(title, compact: true, scale: _scale)
        {
            TooltipText = $"{title}\n{help}",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipContents = true,
        };
        if (_thumbs is not null)
            _thumbs.Dress(button, picture, title, _scale);
        button.Pressed += () => Commit(text);
        _grid.AddChild(button);
        _cards.Add(new Card(button, text, title, category, $"{title} {category} {help} {picture.Replace('_', ' ')}"));
    }

    private void Filter()
    {
        string[] words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool any = false;
        foreach (Card c in _cards)
        {
            bool show = (_category == AllLooks || c.Category == _category)
                && words.All(w => c.Words.Contains(w, StringComparison.OrdinalIgnoreCase));
            c.Button.Visible = show;
            any |= show;
        }
        _none.Visible = !any;
        foreach ((EditorHudButton b, string category) in _chips)
            b.IsActive = category == _category;
    }

    private void Mark()
    {
        bool found = false;
        foreach (Card c in _cards)
            found |= c.Button.IsActive = c.Text == _text;
        // A changed preset still belongs to the card it came from.
        if (!found && _preset is not null)
            foreach (Card c in _cards)
                c.Button.IsActive = c.Text == _preset.Id;
    }

    // ---- values ------------------------------------------------------------------------------------------------

    private void BuildSettings()
    {
        bool first = true;
        foreach (IGrouping<string, AtmoParam> group in _catalog.Schema.Params.GroupBy(p => p.Group))
        {
            var box = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill, Visible = first };
            var head = new EditorHudButton(group.Key, first ? EditorIconId.ChevronDown : EditorIconId.ChevronRight, compact: true)
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ContentAlignment = BoxContainer.AlignmentMode.Begin,
            };
            head.Pressed += () =>
            {
                box.Visible = !box.Visible;
                head.SetIcon(box.Visible ? EditorIconId.ChevronDown : EditorIconId.ChevronRight);
            };
            _settings.AddChild(head);
            _settings.AddChild(box);
            _heads.Add(head);
            foreach (AtmoParam p in group)
            {
                Row row = p.Kind switch
                {
                    AtmoParamKind.Color => new ColorRow(this, p),
                    AtmoParamKind.Choice => new ChoiceRow(this, p),
                    _ => new NumberRow(this, p),
                };
                box.AddChild(row.Root);
                _rows.Add(row);
            }
            first = false;
        }
    }

    private readonly List<EditorHudButton> _heads = new();

    /// <summary>Show what the map holds. Cheap when nothing changed.</summary>
    public void Show(string text)
    {
        if (text == _text)
            return;
        _text = text;
        bool known = AtmoChoice.TryParse(text, _catalog, out AtmoChoice choice);
        _preset = known ? _catalog.Find(choice.PresetId) : null;
        _values = known ? choice.Resolve(_catalog) : null;
        Refresh();
        Mark();
    }

    /// <summary>Use a preset, by id or with changed values after it. False when there is no such preset.</summary>
    public bool Use(string text)
    {
        if (!AtmoChoice.TryParse(text, _catalog, out AtmoChoice choice))
            return false;
        _text = "\0";   // the page may not have followed the map while it was closed
        Commit(choice.ToString());
        return true;
    }

    private void Refresh()
    {
        bool on = _preset is not null && _values is not null;
        AtmoSaved saved = _mine.All.FirstOrDefault(s => s.Text == _text);
        bool changed = on && !_values!.Equals(_preset!.Values);
        _title.Text = !on ? (_noun == "sky" ? "The map's own sky" : "No weather") : saved.Name ?? _preset!.Title + (changed ? " (changed)" : "");
        _help.Text = on ? _preset!.Help : $"Choose a preset above to give this map a {_noun}.";
        _settingsScroll.Visible = on;   // without sliders the gallery takes the whole height
        _reset.Disabled = !changed;
        _shuffle.Disabled = _save.Disabled = _remove.Disabled = !on;
        _delete.Visible = saved.Name is not null;
        if (!on)
            return;
        _quiet = true;
        foreach (Row row in _rows)
            row.Read(_values!, _preset!.Values);
        _quiet = false;
    }

    private string TextOf(AtmoValues values) => AtmoChoice.From(_preset!, values).ToString();

    // Called by the rows. While a slider moves, the sky follows it and the map stays as it was.
    private void Changed(bool done)
    {
        if (_quiet || _values is null || _preset is null)
            return;
        string text = TextOf(_values);
        if (done)
            Commit(text);
        else
            Previewed?.Invoke(text);
    }

    private void Commit(string? text)
    {
        Previewed?.Invoke(null);
        if (text is null || text == _text)
            return;
        // Give the keyboard back, so that the undo key takes back this change and not the words in the search field.
        _search.ReleaseFocus();
        Committed?.Invoke(text);
        // Read it back from the map in the next frame, also when the map refused the change.
        _text = "\0";
    }

    private void Shuffle()
    {
        if (_values is null || _preset is null)
            return;
        AtmoValues next = _values.Clone();
        next.Set("seed", Random.Shared.Next(1, 999)); // capture-audit: map editor atmosphere panel randomize button
        Commit(TextOf(next));
    }

    private void ToggleName(bool open)
    {
        _nameRow.Visible = open;
        if (open)
            _name.GrabFocus();
        else
            _name.ReleaseFocus();
    }

    private void SaveMine()
    {
        if (_text.Length == 0 || !_mine.Save(_name.Text, _text))
            return;
        _name.Text = "";
        ToggleName(false);
        BuildCards();
        Refresh();
    }

    private void DeleteSaved()
    {
        if (_mine.All.FirstOrDefault(s => s.Text == _text).Name is { } name && _mine.Remove(name))
        {
            BuildCards();
            Refresh();
        }
    }

    public void ApplyScale(float scale)
    {
        _scale = scale;
        AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
        _settings.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
        _title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, scale));
        _title.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        foreach (Label l in new[] { _help, _none })
        {
            l.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale));
            l.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        }
        foreach (EditorHudButton b in _cards.Select(c => c.Button).Concat(_chips.Select(c => c.Button)).Concat(_heads)
            .Concat([_reset, _shuffle, _remove, _save, _delete]))
            b.HudScale = scale;
        foreach (Row row in _rows)
            row.ApplyScale(scale);
    }

    // ---- rows --------------------------------------------------------------------------------------------------

    private abstract class Row
    {
        protected readonly AtmoPage Page;
        protected readonly AtmoParam P;
        protected readonly Label Name = new() { ClipText = true, MouseFilter = MouseFilterEnum.Pass };
        protected readonly HBoxContainer Line = new() { MouseFilter = MouseFilterEnum.Pass };

        protected Row(AtmoPage page, AtmoParam p)
        {
            Page = page;
            P = p;
            Name.Text = p.Label;
            Line.TooltipText = $"{p.Help}\nRight-click to use the preset's value.";
            Line.AddChild(Name);
            Root = Line;
            Line.GuiInput += e =>
            {
                if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
                    UsePreset();
            };
        }

        public Control Root { get; protected set; }

        protected AtmoValues? Values => Page._values;

        private void UsePreset()
        {
            if (Values is null || Page._preset is null)
                return;
            Line.AcceptEvent();
            if (P.Kind == AtmoParamKind.Color)
                Values.SetColor(P, Page._preset.Values.GetColor(P));
            else
                Values.Set(P, Page._preset.Values.Get(P));
            Page.Changed(true);
        }

        public void Read(AtmoValues values, AtmoValues basis)
        {
            bool own = values.Format(P) != basis.Format(P);
            Name.AddThemeColorOverride(EditorHudStyle.PropFontColor, own ? EditorHudPalette.Accent : EditorHudPalette.Text);
            Put(values);
        }

        protected abstract void Put(AtmoValues values);

        public virtual void ApplyScale(float s)
        {
            Line.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
            Name.CustomMinimumSize = new Vector2(EditorHudStyle.Px(122, s), 0f);
            Name.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        }

        // A slider that reports a drag as many previews and one change.
        protected static HSlider Slide(float min, float max, float step, Action<float> move, Action<bool> tell)
        {
            var slider = new HSlider
            {
                MinValue = min, MaxValue = max, Step = step, FocusMode = FocusModeEnum.None, Scrollable = false, MouseFilter = MouseFilterEnum.Pass,
                SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            bool dragging = false;
            slider.DragStarted += () => dragging = true;
            slider.DragEnded += changed =>
            {
                dragging = false;
                if (changed)
                    tell(true);
            };
            slider.ValueChanged += v =>
            {
                move((float)v);
                tell(!dragging);
            };
            return slider;
        }
    }

    private sealed class NumberRow : Row
    {
        private readonly HSlider _slider;
        private readonly Label _value = new() { HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = MouseFilterEnum.Ignore };

        public NumberRow(AtmoPage page, AtmoParam p) : base(page, p)
        {
            float span = p.Max - p.Min, step = span > 100f ? 1f : span > 20f ? 0.1f : span > 2f ? 0.02f : 0.005f;
            _slider = Slide(p.Min, p.Max, step, v =>
            {
                if (page._quiet)
                    return;
                Values?.Set(p, v);
                Say(v);
            }, page.Changed);
            Line.AddChild(_slider);
            Line.AddChild(_value);
        }

        private void Say(float v)
            => _value.Text = v.ToString(MathF.Abs(v) >= 100f ? "0" : "0.##", CultureInfo.InvariantCulture) + (P.Unit.Length > 0 && P.Unit is not ("°" or "×" or "%") ? " " : "") + P.Unit;

        protected override void Put(AtmoValues values)
        {
            _slider.SetValueNoSignal(values.Get(P));
            Say(values.Get(P));
        }

        public override void ApplyScale(float s)
        {
            base.ApplyScale(s);
            _value.CustomMinimumSize = new Vector2(EditorHudStyle.Px(58, s), 0f);
            _value.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
            _value.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        }
    }

    private sealed class ChoiceRow : Row
    {
        private readonly EditorHudButton[] _buttons;

        public ChoiceRow(AtmoPage page, AtmoParam p) : base(page, p)
        {
            var flow = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            Line.AddChild(flow);
            _buttons = new EditorHudButton[p.Choices.Length];
            for (int i = 0; i < _buttons.Length; i++)
            {
                int pick = i;
                string words = p.Choices[i].Replace('_', ' ');
                _buttons[i] = new EditorHudButton(char.ToUpperInvariant(words[0]) + words[1..], compact: true) { TooltipText = p.Help };
                _buttons[i].Pressed += () =>
                {
                    if (Values?.Set(p, pick) == true)
                        page.Changed(true);
                };
                flow.AddChild(_buttons[i]);
            }
        }

        protected override void Put(AtmoValues values)
        {
            for (int i = 0; i < _buttons.Length; i++)
                _buttons[i].IsActive = i == values.GetChoice(P);
        }

        public override void ApplyScale(float s)
        {
            base.ApplyScale(s);
            foreach (EditorHudButton b in _buttons)
                b.HudScale = s;
        }
    }

    // A swatch that opens three sliders under itself. A pop-up colour picker would sit outside the panel, where
    // a click also reaches the map.
    private sealed class ColorRow : Row
    {
        private readonly Button _swatch = new() { FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        private readonly StyleBoxFlat _paint = new();
        private readonly VBoxContainer _more = new() { Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        private readonly HSlider[] _parts = new HSlider[3];
        private readonly Label[] _names = new Label[3];

        public ColorRow(AtmoPage page, AtmoParam p) : base(page, p)
        {
            _paint.SetCornerRadiusAll(3);
            foreach (StringName state in new[] { EditorHudStyle.PropNormal, EditorHudStyle.PropHover, EditorHudStyle.PropPressed })
                _swatch.AddThemeStyleboxOverride(state, _paint);
            _swatch.TooltipText = $"{p.Help}\nClick to change the colour.";
            _swatch.Pressed += () => _more.Visible = !_more.Visible;
            Line.AddChild(_swatch);
            string[] names = ["  Hue", "  Saturation", "  Brightness"];
            for (int i = 0; i < 3; i++)
            {
                _parts[i] = Slide(0f, i == 0 ? 360f : 100f, 1f, _ => Mix(), page.Changed);
                _names[i] = new Label { Text = names[i], MouseFilter = MouseFilterEnum.Ignore };
                var line = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
                line.AddChild(_names[i]);
                line.AddChild(_parts[i]);
                _more.AddChild(line);
            }
            var both = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            both.AddChild(Line);
            both.AddChild(_more);
            Root = both;
        }

        private void Mix()
        {
            if (Page._quiet)
                return;
            Color c = Color.FromHsv((float)_parts[0].Value / 360f, (float)_parts[1].Value / 100f, (float)_parts[2].Value / 100f);
            Values?.SetColor(P, new NVec3(c.R, c.G, c.B));
            _paint.BgColor = c;
        }

        protected override void Put(AtmoValues values)
        {
            NVec3 v = values.GetColor(P);
            var c = new Color(v.X, v.Y, v.Z);
            _paint.BgColor = c;
            c.ToHsv(out float h, out float s, out float b);
            // Grey has no hue. Keep the slider where the mapper left it.
            if (s > 0.004f && b > 0.004f)
                _parts[0].SetValueNoSignal(h * 360f);
            if (b > 0.004f)
                _parts[1].SetValueNoSignal(s * 100f);
            _parts[2].SetValueNoSignal(b * 100f);
        }

        public override void ApplyScale(float s)
        {
            base.ApplyScale(s);
            _swatch.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(16, s));
            foreach (Label l in _names)
            {
                l.CustomMinimumSize = new Vector2(EditorHudStyle.Px(122, s), 0f);
                l.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
            }
        }
    }
}
