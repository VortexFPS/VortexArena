using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Bot brain &amp; neural models: switch between learned neural locomotion and classic waypoint steering, pick
/// Auto-Best or pin a discovered policy, verify model compatibility, and tune neural assists live.
/// </summary>
public sealed partial class BotBrainPage : VxPage
{
    private const string BookmarkCvar = "menu_bot_policy_bookmarks";
    private const string SortCvar = "menu_bot_policy_sort";
    private const float SideW = 580f, MaxTotal = 1960f, Gap = 24f;

    // Shared async catalog cache so Host a match, Instant action, and Settings show the resolved Auto-Best model
    // without blocking the UI thread on disk reads.
    private static readonly object s_cacheLock = new();
    private static IReadOnlyList<PolicyCatalog.Entry>? s_cached;
    private static bool s_scanning;
    public static int CatalogRevision { get; private set; }

    public override string Shot => "single";
    public override bool ShowsFirst => true;

    private IReadOnlyList<PolicyCatalog.Entry> _policies = Array.Empty<PolicyCatalog.Entry>();
    private readonly List<PolicyCatalog.Entry?> _rows = new(); // index 0 is null => Auto-Best
    private Task<IReadOnlyList<PolicyCatalog.Entry>>? _scan;
    private bool _verifying;
    private string _search = "", _selected = "auto", _verifyText = "", _seenState = "";
    private bool? _verifyOk;
    private int _sort; // 0 ranking, 1 name, 2 arch, 3 arrival, 4 modified, 5 bookmarks
    private bool _sortDown = true;
    private double _since;

    private Control _chipBar = null!;
    private Label _status = null!, _count = null!;
    private Label _detailTitle = null!, _detailMeta = null!, _detailPath = null!, _verifyLabel = null!;
    private VxTable _table = null!;
    private VxSegment _brainSeg = null!;
    private VxButton _apply = null!, _refresh = null!, _verify = null!, _bookmark = null!, _spawnTest = null!;
    private readonly List<VxSettingRow> _settingRows = new();

    // -------------------------------------------------------------------------------------- shared summary API

    /// <summary>Start a background model scan if one has not finished yet.</summary>
    public static void EnsureCatalogLoaded()
    {
        lock (s_cacheLock)
        {
            if (s_cached is not null || s_scanning) return;
            s_scanning = true;
        }
        _ = Task.Run(() =>
        {
            IReadOnlyList<PolicyCatalog.Entry> found = Array.Empty<PolicyCatalog.Entry>();
            try { found = PolicyCatalog.Scan(); }
            catch (Exception) { }
            lock (s_cacheLock)
            {
                s_cached = found;
                s_scanning = false;
                CatalogRevision++;
            }
        });
    }

    /// <summary>Compact model label for match setup and settings rows (never blocks on disk I/O).</summary>
    public static string ShortSelectionText()
    {
        if (MenuState.Cvars.GetFloat("bot_neural") == 0f)
            return Localization.Tr("Classic");
        EnsureCatalogLoaded();
        IReadOnlyList<PolicyCatalog.Entry>? cached;
        lock (s_cacheLock) cached = s_cached;
        string raw = MenuState.Cvars.GetString("bot_neural_weights");
        if (PolicyCatalog.IsAuto(raw))
        {
            PolicyCatalog.Entry? best = cached?.FirstOrDefault();
            return best is null ? Localization.Tr("Auto-Best") : $"{Localization.Tr("Auto-Best")} · {ShortModelName(best)}";
        }
        string resolved = PolicyCatalog.ResolvePath(raw);
        PolicyCatalog.Entry? match = cached?.FirstOrDefault(e => string.Equals(e.Path, resolved, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return ShortModelName(match);
        string file = Path.GetFileNameWithoutExtension(raw);
        return file.Length > 0 ? file : Localization.Tr("Pinned");
    }

    public static string ShortModelName(PolicyCatalog.Entry e) =>
        e.Bundled && e.DisplayName.EndsWith("  (bundled)", StringComparison.Ordinal)
            ? e.DisplayName[..^"  (bundled)".Length]
            : e.ListName;

    /// <summary>Build the shared Bot brain choice setting for Host a match, Instant action, and Settings.</summary>
    public static VxSetting BrainChoiceSetting() => new()
    {
        Type = VxSetting.Kind.Choice,
        Label = "Bot brain",
        Cvars = new[] { "bot_neural" },
        Help = "Neural uses a learned recurrent policy for movement. Classic follows the waypoint network. Changes apply live.",
        Options = { ("Neural (Best)", "1"), ("Classic", "0") },
        Set = v =>
        {
            VxServers.Save("bot_neural", v);
            MenuCommand.RefreshBotPolicy?.Invoke();
        },
    };

    /// <summary>Build the shared Neural model picker row that opens this page.</summary>
    public static VxSetting ModelPickerSetting(VortexMenu host) => new()
    {
        Type = VxSetting.Kind.Do,
        Label = "Neural model",
        Help = "Active neural locomotion policy. Open Bot brain to browse discovered models, verify weights, or tune assists.",
        Get = ShortSelectionText,
        When = () => VxSetting.Num("bot_neural") != 0f,
        Do = () => host.Go("singleplayer/botbrain"),
    };

    // -------------------------------------------------------------------------------------------------- layout

    protected override void Build()
    {
        MenuState.Cvars.Register(BookmarkCvar, "");
        MenuState.Cvars.Register(SortCvar, "ranking");
        LoadSortFromCvar();
        _selected = ConfiguredPath();
        lock (s_cacheLock)
        {
            if (s_cached is not null) _policies = s_cached;
        }

        float total = Mathf.Min(MaxTotal, Wide - 80f);
        float left = Mid(total);
        float listW = Mathf.Max(700f, total - SideW - Gap);

        // ---- Left column: live readiness, discovered models table, selected model details & actions
        VBoxContainer main = Vx.Col(0f);
        main.AddChild(VxPanel.Heading("Bot brain & models", "", out _count));

        _chipBar = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34)), MouseFilter = MouseFilterEnum.Ignore };
        _chipBar.Draw += PaintStatusChips;
        main.AddChild(_chipBar);
        main.AddChild(Vx.Gap(h: 8f));

        _status = Vx.Data("", Vx.Face.Semi, 19f, Vx.ChipText, wrap: true);
        main.AddChild(_status);
        main.AddChild(Vx.Gap(h: 16f));

        _table = new VxTable(52f)
        {
            Columns = new VxTable.Column[]
            {
                new("", 46f, 0, 5),
                new(Localization.Tr("Model"), 0f, -1, 1),
                new(Localization.Tr("Format"), 180f, -1, 2),
                new(Localization.Tr("Arrival"), 120f, 1, 3),
                new(Localization.Tr("Modified"), 155f, 1, 4),
            },
            ActionColumn = 0,
            Cell = PaintCell,
            SortKey = _sort,
            SortDown = _sortDown,
            Empty = Localization.Tr("No compatible models found."),
            OnSelect = OnTableSelect,
            OnActivate = _ => ApplySelected(),
            OnSort = OnSortColumn,
            OnCellPress = (row, col) => { if (col == 0) ToggleBookmarkAt(row); },
        };
        First = _table;
        main.AddChild(_table);

        main.AddChild(Vx.Gap(h: 14f));
        main.AddChild(Vx.Rule());
        main.AddChild(Vx.Gap(h: 14f));

        _detailTitle = Vx.Data("", Vx.Face.Display, 23f, Vx.Frost).Clip();
        _detailMeta = Vx.Data("", Vx.Face.Semi, 19f, Vx.ChipText, wrap: true);
        _detailPath = Vx.Data("", Vx.Face.Body, 17f, Vx.Muted, wrap: true);
        _verifyLabel = Vx.Data("", Vx.Face.Semi, 18f, Vx.Green, wrap: true);
        _verifyLabel.Visible = false;
        main.AddChild(Vx.Col(6f, _detailTitle, _detailMeta, _detailPath, _verifyLabel));
        main.AddChild(Vx.Gap(h: 14f));

        _apply = new VxButton("Use Auto-Best", VxButton.Kind.Primary, 2, ApplySelected, 220f);
        _refresh = new VxButton("Refresh models", VxButton.Kind.Plain, 2, () => RefreshPolicies(reload: true));
        _verify = new VxButton("Verify model", VxButton.Kind.Plain, 2, VerifySelected);
        _bookmark = new VxButton("Bookmark", VxButton.Kind.Plain, 2, ToggleBookmark);
        main.AddChild(Vx.Row(10f, _apply, _refresh, _verify, _bookmark));

        Area(Vx.Pad(main, 28f, 24f, 28f, 22f), left, Top, null, Bottom, w: listW);

        // ---- Right column: Brain switch, Neural assistance toggles, Match bots, Directed test bot
        VBoxContainer side = Vx.Col(0f);
        _settingRows.Clear();

        side.AddChild(VxPanel.Heading("Movement brain", "", out _));
        _brainSeg = new VxSegment(new[] { "Neural (Best)", "Classic" }, IsNeural ? 0 : 1, i => SetBrain(i == 0), stretch: true);
        side.AddChild(_brainSeg);
        side.AddChild(Vx.Pad(Vx.T("Neural uses the selected model for bot movement. Classic uses the waypoint network. Switches apply live.", Vx.Face.Body, 17f, Vx.Muted, wrap: true), 0f, 10f, 0f, 0f));

        side.AddChild(Vx.Gap(h: 24f));
        side.AddChild(VxPanel.Heading("Neural assistance", "", out _));
        AddSetting(side, VxSetting.Toggle("Expert combat aiming", "bot_neural_expert_aim_ownership",
            "Let the expert combat logic aim and fire while the model steers.").If("bot_neural"));
        AddSetting(side, VxSetting.Toggle("Calm arrival settle guard", "bot_neural_settle_guard",
            "Stop small corrective movements once a bot reaches its destination.").If("bot_neural"));
        AddSetting(side, VxSetting.Toggle("Auto-bake nav field", "bot_neural_bake",
            "Build and cache map navigation data when a matching field is missing.").If("bot_neural"));
        AddSetting(side, VxSetting.Toggle("Dynamic obstacle vision", "bot_neural_tracefan",
            "Check for moving doors, lifts and players.").If("bot_neural"));
        AddSetting(side, VxSetting.Slide("Decision rate", "bot_neural_hz", 10f, 36f, 1f,
            "The bundled policy trained at 16 decisions per second.", v => $"{v:0} Hz").If("bot_neural"));

        side.AddChild(Vx.Gap(h: 24f));
        side.AddChild(VxPanel.Heading("Match bots", "", out _));
        AddSetting(side, VxSetting.Choice("Number of bots", "bot_number", "Bots leave to make room as players join.",
            Enumerable.Range(0, CreateGameScreen.MenuMaxSlots).Select(i => (i.ToString(CultureInfo.InvariantCulture), i.ToString(CultureInfo.InvariantCulture))).ToArray()));
        AddSetting(side, VxSetting.Choice("Bot skill", "skill", "Overall bot difficulty preset (used when per-axis settings are Auto).",
            CreateGameScreen.BotSkillNames.Select((s, i) => (s, i.ToString(CultureInfo.InvariantCulture))).ToArray()));
        AddSetting(side, VxSetting.Choice("Tactics", BotDifficultyProfile.TacticsCvar,
            "Decision making, CTF team role coordination, human role detection, carrier cover, and Duel item timing.",
            BotDifficultyProfile.TacticsChoices));
        AddSetting(side, VxSetting.Choice("Weapon skill", BotDifficultyProfile.WeaponCvar,
            "Aim precision, tracking speed, scenario weapon selection, combos, and ammo awareness.",
            BotDifficultyProfile.WeaponChoices));
        AddSetting(side, VxSetting.Choice("Movement", BotDifficultyProfile.MovementCvar,
            "Bunnyhop speed, strafejumping, and corner air-control (with smooth human mouse motion).",
            BotDifficultyProfile.MovementChoices));
        AddSetting(side, VxSetting.Toggle("No combat fire", "bot_nofire", "Bots move without firing weapons."));

        side.AddChild(Vx.Gap(h: 24f));
        side.AddChild(VxPanel.Heading("Test bot", "", out _));
        AddSetting(side, VxSetting.Toggle("Allow movement weapons", "bot_directed_weapon_movement",
            "Allow a directed test bot to use blaster and rocket jumps."));
        _spawnTest = new VxButton("Spawn test bot", VxButton.Kind.Plain, 2, () => MenuCommand.Run("cmd bot_directed_add"))
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            Disabled = MenuCommand.BotStatus?.Invoke() is null,
        };
        side.AddChild(Vx.Pad(_spawnTest, 0f, 12f, 0f, 8f));
        side.AddChild(Vx.T("In a hosted match, press P to set the test bot's destination. It ignores combat.", Vx.Face.Body, 17f, Vx.Muted, wrap: true));

        Area(Vx.Scroll(Vx.Pad(side, 28f, 24f, 28f, 24f)), left + listW + Gap, Top, null, Bottom, w: SideW, fill: Vx.Side);

        Populate(_selected);
        RefreshPolicies(reload: false);
        RefreshStatus();
        _seenState = SnapshotState();
    }

    private void AddSetting(Container parent, VxSetting setting)
    {
        var row = new VxSettingRow(Host, setting, _ => { }, OnSettingChanged, left: 0f, right: 0f, wide: 240f, h: 48f)
        {
            TooltipText = Localization.Tr(setting.Help),
        };
        _settingRows.Add(row);
        parent.AddChild(row);
    }

    public override Control BarTools() => VxControl.Search(_search, "Find a model", 260f, t => { _search = t; Populate(_selected); });

    // --------------------------------------------------------------------------------------- state & scanning

    private static bool IsNeural => MenuState.Cvars.GetFloat("bot_neural") != 0f;

    private static string ConfiguredPath()
    {
        string path = MenuState.Cvars.GetString("bot_neural_weights");
        return PolicyCatalog.IsAuto(path) ? "auto" : PolicyCatalog.ResolvePath(path);
    }

    private void SetBrain(bool neural)
    {
        VxServers.Save("bot_neural", neural ? "1" : "0");
        MenuCommand.RefreshBotPolicy?.Invoke();
        OnSettingChanged();
    }

    private void OnSettingChanged()
    {
        _brainSeg.Show(IsNeural ? 0 : 1);
        foreach (VxSettingRow r in _settingRows) r.Refresh();
        _table.QueueRedraw();
        RefreshStatus();
        _seenState = SnapshotState();
        Host.RefreshHints();
    }

    private string SnapshotState() => string.Join('|',
        MenuState.Cvars.GetString("bot_neural"),
        MenuState.Cvars.GetString("bot_neural_weights"),
        MenuState.Cvars.GetString("bot_neural_expert_aim_ownership"),
        MenuState.Cvars.GetString("bot_neural_settle_guard"),
        MenuState.Cvars.GetString("bot_neural_bake"),
        MenuState.Cvars.GetString("bot_neural_tracefan"),
        MenuState.Cvars.GetString("bot_neural_hz"),
        MenuState.Cvars.GetString("bot_number"),
        MenuState.Cvars.GetString("skill"),
        MenuState.Cvars.GetString(BotDifficultyProfile.TacticsCvar),
        MenuState.Cvars.GetString(BotDifficultyProfile.WeaponCvar),
        MenuState.Cvars.GetString(BotDifficultyProfile.MovementCvar),
        MenuState.Cvars.GetString("bot_nofire"),
        MenuState.Cvars.GetString("bot_directed_weapon_movement"),
        MenuCommand.BotStatus?.Invoke() ?? "");

    private HashSet<string> Bookmarks() => new(MenuState.Cvars.GetString(BookmarkCvar)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);

    private void LoadSortFromCvar()
    {
        string sort = MenuState.Cvars.GetString(SortCvar);
        (_sort, _sortDown) = sort switch
        {
            "bookmarks" => (5, true),
            "newest" => (4, true),
            "name" => (1, false),
            "arch" => (2, true),
            "arrival" => (3, true),
            _ => (0, true),
        };
    }

    private void OnSortColumn(int key)
    {
        if (key == _sort) _sortDown = !_sortDown;
        else { _sort = key; _sortDown = key != 1; }
        string name = _sort switch { 1 => "name", 2 => "arch", 3 => "arrival", 4 => "newest", 5 => "bookmarks", _ => "ranking" };
        VxServers.Save(SortCvar, name);
        Populate(_selected);
    }

    private async void RefreshPolicies(bool reload)
    {
        if (_scan is not null) return;
        _refresh.Disabled = _apply.Disabled = _verify.Disabled = _bookmark.Disabled = true;
        _refresh.QueueRedraw();
        _count.Text = Localization.Tr("Checking model files...");
        _scan = Task.Run(() => PolicyCatalog.Scan());
        RefreshStatus();
        IReadOnlyList<PolicyCatalog.Entry> rows;
        try { rows = await _scan; }
        catch (Exception) { rows = Array.Empty<PolicyCatalog.Entry>(); }
        lock (s_cacheLock)
        {
            s_cached = rows;
            s_scanning = false;
            CatalogRevision++;
        }
        if (!IsInstanceValid(this) || !IsInsideTree()) return;
        _policies = rows;
        _scan = null;
        _refresh.Disabled = false;
        _refresh.QueueRedraw();
        _count.Text = rows.Count == 1
            ? Localization.Tr("1 verified model")
            : string.Format(Localization.Tr("{0} verified models"), rows.Count);
        Populate(_selected.Length > 0 ? _selected : ConfiguredPath());
        if (reload) MenuCommand.RefreshBotPolicy?.Invoke();
        RefreshStatus();
    }

    private PolicyCatalog.Entry? ModelFor(string? path) =>
        path is null or "auto"
            ? _policies.FirstOrDefault()
            : _policies.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));

    private void Populate(string? keepSelection)
    {
        HashSet<string> marks = Bookmarks();
        IEnumerable<PolicyCatalog.Entry> filtered = _policies.Where(p =>
            _search.Length == 0
            || p.DisplayName.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || p.ListName.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || p.Label.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || p.Architecture.Contains(_search, StringComparison.OrdinalIgnoreCase));

        IEnumerable<PolicyCatalog.Entry> ordered = _sort switch
        {
            1 => _sortDown ? filtered.OrderByDescending(p => p.DisplayName, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
            2 => _sortDown ? filtered.OrderByDescending(p => p.Version).ThenByDescending(p => p.GruSize) : filtered.OrderBy(p => p.Version).ThenBy(p => p.GruSize),
            3 => _sortDown ? filtered.OrderByDescending(p => p.ArrivalRate ?? -1.0) : filtered.OrderBy(p => p.ArrivalRate ?? double.MaxValue),
            4 => _sortDown ? filtered.OrderByDescending(p => p.ModifiedUtc) : filtered.OrderBy(p => p.ModifiedUtc),
            5 => filtered.OrderByDescending(p => marks.Contains(p.Path)),
            _ => filtered, // PolicyCatalog.Scan() ranking order
        };

        _rows.Clear();
        _rows.Add(null); // Row 0: Auto-Best
        _rows.AddRange(ordered);

        _table.SortKey = _sort;
        _table.SortDown = _sortDown;
        _table.Count = _rows.Count;

        int pick = 0;
        if (keepSelection is not null && keepSelection != "auto")
        {
            int idx = _rows.FindIndex(1, e => e is not null && string.Equals(e.Path, keepSelection, StringComparison.OrdinalIgnoreCase));
            if (idx > 0) pick = idx;
        }
        _table.Selected = pick;
        _selected = pick == 0 ? "auto" : _rows[pick]!.Path;
        UpdateDetails();
    }

    private void OnTableSelect(int row)
    {
        if (row < 0 || row >= _rows.Count) return;
        string next = _rows[row]?.Path ?? "auto";
        if (!string.Equals(next, _selected, StringComparison.OrdinalIgnoreCase))
        {
            _selected = next;
            _verifyText = "";
            _verifyOk = null;
        }
        UpdateDetails();
    }

    private void ApplySelected()
    {
        string path = _selected;
        if (_scan is not null || ModelFor(path) is not { } p) return;
        if (p.Bundled && path != "auto" && PolicyCatalog.ResolvePath(NeuralBotService.DefaultWeightsPath) == path)
            path = NeuralBotService.DefaultWeightsPath;
        VxServers.Save("bot_neural_weights", path);
        VxServers.Save("bot_neural", "1");
        MenuState.SaveUserConfig();
        MenuCommand.RefreshBotPolicy?.Invoke();
        OnSettingChanged();
        UpdateDetails();
    }

    private async void VerifySelected()
    {
        if (_verifying || _scan is not null) return;
        PolicyCatalog.Entry? target = ModelFor(_selected);
        if (target is null) return;
        _verifying = true;
        _verifyOk = null;
        _verifyText = Localization.Tr("Verifying model weights and forward pass...");
        UpdateDetails();

        (bool ok, string summary) = await Task.Run(() => RunVerification(target.Path));
        if (!IsInstanceValid(this) || !IsInsideTree()) return;
        _verifying = false;
        _verifyOk = ok;
        _verifyText = summary;
        UpdateDetails();
    }

    private static (bool Ok, string Summary) RunVerification(string path)
    {
        PolicyNetwork? net = PolicyCatalog.LoadCompatible(path, out string? error);
        if (net is null)
            return (false, $"Verification failed: {error ?? "incompatible weight file"}");

        try
        {
            var obs = new float[net.InputSize];
            var output = new float[net.OutputSize];
            var scratch = new PolicyNetwork.Scratch(net);
            net.Evaluate(obs, scratch, output); // warm up
            const int iters = 16;
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iters; i++)
                net.Evaluate(obs, scratch, output);
            double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency / iters;
            for (int i = 0; i < output.Length; i++)
            {
                if (!float.IsFinite(output[i]))
                    return (false, $"Verification failed: non-finite output at index {i}");
            }
            string arch = net.IsRecurrent ? $"v{net.FileVersion} GRU-{net.GruHiddenSize}" : $"v{net.FileVersion} MLP";
            return (true, $"Verified OK  /  {net.ParameterCount:N0} params  /  {net.InputSize} -> {net.OutputSize}  /  {arch}  /  {us:0.0} us/eval");
        }
        catch (Exception ex)
        {
            return (false, $"Verification failed: {ex.Message}");
        }
    }

    private void ToggleBookmark() => ToggleBookmarkAt(_table.Selected);

    private void ToggleBookmarkAt(int row)
    {
        if (row <= 0 || row >= _rows.Count || _rows[row] is not { } entry) return;
        HashSet<string> marks = Bookmarks();
        if (!marks.Add(entry.Path)) marks.Remove(entry.Path);
        VxServers.Save(BookmarkCvar, string.Join(';', marks.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
        Populate(entry.Path);
    }

    // --------------------------------------------------------------------------------------- details & status

    private void UpdateDetails()
    {
        PolicyCatalog.Entry? p = ModelFor(_selected);
        bool isAuto = _selected == "auto";
        bool busy = _scan is not null;

        _apply.Disabled = p is null || busy;
        _apply.Caption = Localization.Tr(isAuto ? "Use Auto-Best" : "Use selected model");
        _apply.QueueRedraw();

        _verify.Disabled = p is null || busy || _verifying;
        _verify.QueueRedraw();

        _bookmark.Disabled = p is null || busy || isAuto;
        _bookmark.Caption = Localization.Tr(!isAuto && Bookmarks().Contains(_selected) ? "Remove bookmark" : "Bookmark");
        _bookmark.QueueRedraw();

        if (p is null)
        {
            _detailTitle.Text = Localization.Tr("No compatible models found");
            _detailMeta.Text = Localization.Tr("Check data/neural, runs, or VORTEX_POLICY_ROOT, then press Refresh models.");
            _detailPath.Text = "";
        }
        else
        {
            _detailTitle.Text = isAuto
                ? $"{Localization.Tr("Auto-Best")}  ->  {p.DisplayName}"
                : p.DisplayName;
            string rate = p.ArrivalRate is double r ? $"{r:P1} arrival" : "No eval rate";
            string time = p.MeanArrivalSeconds is double t ? $"  /  {t:0.00} s mean" : "";
            string stage = p.Stage > 0 ? $"Stage {p.Stage}  /  Update {p.Update:N0}" : "No stage metadata";
            _detailMeta.Text = $"{p.Architecture}  /  {p.Parameters:N0} parameters  /  {rate}{time}  /  {stage}";
            _detailPath.Text = p.Bundled ? $"{NeuralBotService.DefaultWeightsPath}  ({p.Label})" : $"{p.Label}  ({p.Path})";
        }

        _verifyLabel.Visible = _verifyText.Length > 0;
        if (_verifyLabel.Visible)
        {
            _verifyLabel.Text = _verifyText;
            _verifyLabel.AddThemeColorOverride("font_color", _verifyOk == true ? Vx.Green : _verifyOk == false ? Vx.Red : Vx.Cyan);
        }
    }

    private void RefreshStatus()
    {
        if (!IsInstanceValid(_status)) return;
        string? live = MenuCommand.BotStatus?.Invoke();
        if (IsInstanceValid(_spawnTest))
        {
            _spawnTest.Disabled = live is null;
            _spawnTest.QueueRedraw();
        }
        if (live is not null)
            _status.Text = live;
        else if (!IsNeural)
            _status.Text = Localization.Tr("Classic waypoint steering is active. Switch to Neural to use a learned locomotion model.");
        else if (_scan is not null)
            _status.Text = Localization.Tr("Scanning data/neural and runs for verified models...");
        else
        {
            string configured = ConfiguredPath();
            string field = MenuState.Cvars.GetFloat("bot_neural_bake") != 0f
                ? Localization.Tr("Auto-bake nav field on map load")
                : Localization.Tr("Cached nav fields only");
            _status.Text = ModelFor(configured) is { } p
                ? $"{(configured == "auto" ? Localization.Tr("Auto-Best") : Localization.Tr("Pinned"))}  /  {p.DisplayName}  /  {p.Parameters:N0} parameters verified  /  {field}"
                : Localization.Tr("No verified model available. Check data/neural or refresh models.");
        }
        _chipBar.QueueRedraw();
    }

    // ----------------------------------------------------------------------------------------------- painting

    private void PaintStatusChips()
    {
        float x = 0f, cy = _chipBar.Size.Y * 0.5f, gap = Vx.F(8);
        string? live = MenuCommand.BotStatus?.Invoke();
        bool neural = IsNeural;
        string configured = ConfiguredPath();
        PolicyCatalog.Entry? active = ModelFor(configured);

        if (!neural)
        {
            x += VxPaint.Chip(_chipBar, x, cy, Localization.Tr("CLASSIC BRAIN"), VxPaint.Tone.Plain) + gap;
        }
        else
        {
            bool ready = live is not null
                ? !live.Contains("classic steering", StringComparison.OrdinalIgnoreCase)
                : active is not null;
            x += VxPaint.Chip(_chipBar, x, cy, Localization.Tr("NEURAL ACTIVE"), ready ? VxPaint.Tone.Green : VxPaint.Tone.Amber) + gap;
            x += VxPaint.Chip(_chipBar, x, cy, configured == "auto" ? Localization.Tr("AUTO-BEST") : Localization.Tr("PINNED"), VxPaint.Tone.Cyan) + gap;
            if (active is not null)
                x += VxPaint.Chip(_chipBar, x, cy, active.Architecture, VxPaint.Tone.Plain) + gap;
        }

        if (live is not null)
        {
            bool baking = live.Contains("baking", StringComparison.OrdinalIgnoreCase);
            bool ready = live.Contains("nav field", StringComparison.OrdinalIgnoreCase) && !baking && !live.Contains("no cached", StringComparison.OrdinalIgnoreCase);
            string navTag = baking ? "BAKING NAVFIELD" : ready ? "NAVFIELD READY" : "LOCAL OBS";
            VxPaint.Chip(_chipBar, x, cy, Localization.Tr(navTag), baking ? VxPaint.Tone.Amber : ready ? VxPaint.Tone.Green : VxPaint.Tone.Plain);
        }
        else if (neural)
        {
            bool bake = MenuState.Cvars.GetFloat("bot_neural_bake") != 0f;
            VxPaint.Chip(_chipBar, x, cy, Localization.Tr(bake ? "AUTO-BAKE ON" : "CACHED FIELDS ONLY"), bake ? VxPaint.Tone.Blue : VxPaint.Tone.Plain);
        }
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r)
    {
        if (row < 0 || row >= _rows.Count) return;
        PolicyCatalog.Entry? e = _rows[row];
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(10), w = r.Size.X - Vx.F(20);
        Color ink = Vx.Frost, dim = Vx.Muted;
        string activePath = ConfiguredPath();
        bool isActive = IsNeural && (e is null ? activePath == "auto" : string.Equals(activePath, e.Path, StringComparison.OrdinalIgnoreCase));

        if (e is null)
        {
            PolicyCatalog.Entry? best = _policies.FirstOrDefault();
            switch (col)
            {
                case 0: break;
                case 1:
                    float nw = Vx.Text(t, x, cy, Localization.Tr("Auto-Best"), Vx.Face.Bold, 20f, ink, w);
                    if (isActive && nw + Vx.F(78) < w)
                        VxPaint.Chip(t, x + nw + Vx.F(12), cy, Localization.Tr("ACTIVE"), VxPaint.Tone.Blue, size: 15f);
                    break;
                case 2:
                    Vx.Text(t, x, cy, best is null ? Localization.Tr("Automatic") : best.Architecture, Vx.Face.Semi, 18f, dim, w);
                    break;
                case 3:
                    Vx.Text(t, x, cy, best?.ArrivalRate is double br ? $"{br:P1}" : "—", Vx.Face.Semi, 18f, dim, w, 1);
                    break;
                case 4:
                    Vx.Text(t, x, cy, best is null ? "—" : $"{best.ModifiedUtc.ToLocalTime():yyyy-MM-dd}", Vx.Face.Semi, 18f, dim, w, 1);
                    break;
            }
            return;
        }

        switch (col)
        {
            case 0:
                bool starred = Bookmarks().Contains(e.Path);
                Vx.Star(t, new Vector2(r.Position.X + r.Size.X * 0.5f, cy), 17f, starred, starred ? Vx.Amber : Vx.A(dim, 0.55f));
                break;
            case 1:
                float nw = Vx.Text(t, x, cy, e.ListName, Vx.Face.Semi, 20f, ink, w);
                if (isActive && nw + Vx.F(78) < w)
                    VxPaint.Chip(t, x + nw + Vx.F(12), cy, Localization.Tr("ACTIVE"), VxPaint.Tone.Blue, size: 15f);
                else if (e.Bundled && nw + Vx.F(86) < w)
                    VxPaint.Chip(t, x + nw + Vx.F(12), cy, Localization.Tr("BUNDLED"), VxPaint.Tone.Cyan, size: 15f);
                break;
            case 2:
                Vx.Text(t, x, cy, e.Architecture, Vx.Face.Semi, 18f, dim, w);
                break;
            case 3:
                Vx.Text(t, x, cy, e.ArrivalRate is double rate ? $"{rate:P1}" : "—", Vx.Face.Semi, 18f,
                    e.ArrivalRate is >= 0.85 ? Vx.Green : dim, w, 1);
                break;
            case 4:
                Vx.Text(t, x, cy, $"{e.ModifiedUtc.ToLocalTime():yyyy-MM-dd}", Vx.Face.Semi, 18f, dim, w, 1);
                break;
        }
    }

    // --------------------------------------------------------------------------------------- lifecycle & keys

    public override void Enter()
    {
        OnSettingChanged();
        if (_scan is null && _policies.Count == 0)
            RefreshPolicies(reload: false);
    }

    public override void Tick(double delta)
    {
        if ((_since += delta) < 0.25) return;
        _since = 0.0;
        string now = SnapshotState();
        if (now == _seenState) return;
        _seenState = now;
        _brainSeg.Show(IsNeural ? 0 : 1);
        foreach (VxSettingRow r in _settingRows) r.Refresh();
        _table.QueueRedraw();
        RefreshStatus();
        UpdateDetails();
    }

    protected override bool Shortcut(Key key)
    {
        if (key is Key.F5 or Key.R) { RefreshPolicies(reload: true); return true; }
        return false;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[]
    {
        ("Enter", "Apply model"),
        ("F5", "Refresh models"),
        ("Q", "Previous tab"),
        ("E", "Next tab"),
        ("Esc", VortexMenu.InMatch ? "Back to the match" : "Home"),
    };

    public override string Status() =>
        IsNeural
            ? $"{Localization.Tr("Neural")}: {ShortSelectionText()}"
            : Localization.Tr("Classic waypoint steering");
}
