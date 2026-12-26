using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using Godot;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Game.Menu;

/// <summary>In-match laboratory for bot defaults, learned-policy selection, and HERE-directed test bots.</summary>
public partial class DialogBotPolicies : MenuScreen
{
    private const string BookmarkCvar = "menu_bot_policy_bookmarks";
    private const string SortCvar = "menu_bot_policy_sort";
    private Tree _tree = null!;
    private Label _details = null!, _status = null!, _count = null!;
    private Button _apply = null!, _bookmark = null!, _refresh = null!;
    private OptionButton _sort = null!;
    private IReadOnlyList<PolicyCatalog.Entry> _policies = Array.Empty<PolicyCatalog.Entry>();
    private Task<IReadOnlyList<PolicyCatalog.Entry>>? _scan;

    protected override void BuildUi()
    {
        Name = "DialogBotPolicies";
        MenuState.Cvars.Register(BookmarkCvar, "");
        MenuState.Cvars.Register(SortCvar, "ranking");

        var margin = new MarginContainer();
        margin.SetAnchorsPreset(LayoutPreset.FullRect);
        foreach (string side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
            margin.AddThemeConstantOverride(side, 32);
        AddChild(margin);
        var root = Column(18);
        margin.AddChild(root);
        root.AddChild(MakeTitle("Bot Brain"));
        _status = Wrapped("");
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _status.AddThemeColorOverride("font_color", MenuSkin.Bright);
        root.AddChild(_status);
        root.AddChild(new HSeparator());

        var body = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 28);
        root.AddChild(body);
        var settings = Column(12);
        settings.SizeFlagsStretchRatio = 0.48f;
        body.AddChild(settings);
        var group = new ButtonGroup();
        settings.AddChild(Heading("Movement"));
        settings.AddChild(Widgets.RadioButton("bot_neural", "1", "Neural", group, "Use the selected model for movement"));
        settings.AddChild(Widgets.RadioButton("bot_neural", "0", "Classic", group, "Follow the waypoint network"));
        settings.AddChild(new HSeparator());
        settings.AddChild(Heading("Neural assistance"));
        settings.AddChild(Widgets.CheckBox("bot_neural_expert_aim_ownership", "Expert Combat Aiming",
            "Let the expert combat logic aim and fire while the model steers."));
        settings.AddChild(Widgets.CheckBox("bot_neural_settle_guard", "Calm Arrival Settle Guard",
            "Stop small corrective movements once a bot reaches its destination."));
        settings.AddChild(Widgets.CheckBox("bot_neural_bake", "Auto-Bake NavField",
            "Build and cache map navigation data when a matching field is missing."));
        settings.AddChild(Widgets.CheckBox("bot_neural_tracefan", "Dynamic obstacle vision",
            "Check for moving doors, lifts and players."));
        settings.AddChild(MakeRow("Rate (Hz)", Widgets.Slider("bot_neural_hz", 10, 36, 1,
            "The bundled policy trained at 16 decisions per second."), 110));
        settings.AddChild(new HSeparator());
        settings.AddChild(Heading("Match settings"));
        settings.AddChild(MakeRow("Bots", Widgets.Slider("bot_number", 0, 63, 1), 110));
        settings.AddChild(MakeRow("Skill", Widgets.Slider("skill", 0, 20, 1), 110));
        settings.AddChild(Widgets.CheckBox("bot_nofire", "No combat fire"));

        body.AddChild(new VSeparator());
        var models = Column(12);
        body.AddChild(models);
        models.AddChild(Heading("Neural models"));
        var tools = new HBoxContainer();
        tools.AddThemeConstantOverride("separation", 12);
        _sort = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _sort.AddItem("Best first");
        _sort.AddItem("Bookmarks first");
        _sort.AddItem("Newest first");
        _sort.AddItem("Model name");
        _sort.ItemSelected += i =>
        {
            MenuState.Cvars.Set(SortCvar, i switch { 1 => "bookmarks", 2 => "newest", 3 => "name", _ => "ranking" });
            MenuState.Cvars.MarkArchived(SortCvar);
            Populate(SelectedPath());
        };
        tools.AddChild(_sort);
        _refresh = MakeButton("Refresh Models", () => RefreshPolicies(true));
        tools.AddChild(_refresh);
        models.AddChild(tools);

        _tree = new Tree
        {
            Columns = 4, HideRoot = true, SelectMode = Tree.SelectModeEnum.Row,
            ColumnTitlesVisible = true, SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _tree.AddThemeConstantOverride("v_separation", 12);
        string[] titles = { "Model", "Format", "Arrival", "Modified" };
        int[] widths = { 40, 23, 15, 22 };
        for (int i = 0; i < titles.Length; i++)
        {
            _tree.SetColumnTitle(i, titles[i]);
            _tree.SetColumnExpandRatio(i, widths[i]);
            _tree.SetColumnClipContent(i, true);
        }
        _tree.ItemSelected += UpdateDetails;
        _tree.ItemActivated += ApplySelected;
        models.AddChild(_tree);
        _count = Wrapped("");
        models.AddChild(_count);
        _details = Wrapped("");
        _details.CustomMinimumSize = new Vector2(0, 78);
        models.AddChild(_details);
        _apply = MakeButton("Use selected model", ApplySelected);
        _bookmark = MakeButton("Bookmark", ToggleBookmark);
        models.AddChild(MakeButtonBar(_apply, _bookmark));

        root.AddChild(new HSeparator());
        var directed = new HBoxContainer();
        directed.AddThemeConstantOverride("separation", 20);
        var spawn = MakeButton("Spawn test bot", () => MenuCommand.Run("cmd bot_directed_add"));
        spawn.Disabled = MenuCommand.BotStatus?.Invoke() is null;
        directed.AddChild(spawn);
        directed.AddChild(Widgets.CheckBox("bot_directed_weapon_movement", "Allow movement weapons"));
        var hint = Wrapped("In a hosted match, press P to set the test bot's destination. It ignores combat.");
        hint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        hint.SizeFlagsStretchRatio = 2;
        directed.AddChild(hint);
        root.AddChild(directed);
        root.AddChild(MakeButtonBar(MakeButton("Back", GoBack)));

        var timer = new Godot.Timer { WaitTime = 0.25, Autostart = true };
        timer.Timeout += RefreshStatus;
        AddChild(timer);
        RefreshPolicies(false);
    }

    private static VBoxContainer Column(int gap)
    {
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", gap);
        return box;
    }

    private static Label Heading(string text)
    {
        Label label = MakeHeader(text);
        label.AddThemeColorOverride("font_color", Accent);
        label.AddThemeFontSizeOverride("font_size", 22);
        return label;
    }

    private static Label Wrapped(string text)
    {
        Label label = MakeLabel(text);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        return label;
    }

    private HashSet<string> Bookmarks() => new(MenuState.Cvars.GetString(BookmarkCvar)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);

    private async void RefreshPolicies(bool reload)
    {
        if (_scan is not null) return;
        _refresh.Disabled = _apply.Disabled = _bookmark.Disabled = true;
        _count.Text = "Checking model files...";
        _scan = Task.Run(() => PolicyCatalog.Scan());
        RefreshStatus();
        var rows = await _scan;
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
        _policies = rows;
        _scan = null;
        _refresh.Disabled = false;
        _count.Text = $"{rows.Count} verified  /  Ranked by format, arrival rate and time.";
        Populate(ConfiguredPath());
        if (reload) MenuCommand.RefreshBotPolicy?.Invoke();
        RefreshStatus();
    }

    private static string ConfiguredPath()
    {
        string path = MenuState.Cvars.GetString("bot_neural_weights");
        return PolicyCatalog.IsAuto(path) ? "auto" : PolicyCatalog.ResolvePath(path);
    }

    private PolicyCatalog.Entry? Model(string? path) => path == "auto" ? _policies.FirstOrDefault()
        : _policies.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));

    private void RefreshStatus()
    {
        if (!IsVisibleInTree()) return;
        if (MenuCommand.BotStatus?.Invoke() is { } live)
            _status.Text = live;
        else if (MenuState.Cvars.GetFloat("bot_neural") == 0)
            _status.Text = "Classic waypoint steering";
        else if (_scan is not null)
            _status.Text = "Checking neural models...";
        else
        {
            string path = ConfiguredPath();
            string field = MenuState.Cvars.GetFloat("bot_neural_bake") != 0 ? "Auto-bake on map load" : "Cached fields only";
            _status.Text = Model(path) is { } p
                ? $"{(path == "auto" ? "Auto-Best" : "Pinned")}   /   {p.DisplayName}   /   {p.Architecture}   /   {p.Parameters:N0} parameters verified   /   {field}"
                : "No verified selection. Choose a compatible model or refresh the list.";
        }
    }

    private void Populate(string? selection)
    {
        HashSet<string> marks = Bookmarks();
        string sort = MenuState.Cvars.GetString(SortCvar);
        IEnumerable<PolicyCatalog.Entry> rows = sort switch
        {
            "bookmarks" => _policies.OrderByDescending(p => marks.Contains(p.Path)),
            "newest" => _policies.OrderByDescending(p => p.ModifiedUtc),
            "name" => _policies.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
            _ => _policies,
        };
        _tree.Clear();
        TreeItem root = _tree.CreateItem();
        TreeItem chosen = _tree.CreateItem(root);
        chosen.SetText(0, "Auto-Best");
        chosen.SetText(1, "Automatic");
        chosen.SetMetadata(0, "auto");
        foreach (PolicyCatalog.Entry p in rows)
        {
            TreeItem item = _tree.CreateItem(root);
            item.SetText(0, (marks.Contains(p.Path) ? "*  " : "") + p.ListName);
            item.SetTooltipText(0, $"{p.Label}\n{p.Path}");
            item.SetText(1, p.Architecture);
            item.SetText(2, p.ArrivalRate is double r ? $"{r:P1}" : "N/A");
            item.SetText(3, $"{p.ModifiedUtc.ToLocalTime():yyyy-MM-dd}");
            item.SetMetadata(0, p.Path);
            if (string.Equals(selection, p.Path, StringComparison.OrdinalIgnoreCase)) chosen = item;
        }
        chosen.Select(0);
        _tree.ScrollToItem(chosen);
        UpdateDetails();
        _sort.Select(sort switch { "bookmarks" => 1, "newest" => 2, "name" => 3, _ => 0 });
    }

    private string? SelectedPath()
    {
        TreeItem? selected = _tree.GetSelected();
        if (selected is null) return null;
        Variant meta = selected.GetMetadata(0);
        return meta.VariantType == Variant.Type.String ? meta.AsString() : null;
    }

    private void ApplySelected()
    {
        string? path = SelectedPath();
        if (_scan is not null || path is null || Model(path) is not { } p) return;
        if (p.Bundled && path != "auto" && PolicyCatalog.ResolvePath(NeuralBotService.DefaultWeightsPath) == path)
            path = NeuralBotService.DefaultWeightsPath;
        MenuState.Cvars.Set("bot_neural_weights", path);
        MenuState.Cvars.Set("bot_neural", "1");
        MenuState.Cvars.MarkArchived("bot_neural_weights");
        MenuState.Cvars.MarkArchived("bot_neural");
        MenuCommand.RefreshBotPolicy?.Invoke();
        RefreshStatus();
    }

    private void ToggleBookmark()
    {
        string? path = SelectedPath();
        if (path is null or "auto") return;
        HashSet<string> marks = Bookmarks();
        if (!marks.Add(path)) marks.Remove(path);
        MenuState.Cvars.Set(BookmarkCvar, string.Join(';', marks.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
        MenuState.Cvars.MarkArchived(BookmarkCvar);
        Populate(path);
    }

    private void UpdateDetails()
    {
        string? path = SelectedPath();
        var p = Model(path);
        _apply.Disabled = p is null || _scan is not null;
        _apply.Text = path == "auto" ? "Use Auto-Best" : "Use selected model";
        _bookmark.Disabled = _apply.Disabled || path == "auto";
        _bookmark.Text = path is not null && Bookmarks().Contains(path) ? "Remove bookmark" : "Bookmark";
        if (p is null)
        {
            _details.Text = "No compatible models found. Check data/neural, runs or VORTEX_POLICY_ROOT.";
            return;
        }
        string time = p.MeanArrivalSeconds is double t ? $"   /   {t:0.00} s mean arrival" : "";
        string stage = p.Stage > 0 ? $"Stage {p.Stage}   /   Update {p.Update:N0}" : "No stage data";
        string source = p.Bundled ? NeuralBotService.DefaultWeightsPath : p.Label;
        _details.Text = $"{p.DisplayName}   /   {p.Parameters:N0} parameters\n{stage}{time}\n{source}";
        _details.TooltipText = $"{p.Label}\n{p.Path}\n{p.Phase}   /   {p.StageSteps:N0} stage steps";
    }
}
