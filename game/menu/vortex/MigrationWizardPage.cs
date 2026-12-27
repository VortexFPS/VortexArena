using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Input;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Engine.Migration;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Console;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Brings a player's Xonotic settings, keys, favorite servers and identity key over: find the folder, look at everything
/// that would change, then do it. Shown once between the title screen and the welcome page when a Xonotic is found, and
/// from the welcome page and Settings at any time. Nothing is written before "Migrate selected".
/// </summary>
public sealed partial class MigrationWizardPage : VxPage
{
    public const string CheckedCvar = "menu_migration_checked";

    private const float CardH = 78f, InstallH = 112f, TickW = 58f;

    private sealed record Group(MigrationCategory Id, string Title, string About);

    private static readonly Group[] Groups =
    {
        new(MigrationCategory.Identity, "Identity", "Your name, colors and player model"),
        new(MigrationCategory.Controls, "Controls & Binds", "Keys, mouse speed and movement"),
        new(MigrationCategory.Audio, "Audio", "Volumes, hit sounds and voices"),
        new(MigrationCategory.HudCrosshair, "HUD & Crosshair", "Panels, crosshair and what they show"),
        new(MigrationCategory.Video, "Display", "Field of view, frame rate and effects"),
        new(MigrationCategory.Favorites, "Favorites", "The servers you marked"),
        new(MigrationCategory.IdentityKeys, "XonStat / div0 key", "Proves to servers that you are you"),
    };

    /// <summary>One line of the table. A heading has only a <see cref="Source"/>.</summary>
    private readonly record struct Line(MigrationCategory Category, bool IsHeading, string Source, string Target, string Incoming, string Current,
        MigrationDisposition Disposition, string Reason);

    private enum View { Group, All, Skipped }

    // Opened by the first start or from the welcome page, and not from Settings: where "Continue" leads.
    private readonly bool _starting = MenuState.Cvars.GetFloat(CheckedCvar) == 0f && !VortexMenu.InMatch || WelcomePage.Due;

    private int _step;
    private List<DetectedXonoticInstall>? _installs;
    private int _at;
    private string _folder = "", _problem = "";

    private XonoticMigrationPlan _plan = null!;
    private readonly HashSet<MigrationCategory> _chosen = new();
    private bool _replaceKey;
    private View _view = View.All;
    private MigrationCategory _group = MigrationCategory.Identity;
    private readonly List<Line> _lines = new();
    private MigrationResult _result = null!;

    private readonly List<VxItem> _cards = new();
    private VxTable _table = null!;
    private VxSegment _views = null!;
    private Label _why = null!, _sum = null!;
    private VxButton _go = null!;

    public override string Shot => "friends";

    /// <summary>Whether the first start should open this page. Looks once: a computer without Xonotic is not asked about it.</summary>
    public static bool OfferAtStart()
    {
        if (MenuState.Cvars.GetFloat(CheckedCvar) != 0f) return false;
        if (XonoticDiscovery.DiscoverInstalls().Count > 0) return true;
        MarkChecked();
        return false;
    }

    private static void MarkChecked()
    {
        VxServers.Save(CheckedCvar, "1");
        MenuState.SaveUserConfig();
    }

    // ------------------------------------------------------------------------------------------------- the frame

    protected override void Build()
    {
        AddChild(new ColorRect { Color = Vx.A(Vx.Ink, 0.55f), MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f));
        _installs ??= XonoticDiscovery.DiscoverInstalls().ToList();

        (string title, string about, float most) = _step switch
        {
            0 => ("Coming from Xonotic?", "Your settings, keys and favorite servers can come with you. Your Xonotic folder is only read, never changed.", 1080f),
            1 => ("Choose what to bring", "Nothing has changed yet. Untick what you would rather keep as it is here.", 1640f),
            _ => ("You are set", "This is what came over.", 860f),
        };
        VBoxContainer all = Vx.Col(0f, Pills(), Vx.Gap(h: 22f), Vx.T(title, Vx.Face.Display, 40f), Vx.Gap(h: 8f),
            Vx.T(about, Vx.Face.Body, 20f, Vx.ChipText, wrap: true), Vx.Gap(h: 26f));
        switch (_step)
        {
            case 0: BuildDetect(all); break;
            case 1: BuildReview(all); break;
            default: BuildDone(all); break;
        }
        float w = Mathf.Min(Wide - 64f, most), h = Mathf.Min(High - 80f, _step == 1 ? 1000f : 820f), y = Mathf.Round((High - h) * 0.5f);
        Area(Vx.Pad(all, 48f, 32f, 48f, 36f), Mid(w), y, null, y, w: w, fill: Vx.Solid);
    }

    private Control Pills()
    {
        string[] names = { "1. Detect", "2. Review", "3. Migrate" };
        HBoxContainer row = Vx.Row(12f);
        for (int i = 0; i < names.Length; i++)
        {
            int at = i;
            string text = Localization.Tr(names[i]);
            if (i > 0) row.AddChild(Vx.Data("·", Vx.Face.Bold, 20f, Vx.Muted));
            var pill = new VxItem(0f, 34f, x =>
            {
                bool now = at == _step;
                Vx.Cut(x.GetCanvasItem(), x.Box, now ? Vx.Blue : Vx.Light(at < _step ? 0.16f : 0.07f), Vx.F(9));
                x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Semi, 18f, now ? Vx.OnBlue : at < _step ? Vx.Frost : Vx.Muted, x.Size.X, 0);
            }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
            pill.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Semi, 18f) + Vx.F(34), Vx.F(34));
            row.AddChild(pill);
        }
        return row;
    }

    private void Turn(int step)
    {
        _step = step;
        Relay();
    }

    /// <summary>Lay the page out again, and give the keyboard a place to be.</summary>
    private void Relay()
    {
        Rebuild();
        if (Vx.KeyNav) Callable.From(() => { if (IsInstanceValid(this) && First is { } f && IsInstanceValid(f) && f.IsVisibleInTree()) f.GrabFocus(); }).CallDeferred();
    }

    private static string Many(int n, string one, string many) => $"{n} {Localization.Tr(n == 1 ? one : many)}";

    // ------------------------------------------------------------------------------------------------- 1. detect

    private void BuildDetect(VBoxContainer all)
    {
        List<DetectedXonoticInstall> found = _installs!;
        _at = Mathf.Clamp(_at, 0, Math.Max(0, found.Count - 1));
        _cards.Clear();

        all.AddChild(VxPanel.Heading("Found on this computer", null, out _));
        if (found.Count == 0)
        {
            all.AddChild(Vx.T("No Xonotic settings were found in the usual places. If yours are somewhere else, choose the folder below.", Vx.Face.Body, 20f, Vx.Muted, wrap: true));
            all.AddChild(Vx.Spring());
        }
        else
        {
            VBoxContainer list = Vx.Col(8f);
            for (int i = 0; i < found.Count; i++)
            {
                int at = i;
                var card = new VxItem(0f, InstallH, x => PaintInstall(x, found[at]), () => PickInstall(at))
                {
                    Selected = i == _at, TooltipText = found[i].RootPath, SizeFlagsHorizontal = SizeFlags.ExpandFill,
                    OnFocus = () => { if (Vx.KeyNav) PickInstall(at); },
                };
                _cards.Add(card);
                list.AddChild(card);
            }
            all.AddChild(Vx.Scroll(list));
        }

        all.AddChild(Vx.Gap(h: 22f));
        all.AddChild(VxPanel.Heading("Another folder", null, out _));
        LineEdit path = VxControl.Search(_folder, "The folder that holds config.cfg", 0f, t => _folder = t);
        path.CustomMinimumSize = new Vector2(0f, Vx.F(44));
        path.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        path.TextSubmitted += _ => Scan();
        all.AddChild(Vx.Row(9f, path, new VxButton("Browse…", VxButton.Kind.Plain, 2, Browse), new VxButton("Scan folder", VxButton.Kind.Plain, 2, Scan)));
        if (_problem.Length > 0) all.AddChild(Vx.Pad(Vx.T(_problem, Vx.Face.Body, 18f, Vx.Amber, wrap: true), 0f, 10f, 0f, 0f));

        all.AddChild(Vx.Gap(h: 30f));
        var go = new VxButton("Review & migrate", VxButton.Kind.Primary, 1, Review) { Disabled = found.Count == 0 };
        all.AddChild(Vx.Row(12f, go, new VxButton(_starting ? "Start fresh (skip)" : "Back to Settings", VxButton.Kind.Plain, 1, Done)));
        First = found.Count > 0 ? go : path;
    }

    private void PickInstall(int at)
    {
        _at = at;
        for (int i = 0; i < _cards.Count; i++) _cards[i].Selected = i == at;
    }

    private static void PaintInstall(VxItem x, DetectedXonoticInstall d)
    {
        // Dark when picked as well: a name brings its own colors, which only read on a dark ground.
        x.DrawRect(x.Box, x.Selected ? Vx.A(Vx.Blue, x.Hot ? 0.30f : 0.22f) : Vx.Light(x.Hot ? 0.13f : 0.07f));
        if (x.Selected)
        {
            x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue);
            Vx.Outline(x, x.Box, Vx.A(Vx.Blue, 0.75f), Vx.L(1.5f));
        }
        float left = Vx.F(22), end = x.Size.X - Vx.F(18), y = Vx.F(28);
        if (d.HasSecretKey)
        {
            string key = Localization.Tr("div0 key");
            end -= VxPaint.ChipWidth(key);
            VxPaint.Chip(x, end, y, key, VxPaint.Tone.Green);
            end -= Vx.F(12);
        }
        float at = left;
        if (MenuColorCodes.Strip(d.PlayerName).Trim().Length == 0)
            x.Put(at, y, Localization.Tr("No player name"), Vx.Face.Semi, 24f, Vx.Muted, end - at);
        else
            foreach ((string text, Color color) in MenuColorCodes.Segments(d.PlayerName, Vx.Frost))
            {
                if (end - at < Vx.F(20)) break;
                at += Vx.Text(x, at, y, text, Vx.Face.Semi, 24f, color, end - at);
            }
        float wide = x.Size.X - left - Vx.F(18);
        x.Put(left, Vx.F(58), d.RootPath, Vx.Face.Body, 18f, Vx.Muted, wide);
        var parts = new List<string>
        {
            Many(d.CvarCount, "setting", "settings"), Many(d.BindCount, "key bind", "key binds"), Many(d.FavoriteCount, "favorite server", "favorite servers"),
        };
        if (d.LastModifiedUtc is { } when) parts.Add($"{Localization.Tr("last used")} {when.ToLocalTime():d}");
        x.Put(left, Vx.F(86), string.Join("  ·  ", parts), Vx.Face.Medium, 18f, Vx.ChipText, wide);
    }

    private void Browse()
    {
        var dialog = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenDir, Access = FileDialog.AccessEnum.Filesystem, Title = Localization.Tr("Choose your Xonotic folder") };
        if (Directory.Exists(_folder)) dialog.CurrentDir = _folder;
        AddChild(dialog);
        dialog.Canceled += dialog.QueueFree;
        dialog.DirSelected += dir =>
        {
            dialog.QueueFree();
            _folder = dir;
            // Not from inside the dialog's own signal: scanning lays this page out again, dialog included.
            Callable.From(() => { if (IsInstanceValid(this) && IsInsideTree()) Scan(); }).CallDeferred();
        };
        dialog.PopupCenteredRatio(.75f);
    }

    private void Scan()
    {
        if (_folder.Trim().Length == 0) { Browse(); return; }
        DetectedXonoticInstall? d = XonoticDiscovery.InspectDirectory(_folder);
        _problem = d is null ? "There are no Xonotic settings in that folder. Choose the one that holds config.cfg, usually called data."
            : !d.HasAnythingToImport ? "That is a Xonotic folder, but there is nothing in it to bring over." : "";
        if (d is not null && _problem.Length == 0)
        {
            StringComparison same = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            _at = _installs!.FindIndex(i => string.Equals(i.RootPath, d.RootPath, same));
            if (_at >= 0) _installs[_at] = d;
            else { _at = 0; _installs.Insert(0, d); }
        }
        Relay();
    }

    // ------------------------------------------------------------------------------------------------- 2. review

    private static string KeyFolder => Path.Combine(UserPaths.BaseDir, "legacy");

    /// <summary>The name a live press of this DarkPlaces key has in the bind table, or null for a key that never arrives.</summary>
    private static string? KeyHere(string name)
    {
        string? key = BindInput.TranslateEngineKey(name);
        // A press of "," arrives as "Comma". The console key keeps its character, as binds-xonotic.cfg has it.
        return key is { Length: 1 } && !char.IsLetterOrDigit(key[0]) && key[0] is not ('`' or '~') ? OS.GetKeycodeString((Key)key[0]) : key;
    }

    private void Review()
    {
        if (_installs is not { Count: > 0 }) return;
        HashSet<string> bound = BindTable.List().SelectMany(b => ConfigInterpreter.SplitIntoCommands(b.Value))
            .Select(c => c.Trim().Split(' ', 2)[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _plan = XonoticConfigAnalyzer.Analyze(_installs[_at], MenuState.Cvars, new MigrationContext
        {
            ResolveKey = KeyHere,
            CurrentBind = BindTable.Get,
            IsKnownCommand = c => bound.Contains(c) || MenuState.Cvars.Has(c)
                || MenuState.Interp is { } i && (i.Aliases.ContainsKey(c) || i.CommandNames.Contains(c)),
            KeyDirectory = KeyFolder,
        });
        _chosen.Clear();
        foreach (Group g in Groups)
            if (_plan.Counts(g.Id).Migrating > 0) _chosen.Add(g.Id);
        _replaceKey = false;
        _view = View.All;
        Turn(1);
    }

    private bool CanChoose(MigrationCategory c) => _plan.Counts(c).Migrating > 0 || c == MigrationCategory.IdentityKeys && _plan.IdentityKeys.NeedsOverwrite;

    private void BuildReview(VBoxContainer all)
    {
        VBoxContainer left = Vx.Col(6f);
        _cards.Clear();
        foreach (Group g in Groups)
        {
            var card = new VxItem(0f, CardH, x => PaintGroup(x, g))
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TooltipText = Localization.Tr("Click the box to choose it, the rest to see what is in it"),
                // The mouse has the box and the rest of the card. With the keyboard or a gamepad, moving here already
                // shows the group, so the button is for the box.
                OnChip = () => Toggle(g.Id),
                OnFocus = () => { if (Vx.KeyNav) Look(g.Id); },
                OnPress = () => { if (Vx.KeyNav) Toggle(g.Id); else Look(g.Id); },
            };
            _cards.Add(card);
            left.AddChild(card);
        }
        First = _cards[0];
        ScrollContainer groups = Vx.Scroll(left);
        groups.SizeFlagsHorizontal = SizeFlags.Fill;
        groups.CustomMinimumSize = new Vector2(Vx.F(Mathf.Clamp(Wide * 0.25f, 330f, 430f)), 0f);

        _views = new VxSegment(new[] { "This group", "All", "Skipped" }, (int)_view, i => { _view = (View)i; Fill(); });
        MigrationCounts t = _plan.Totals;
        string tally = $"{t.Total} {Localization.Tr("found")}  ·  {t.AlreadySame} {Localization.Tr("already the same")}  ·  {t.Skipped} {Localization.Tr("skipped")}";
        _table = new VxTable(58f)
        {
            Columns = new VxTable.Column[]
            {
                new(Localization.Tr("Xonotic setting → Vortex setting"), 0f), new(Localization.Tr("Incoming"), 210f), new(Localization.Tr("Now"), 210f), new("", 126f),
            },
            Empty = Localization.Tr("Nothing here"),
            RowUnits = i => _lines[i].IsHeading ? 42f : 58f,
            IsHeading = i => _lines[i].IsHeading,
            Heading = (on, i, r) => Vx.Text(on, r.Position.X + Vx.F(10), r.Position.Y + r.Size.Y * 0.6f, _lines[i].Source, Vx.Face.Display, 19f, Vx.Cyan, r.Size.X - Vx.F(20)),
            Cell = PaintCell,
            OnSelect = Explain,
        };
        _why = Vx.Data("", Vx.Face.Body, 17f, Vx.Muted, wrap: true);
        _why.CustomMinimumSize = new Vector2(0f, Vx.F(50));
        _why.MaxLinesVisible = 2;
        _why.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        VBoxContainer right = Vx.Col(10f, Vx.Row(16f, _views, Vx.Data(tally, Vx.Face.Medium, 18f, Vx.Muted).Clip()), _table, _why);
        right.SizeFlagsHorizontal = SizeFlags.ExpandFill;

        HBoxContainer row = Vx.Row(28f, groups, right);
        row.SizeFlagsVertical = SizeFlags.ExpandFill;
        all.AddChild(row);
        all.AddChild(Vx.Gap(h: 20f));
        _go = new VxButton("Migrate selected", VxButton.Kind.Primary, 1, Migrate);
        _sum = Vx.Data("", Vx.Face.Medium, 20f, Vx.ChipText).Clip();
        all.AddChild(Vx.Row(16f, _go, new VxButton("Back", VxButton.Kind.Plain, 1, () => Turn(0)), _sum));
        Fill();
        Sum();
    }

    private void Look(MigrationCategory c)
    {
        if (_view == View.Group && _group == c) return;
        (_view, _group) = (View.Group, c);
        _views.Show((int)_view);
        Fill();
    }

    private void Toggle(MigrationCategory c)
    {
        if (!CanChoose(c)) return;
        if (_chosen.Remove(c))
        {
            if (c == MigrationCategory.IdentityKeys) _replaceKey = false;
        }
        else if (c == MigrationCategory.IdentityKeys && _plan.IdentityKeys.NeedsOverwrite)
        {
            Host.Ask("Replace the identity key you have here?",
                "Vortex Arena already has a different key. Servers that know you by it will see somebody new. The old key is kept beside the new one, under another name.",
                ("Replace it", () => { _replaceKey = true; _chosen.Add(c); Redraw(); }), ("Keep the one here", () => { }));
            return;
        }
        else _chosen.Add(c);
        Redraw();
    }

    private void Redraw()
    {
        foreach (VxItem x in _cards) x.QueueRedraw();
        _table.QueueRedraw();
        Sum();
    }

    private void Sum()
    {
        int n = _chosen.Sum(c => _plan.Counts(c).Migrating) + (_replaceKey ? 1 : 0);
        _sum.Text = n == 0 ? Localization.Tr("Nothing is chosen") : Many(n, "thing will change", "things will change");
        _go.Disabled = n == 0;
        _go.QueueRedraw();
    }

    private void PaintGroup(VxItem x, Group g)
    {
        MigrationCounts n = _plan.Counts(g.Id);
        bool can = CanChoose(g.Id);
        x.DrawRect(x.Box, Vx.Light(x.Marked ? 0.16f : x.Hot ? 0.11f : 0.06f));
        if (x.Marked) x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue);
        x.ChipBox = new Rect2(0f, 0f, Vx.F(TickW), x.Size.Y);
        if (can) x.Tick(Vx.F(20), x.Size.Y * 0.5f, _chosen.Contains(g.Id), 22f);
        float left = Vx.F(TickW), wide = x.Size.X - left - Vx.F(12);
        x.Put(left, Vx.F(19), Localization.Tr(g.Title), Vx.Face.Semi, 20f, can ? Vx.Frost : Vx.Muted, wide);
        x.Put(left, Vx.F(40), Localization.Tr(g.About), Vx.Face.Body, 16f, Vx.Muted, wide);
        bool clash = g.Id == MigrationCategory.IdentityKeys && _plan.IdentityKeys.NeedsOverwrite;
        x.Put(left, Vx.F(60), Tally(g.Id, n), Vx.Face.Medium, 16f, clash ? Vx.Amber : can ? Vx.ChipText : Vx.Muted, wide);
    }

    private string Tally(MigrationCategory c, MigrationCounts n)
    {
        if (c == MigrationCategory.IdentityKeys)
        {
            IdentityKeyMigration k = _plan.IdentityKeys;
            return Localization.Tr(!k.Found ? "No key in this folder"
                : k.NeedsOverwrite ? _replaceKey ? "Replaces the key you have here" : "You have a different key here"
                : k.Disposition == MigrationDisposition.AlreadySame ? "Already here" : "One key to copy");
        }
        if (n.Total == 0) return Localization.Tr("Nothing found");
        var parts = new List<string>();
        if (c == MigrationCategory.Controls)
        {
            int keys = _plan.BindCounts.Migrating;
            if (keys > 0) parts.Add(Many(keys, "key", "keys"));
            if (n.Migrating > keys) parts.Add(Many(n.Migrating - keys, "setting", "settings"));
        }
        else if (n.Migrating > 0) parts.Add($"{n.Migrating} {Localization.Tr("to bring")}");
        if (n.AlreadySame > 0) parts.Add($"{n.AlreadySame} {Localization.Tr("the same")}");
        if (n.Skipped > 0) parts.Add($"{n.Skipped} {Localization.Tr("skipped")}");
        return string.Join("  ·  ", parts);
    }

    private IEnumerable<Line> Everything()
    {
        foreach (BindMigrationEntry b in _plan.Binds)
            yield return new Line(MigrationCategory.Controls, false, b.Key, b.TargetKey, b.Command, b.CurrentCommand, b.Disposition, b.Reason);
        foreach (CvarMigrationEntry c in _plan.Cvars)
            yield return new Line(c.Category, false, c.SourceName, c.TargetName, c.SourceValue, c.CurrentValue, c.Disposition, c.Reason);
        foreach (FavoriteMigrationEntry f in _plan.Favorites)
            yield return new Line(MigrationCategory.Favorites, false, f.Address, f.Address, "", "", f.Disposition, f.Reason);
        // The file's name only: what is in it is never shown.
        IdentityKeyMigration k = _plan.IdentityKeys;
        if (k.SecretKeyPath is { } secret)
            yield return new Line(MigrationCategory.IdentityKeys, false, Path.GetFileName(secret), Path.GetFileName(secret), Localization.Tr("your Xonotic key"),
                k.ExistsInTarget ? Localization.Tr(k.Disposition == MigrationDisposition.AlreadySame ? "the same key" : "another key") : "", k.Disposition, k.Reason);
    }

    private void Fill()
    {
        _lines.Clear();
        foreach (IGrouping<MigrationCategory, Line> part in Everything()
                     .Where(l => _view switch { View.Group => l.Category == _group, View.Skipped => l.Disposition == MigrationDisposition.Skip, _ => true })
                     .GroupBy(l => l.Category).OrderBy(p => p.Key))
        {
            string title = Array.Find(Groups, g => g.Id == part.Key)?.Title ?? "Not part of the import";
            _lines.Add(new Line(part.Key, true, $"{Localization.Tr(title)}  ({part.Count()})", "", "", "", MigrationDisposition.Skip, ""));
            _lines.AddRange(part);
        }
        _table.Selected = -1;
        _table.Count = _lines.Count;
        for (int i = 0; i < _cards.Count; i++) _cards[i].Marked = _view == View.Group && Groups[i].Id == _group;
        _why.Text = _plan.Notes.Count > 0 ? string.Join("  ", _plan.Notes.Select(n => Localization.Tr(n))) : Localization.Tr("Pick a line to read all of it here.");
    }

    private void Explain(int row)
    {
        Line l = _lines[row];
        string values = l.Incoming.Length > 0 || l.Current.Length > 0 ? $"\"{Short(l.Current)}\" → \"{Short(l.Incoming)}\".  " : "";
        _why.Text = $"{l.Source}:  {values}{Localization.Tr(l.Reason)}";
        static string Short(string s) => s.Length <= 90 ? s : s[..90] + "…";
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r, bool selected)
    {
        Line l = _lines[row];
        float pad = Vx.F(10), x = r.Position.X + pad, cy = r.Position.Y + r.Size.Y * 0.5f, wide = r.Size.X - pad * 2f;
        Color ink = selected ? Vx.Ink : l.Disposition == MigrationDisposition.Skip ? Vx.ChipText : Vx.Frost, dim = selected ? Vx.MutedInk : Vx.Muted;
        switch (col)
        {
            case 0:
                string name = l.Target.Length == 0 || l.Target == l.Source ? l.Source : $"{l.Source} → {l.Target}";
                Vx.Text(t, x, r.Position.Y + Vx.F(20), name, Vx.Face.Semi, 18f, ink, wide);
                Vx.Text(t, x, r.Position.Y + Vx.F(41), Localization.Tr(l.Reason), Vx.Face.Body, 15f, dim, wide);
                break;
            case 1: Vx.Text(t, x, cy, l.Incoming, Vx.Face.Medium, 17f, ink, wide); break;
            case 2: Vx.Text(t, x, cy, l.Current.Length > 0 ? l.Current : "–", Vx.Face.Medium, 17f, dim, wide); break;
            default:
                (string text, VxPaint.Tone tone) = l.Disposition switch
                {
                    MigrationDisposition.Skip when l.Category == MigrationCategory.IdentityKeys && _replaceKey => ("Replace", VxPaint.Tone.Amber),
                    MigrationDisposition.Skip => ("Skipped", VxPaint.Tone.Plain),
                    MigrationDisposition.AlreadySame => ("Matches", VxPaint.Tone.Green),
                    _ when !_chosen.Contains(l.Category) => ("Not chosen", VxPaint.Tone.Plain),
                    MigrationDisposition.Remap => ("Remapped", VxPaint.Tone.Cyan),
                    _ => ("Migrate", VxPaint.Tone.Blue),
                };
                text = Localization.Tr(text);
                VxPaint.Chip(t, r.End.X - pad - VxPaint.ChipWidth(text, 15f), cy, text, tone, selected, 15f);
                break;
        }
    }

    // ------------------------------------------------------------------------------------------------- 3. migrate

    private void Migrate()
    {
        var selection = new MigrationSelection { Categories = new HashSet<MigrationCategory>(_chosen), OverwriteIdentityKeys = _replaceKey };
        _result = XonoticMigrator.Apply(_plan, selection, MenuState.Cvars, BindTable.Bind, KeyFolder);
        if (_result.BindsApplied > 0) VxServers.Save(KeybindPresets.PresetCvar, KeybindPresets.Detect(BindTable.Get));
        MarkChecked();
        // On to the last step before the display settings take hold, since those can lay the page out again.
        Turn(2);
        if (selection.Has(MigrationCategory.Audio)) ClientSettings.ApplyAudio();
        if (selection.Has(MigrationCategory.Video)) ClientSettings.ApplyVideo();
    }

    private void BuildDone(VBoxContainer all)
    {
        VBoxContainer list = Vx.Col(0f);
        void Row(string what, string value, bool some) => list.AddChild(new VxItem(0f, 46f, x =>
        {
            x.DrawRect(new Rect2(0f, x.Size.Y - 1f, x.Size.X, 1f), Vx.Line);
            float cy = x.Size.Y * 0.5f, w = Vx.Width(value, Vx.Face.Display, 22f);
            x.Put(0f, cy, Localization.Tr(what), Vx.Face.Semi, 20f, some ? Vx.Frost : Vx.Muted, x.Size.X - w - Vx.F(20));
            x.Put(x.Size.X - w, cy, value, Vx.Face.Display, 22f, some ? Vx.Green : Vx.Muted);
        }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore });
        void Number(string what, int n) => Row(what, n.ToString(CultureInfo.InvariantCulture), n > 0);

        Number("Settings", _result.AppliedCvars);
        Number("Kept for Legacy Xonotic servers", _result.RemappedCvars);
        Number("Keys", _result.BindsApplied);
        Number("Favorite servers", _result.FavoritesAdded);
        bool copied = _result.KeysCopied.Count > 0;
        Row("XonStat / div0 key", Localization.Tr(copied ? "Copied" : _plan.IdentityKeys.Disposition == MigrationDisposition.AlreadySame ? "Already here" : "Not copied"), copied);

        if (_result.Warnings.Count > 0)
        {
            list.AddChild(Vx.Gap(h: 22f));
            list.AddChild(VxPanel.Heading("Worth knowing", null, out _));
            foreach (string warning in _result.Warnings) list.AddChild(Vx.Pad(Vx.T(warning, Vx.Face.Body, 18f, Vx.Amber, wrap: true), 0f, 0f, 0f, 8f));
        }
        if (_result.Skipped > 0)
            list.AddChild(Vx.Pad(Vx.Data($"{_result.Skipped} {Localization.Tr("skipped, because they have no place here.")}", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 14f, 0f, 0f));
        foreach (string note in _plan.Notes) list.AddChild(Vx.Pad(Vx.T(note, Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 10f, 0f, 0f));

        all.AddChild(Vx.Scroll(list));
        all.AddChild(Vx.Gap(h: 26f));
        var go = new VxButton("Continue", VxButton.Kind.Primary, 1, Done, 260f);
        First = go;
        all.AddChild(Vx.Row(12f, go));
    }

    /// <summary>Finished or skipped: either way it is not offered again by itself.</summary>
    private void Done()
    {
        MarkChecked();
        Host.Go(!_starting ? "settings/other" : WelcomePage.Due ? "welcome" : "home");
    }

    public override bool Back()
    {
        if (_step == 1) Turn(0);
        else Done();
        return true;
    }
}
