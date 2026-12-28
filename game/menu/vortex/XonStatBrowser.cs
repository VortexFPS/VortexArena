using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.XonStat;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Everything XonStat (stats.xonotic.org) knows, to put inside a page: the player's own record, other players, matches,
/// rankings, servers and maps, each opening the others. It fills whatever room it is given.
/// <code>
/// var stats = new XonStatBrowser();
/// parent.AddChild(stats);
/// stats.RefreshData();      // when it comes into view: nothing is asked of XonStat before this
/// </code>
/// What is open and how it is filtered lives in <see cref="XonStatBrowserState"/>; this class draws it. Requests run on
/// a worker and hand their answer to the main thread as a deferred call, so there is no per-frame work here.
/// </summary>
public partial class XonStatBrowser : Control
{
    private const float BroadFrom = 1200f;
    // Shorter than the client's own 20 seconds: somebody is watching.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);

    private XonStatBrowserState _state = new();
    private LegacyIdentityStore? _store;
    private XonStatClient? _client;
    private bool _ownsClient, _active, _built, _broad, _refocus;
    private CancellationTokenSource? _pending;

    // The key as last read. Not asked of the store while painting: making a key holds the store's lock.
    private string _idFp = "";
    private D0KeyStatus _keyStatus;
    private bool _keyBusy, _importing, _replaceConfirmed;

    private readonly List<VxItem> _tabs = new();
    private Control _pill = null!, _importRow = null!, _crumbRow = null!, _tools = null!, _banner = null!, _pager = null!;
    private Label _fp = null!, _note = null!, _busy = null!, _crumbs = null!, _error = null!, _page = null!;
    private VxButton _copy = null!, _generate = null!, _import = null!, _importGo = null!, _retry = null!, _prev = null!, _next = null!;
    private LineEdit _secretPath = null!, _publicPath = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _body = null!;
    private XonStatView? _toolsFor;
    private VxSegment? _types;
    private IReadOnlyList<string> _typeCodes = Array.Empty<string>();
    private Tween? _pulse;

    public XonStatBrowser()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlagsVertical = SizeFlags.ExpandFill;
    }

    // ------------------------------------------------------------------------------------------- for the page

    /// <summary>What is open. Give it to the next browser's <see cref="Configure"/> when a page is laid out anew, and
    /// it carries on where this one was.</summary>
    public XonStatBrowserState State => _state;

    /// <summary>
    /// Optional. Without a store the player's own key folder is read; without a client one is made, and disposed with
    /// this control. A client given here stays the caller's to dispose.
    /// </summary>
    public void Configure(LegacyIdentityStore? identityStore = null, XonStatClient? client = null, XonStatBrowserState? state = null)
    {
        StopRequest();
        DropOwnedClient();
        _store = identityStore;
        _client = client;
        if (state is not null) _state = state;
        if (!_active) return;
        ReadIdentity();
        Open();
    }

    /// <summary>The browser came into view: read the key again and load the open view.</summary>
    public void RefreshData()
    {
        _active = true;
        ReadIdentity();
        if (!Usable) return;
        KeepScroll();
        Load();
    }

    /// <summary>Opens a player's profile, over the Players tab.</summary>
    public void OpenPlayer(int playerId) => OpenFrom(XonStatTab.Players, () => _state.PushPlayer(playerId));

    /// <summary>Opens a match's scoreboard, over the Games tab.</summary>
    public void OpenGame(int gameId) => OpenFrom(XonStatTab.Games, () => _state.PushGame(gameId));

    /// <summary>Closes the open profile, match or list. False when there was none: Escape is then the page's.</summary>
    public bool GoBack()
    {
        if (!_state.CanGoBack) return false;
        Go(_state.Pop);
        return true;
    }

    private void OpenFrom(XonStatTab tab, Func<bool> push) => Go(() => { _state.SwitchTab(tab); push(); return true; });

    // ---------------------------------------------------------------------------------------------- life cycle

    private bool Usable => _built && IsInsideTree();

    public override void _Ready()
    {
        _broad = Broad;
        BuildShell();
        _built = true;
        if (_active) ReadIdentity();
        Open();
    }

    public override void _EnterTree()
    {
        // Only when it was taken out and put back: the first time, _Ready follows.
        if (_built) Callable.From(Open).CallDeferred();
    }

    public override void _ExitTree()
    {
        StopRequest();
        DropOwnedClient();
        _pulse?.Kill();
        _pulse = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopRequest();
            DropOwnedClient();
        }
        base.Dispose(disposing);
    }

    public override void _Notification(int what)
    {
        if (what != NotificationResized || !_built || _broad == Broad) return;
        _broad = Broad;
        KeepScroll();
        Render();
    }

    /// <summary>Wide enough for two panels side by side.</summary>
    private bool Broad => Size.X >= Vx.F(BroadFrom);

    // ------------------------------------------------------------------------------------------------ requests

    private XonStatClient Client()
    {
        if (_client is not null) return _client;
        _ownsClient = true;
        string configured = MenuState.Cvars.GetString("g_playerstats_playerbasic_uri").Trim();
        string baseUrl = configured.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || configured.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? configured
            : XonStatClient.DefaultBaseUrl;
        return _client = new XonStatClient(baseUrl: baseUrl, identityStore: Store(), timeout: Patience);
    }

    private void DropOwnedClient()
    {
        if (!_ownsClient) return;
        _client?.Dispose();
        _client = null;
        _ownsClient = false;
    }

    private void StopRequest()
    {
        if (_pending is { } p)
        {
            _pending = null;
            p.Cancel();
            p.Dispose();
        }
        _state.CancelRequests();
    }

    /// <summary>Makes a move, then shows where it led. A move that changes nothing is not shown. Somebody moving about
    /// in here has opened the browser, whether or not the page has said so.</summary>
    private void Go(Func<bool> move)
    {
        if (!_active)
        {
            _active = true;
            ReadIdentity();
        }
        KeepScroll();
        if (move()) Open();
    }

    private void Open()
    {
        if (!Usable) return;
        if (_active && _state.Current.Load == XonStatLoad.Idle) { Load(); return; }
        // The move already made the old request stale; this also stops it.
        StopRequest();
        Render();
    }

    private void Load()
    {
        if (!Usable) return;
        StopRequest();
        XonStatRequest request = _state.BeginRequest();
        _pending = new CancellationTokenSource();
        CancellationToken ct = _pending.Token;
        XonStatClient client = Client();
        string fp = _idFp;
        Render();
        _ = Task.Run(async () =>
        {
            XonStatOutcome outcome;
            try { outcome = await XonStatBrowserState.FetchAsync(client, request, fp, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (!ct.IsCancellationRequested) Callable.From(() => Finish(request, outcome)).CallDeferred();
        });
    }

    private void Finish(XonStatRequest request, XonStatOutcome outcome)
    {
        if (!IsInstanceValid(this) || !Usable) return;
        bool shown = request.View.Data is not null;
        if (!_state.Complete(request, outcome)) return;
        if (shown) KeepScroll();
        Render();
    }

    /// <summary>The Refresh button: forget the client's stored answers and ask again.</summary>
    private void Reload()
    {
        _active = true;
        ReadIdentity();
        Client().ClearCache();
        KeepScroll();
        Load();
    }

    private void KeepScroll() { if (_built) _state.Current.ScrollOffset = _scroll.ScrollVertical; }

    // ---------------------------------------------------------------------------------------------- the key

    private LegacyIdentityStore Store()
    {
        if (_store is not null) return _store;
        var store = new LegacyIdentityStore(UserPaths.Resolve("legacy"));
        store.Load();
        // Whether a key is signed can only be said with the public key of who signs them.
        if (MenuState.Vfs is { } vfs) store.LoadAuthorityKeysFromVfs(path => vfs.Exists(path) ? vfs.ReadBytes(path) : null);
        return _store = store;
    }

    private void ReadIdentity() => TakeIdentity(Store().GetSlotInfo(0));

    /// <summary>True when it is another key than before.</summary>
    private bool TakeIdentity(D0IdentitySlotInfo slot)
    {
        bool other = slot.IdentityFp != _idFp;
        (_idFp, _keyStatus) = (slot.IdentityFp, slot.Status);
        if (other) _state.ForgetMyStats();
        if (_built) ShowIdentity();
        return other;
    }

    /// <summary>A key file in the store's folder, readable or not.</summary>
    private static bool KeyFileExists(LegacyIdentityStore store) => store.RootDirectory is { } dir
        && (File.Exists(Path.Combine(dir, "key_0.d0sk")) || File.Exists(Path.Combine(dir, "key_0.d0si")));

    private void GenerateKey() => KeyJob("Creating a key…", store =>
    {
        // A key file that is there but did not load must not be written over.
        if (!store.GetSlotInfo(0).HasIdentity && KeyFileExists(store))
            throw new KeyProblem(string.Format(Localization.Tr("There is a key file in {0} that cannot be read. Move it away first."), store.RootDirectory));
        store.GenerateIdentity();
        return "Your key is ready. Servers that report to XonStat will know you by it.";
    });

    private void ImportKey()
    {
        if (_keyBusy) return;
        string secret = XonStatFormat.CleanPath(_secretPath.Text), pub = XonStatFormat.CleanPath(_publicPath.Text);
        if (secret.Length == 0) { Say("Enter the path of your key_0.d0sk file first.", bad: true); return; }
        LegacyIdentityStore store = Store();
        if (!_replaceConfirmed && (_idFp.Length > 0 || KeyFileExists(store)))
        {
            _replaceConfirmed = true;
            _importGo.Caption = Localization.Tr("Replace key");
            Say(string.Format(Localization.Tr("This replaces the key you have now, and that cannot be undone. To keep it, copy key_0.d0sk out of {0} first."), store.RootDirectory ?? "?"), bad: true);
            return;
        }
        KeyJob("Importing the key…", s =>
        {
            s.ImportIdentity(secret, pub.Length > 0 ? pub : null);
            return "The key was imported.";
        });
    }

    private sealed class KeyProblem(string message) : Exception(message);

    /// <summary>Key work reads and writes files and does long arithmetic, so it happens on a worker.</summary>
    private void KeyJob(string doing, Func<LegacyIdentityStore, string> job)
    {
        if (_keyBusy) return;
        LegacyIdentityStore store = Store();
        _keyBusy = true;
        Say(doing);
        ShowIdentity();
        _ = Task.Run(() =>
        {
            string said;
            bool bad = false;
            try { said = job(store); }
            catch (Exception e) { (said, bad) = (KeyError(e), true); }
            D0IdentitySlotInfo slot = store.GetSlotInfo(0);
            Callable.From(() => KeyDone(slot, said, bad)).CallDeferred();
        });
    }

    // Only sentences written here: whatever else an exception says about a key file stays out of the window.
    private static string KeyError(Exception e) => e switch
    {
        KeyProblem => e.Message,
        FileNotFoundException or DirectoryNotFoundException => "There is no file at that path.",
        InvalidDataException => "That file is not a Xonotic player key (key_0.d0sk), or its key_0.d0pk is damaged.",
        UnauthorizedAccessException => "The key file or the key folder may not be opened.",
        IOException => "The key file could not be read or saved.",
        _ => "That did not work. Check the path.",
    };

    private void KeyDone(D0IdentitySlotInfo slot, string said, bool bad)
    {
        if (!IsInstanceValid(this)) return;
        _keyBusy = false;
        if (!Usable) return;
        if (!bad) ShowImport(false);
        bool other = TakeIdentity(slot);
        Say(said, bad);
        if (other && _state.Current.Kind == XonStatViewKind.MyStats) Open();
    }

    private void ShowImport(bool on)
    {
        _importing = _importRow.Visible = on;
        ForgetConfirmation();
        if (on) { _secretPath.GrabFocus(); return; }
        _secretPath.Text = _publicPath.Text = "";
    }

    private void ForgetConfirmation()
    {
        _replaceConfirmed = false;
        _importGo.Caption = Localization.Tr("Import");
    }

    private void CopyId()
    {
        if (_idFp.Length == 0) return;
        DisplayServer.ClipboardSet(_idFp);
        Say("Your public ID is on the clipboard.");
    }

    private void Say(string text, bool bad = false)
    {
        _note.Text = Localization.Tr(text);
        _note.AddThemeColorOverride("font_color", bad ? Vx.Amber : Vx.Muted);
        _note.Visible = text.Length > 0;
    }

    // ----------------------------------------------------------------------------------------------- the frame

    private void BuildShell()
    {
        Theme = Vx.Theme;
        CustomMinimumSize = new Vector2(Vx.F(760f), Vx.F(460f));

        // ---- who you are to XonStat
        _pill = new Control { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsVertical = SizeFlags.ShrinkCenter };
        _pill.Draw += () => VxPaint.Chip(_pill, 0f, _pill.Size.Y * 0.5f, KeyText,
            _keyStatus switch { D0KeyStatus.Signed => VxPaint.Tone.Green, D0KeyStatus.Unsigned => VxPaint.Tone.Cyan, _ => VxPaint.Tone.Amber });
        _fp = Vx.Data("", Vx.Face.Semi, 19f, Vx.ChipText);
        _copy = new VxButton("Copy ID", VxButton.Kind.Plain, 3, CopyId) { TooltipText = Localization.Tr("Your public ID: safe to share") };
        _generate = new VxButton("Generate key", VxButton.Kind.Primary, 3, GenerateKey);
        _import = new VxButton("Import key", VxButton.Kind.Plain, 3, () => { Say(""); ShowImport(!_importing); });
        var refresh = new VxButton("Refresh", VxButton.Kind.Plain, 3, Reload);
        HBoxContainer who = Vx.Row(12f, Vx.T("XonStat ID", Vx.Face.Display, 18f), _pill, _fp, _copy, Vx.Spring(), _generate, _import, refresh);

        _secretPath = VxControl.Search("", "Path of key_0.d0sk", 0f, null);
        _publicPath = VxControl.Search("", "Path of key_0.d0pk (optional)", 0f, null);
        foreach (LineEdit box in new[] { _secretPath, _publicPath })
        {
            box.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            box.TextChanged += _ => ForgetConfirmation();
            box.TextSubmitted += _ => ImportKey();
        }
        _importGo = new VxButton("Import", VxButton.Kind.Primary, 3, ImportKey, 150f);
        _importRow = Vx.Row(10f, _secretPath, _publicPath, _importGo, new VxButton("Cancel", VxButton.Kind.Plain, 3, () => { Say(""); ShowImport(false); }));
        _importRow.Visible = false;
        _note = Vx.Data("", Vx.Face.Body, 17f, Vx.Muted, wrap: true);
        _note.Visible = false;
        PanelContainer strip = Panel(Vx.Col(10f, who, _importRow, _note), 16f, 10f);

        // ---- the tabs
        HBoxContainer tabs = Vx.Row(2f);
        _tabs.Clear();
        foreach (XonStatTab tab in Enum.GetValues<XonStatTab>())
        {
            string text = Localization.Tr(XonStatBrowserState.TabTitle(tab));
            var item = new VxItem(0f, 44f, x =>
            {
                if (x.Selected) Vx.PaintSelection(x, x.Box);
                else x.DrawRect(x.Box, Vx.Light(x.Hot ? 0.16f : 0.06f));
                x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Display, 18f, x.Selected ? Vx.SelectionText : null, x.Size.X, 0);
            }, () => Go(() => { _state.SwitchTab(tab); return true; }));
            item.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Display, 18f) + Vx.F(36f), Vx.F(44f));
            _tabs.Add(item);
            tabs.AddChild(item);
        }
        _busy = Vx.T("Loading…", Vx.Face.Semi, 18f, Vx.Blue);
        tabs.AddChild(Vx.Spring());
        tabs.AddChild(_busy);

        // ---- where you are, when something is open over a tab
        string back = Localization.Tr("Back");
        var backItem = new VxItem(0f, 33f, x =>
        {
            Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.Light(0.26f) : Vx.Button, Vx.F(9f));
            Vx.Chevron(x, new Vector2(Vx.F(18f), x.Size.Y * 0.5f), 13f, -1, Vx.Frost);
            x.Put(Vx.F(32f), x.Size.Y * 0.5f, back, Vx.Face.Display, 18f);
        }, () => GoBack());
        backItem.CustomMinimumSize = new Vector2(Vx.Width(back, Vx.Face.Display, 18f) + Vx.F(48f), Vx.F(33f));
        _crumbs = Vx.Data("", Vx.Face.Semi, 19f, Vx.ChipText).Clip();
        _crumbRow = Vx.Row(14f, backItem, _crumbs);

        _tools = Vx.Row(10f);

        // ---- what went wrong
        _error = Vx.Data("", Vx.Face.Semi, 18f, Vx.Frost, wrap: true);
        _retry = new VxButton("Retry", VxButton.Kind.Primary, 3, Load);
        var banner = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        banner.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.A(Vx.Red, 0.16f), Bar = Vx.Red, Corner = 10f, Pad = new Vector2(Vx.F(18f), Vx.F(10f)) });
        banner.AddChild(Vx.Row(14f, _error, _retry));
        _banner = banner;

        _body = Vx.Col(14f);
        _scroll = Vx.Scroll(Vx.Pad(_body, 0f, 0f, 14f, 10f));

        _prev = new VxButton("Previous", VxButton.Kind.Plain, 3, () => Go(_state.PreviousPage));
        _next = new VxButton("Next", VxButton.Kind.Plain, 3, () => Go(_state.NextPage));
        _page = Vx.Data("", Vx.Face.Semi, 18f, Vx.Muted);
        _pager = Vx.Row(12f, Vx.Spring(), _prev, _page, _next);

        VBoxContainer all = Vx.Col(10f, strip, tabs, _crumbRow, _tools, _banner, _scroll, _pager);
        all.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(all);
        ShowIdentity();
    }

    private string KeyText => Localization.Tr(XonStatFormat.KeyStatus(_keyStatus));

    private void ShowIdentity()
    {
        bool has = _idFp.Length > 0;
        _pill.CustomMinimumSize = new Vector2(VxPaint.ChipWidth(KeyText), Vx.F(28f));
        _pill.QueueRedraw();
        _fp.Text = has ? XonStatFormat.Fingerprint(_idFp) : "";
        _fp.Visible = _copy.Visible = has;
        _generate.Visible = !has;
        foreach (VxButton b in new[] { _generate, _import, _importGo })
        {
            b.Disabled = _keyBusy;
            b.QueueRedraw();
        }
    }

    /// <summary>Draws the open view as it now is.</summary>
    private void Render()
    {
        if (!Usable) return;
        XonStatView view = _state.Current;
        bool loading = view.Load == XonStatLoad.Loading, failed = view.Load == XonStatLoad.Failed;
        bool ours = GetViewport().GuiGetFocusOwner() is { } f && (_body.IsAncestorOf(f) || _banner.IsAncestorOf(f));

        for (int i = 0; i < _tabs.Count; i++) _tabs[i].Selected = i == (int)_state.Tab;
        ShowBusy(loading);
        _crumbRow.Visible = _state.CanGoBack;
        _crumbs.Text = string.Join("  /  ", _state.Breadcrumbs.Select((c, i) => i == 0 ? Localization.Tr(c) : c));
        ShowTools(view);
        _banner.Visible = failed;
        _error.Text = failed ? Localization.Tr(view.Error ?? "") : "";

        foreach (Node n in _body.GetChildren()) { _body.RemoveChild(n); n.QueueFree(); }
        Fill(view);

        _pager.Visible = view.IsPaged;
        _page.Text = $"{Localization.Tr("Page")} {view.Page}";
        Enable(_prev, view.HasPreviousPage && !loading);
        Enable(_next, view.HasNextPage);

        // The scroll bar knows its length once the new rows are laid out, a frame from now.
        float offset = view.ScrollOffset;
        _scroll.ScrollVertical = 0;
        if (offset > 0f)
            GetTree().CreateTimer(0.0).Timeout += () => { if (IsInstanceValid(this) && Usable && _state.Current == view) _scroll.ScrollVertical = (int)offset; };

        // The row the keyboard was on is gone; it goes on from the first row of what replaced it.
        if (!Vx.KeyNav || !(ours || _refocus)) { _refocus = false; return; }
        Control? target = failed ? _retry : FirstItem(_body);
        _refocus = target is null;
        if (target is not null) Callable.From(() => { if (IsInstanceValid(target) && target.IsVisibleInTree()) target.GrabFocus(); }).CallDeferred();
    }

    private static void Enable(VxButton b, bool on)
    {
        b.Disabled = !on;
        b.QueueRedraw();
    }

    private static Control? FirstItem(Node under)
    {
        foreach (Node n in under.GetChildren())
        {
            if (n is VxItem { FocusMode: FocusModeEnum.All, Disabled: false } item) return item;
            if (FirstItem(n) is { } deeper) return deeper;
        }
        return null;
    }

    private void ShowBusy(bool on)
    {
        _pulse?.Kill();
        _pulse = null;
        _busy.Modulate = new Color(1f, 1f, 1f, on ? 1f : 0f);
        if (!on) return;
        _pulse = CreateTween().SetLoops();
        _pulse.TweenProperty(_busy, "modulate:a", 0.35f, 0.45);
        _pulse.TweenProperty(_busy, "modulate:a", 1f, 0.45);
    }

    /// <summary>The search box or the game types above a list. Kept while the same view is open, so typing goes on
    /// undisturbed when an answer arrives.</summary>
    private void ShowTools(XonStatView view)
    {
        if (_toolsFor == view)
        {
            _types?.Show(TypeIndex(view));
            return;
        }
        _toolsFor = view;
        _types = null;
        foreach (Node n in _tools.GetChildren()) { _tools.RemoveChild(n); n.QueueFree(); }
        if (view.Kind == XonStatViewKind.Players)
        {
            LineEdit box = VxControl.Search(view.Query, "Player name", 360f, null);
            void Search() => Go(() => _state.SetQuery(box.Text));
            box.TextSubmitted += _ => Search();
            _tools.AddChild(box);
            _tools.AddChild(new VxButton("Search", VxButton.Kind.Primary, 3, Search));
        }
        else if (view.HasGametypeFilter)
        {
            _typeCodes = view.Kind == XonStatViewKind.Rankings ? XonStatBrowserState.RankingGametypes : XonStatBrowserState.GameFilters;
            _types = new VxSegment(_typeCodes.Select(TypeShort).ToArray(), TypeIndex(view), i => Go(() => _state.SetGametype(_typeCodes[i])), size: 17f, pad: 10f);
            _tools.AddChild(_types);
        }
        _tools.Visible = _tools.GetChildCount() > 0;
    }

    private int TypeIndex(XonStatView view)
    {
        for (int i = 0; i < _typeCodes.Count; i++) if (_typeCodes[i] == view.Gametype) return i;
        return -1;
    }

    private static string TypeShort(string code) => code switch { XonStatBrowserState.AllGametypes => "All", "duel" => "Duel", _ => code.ToUpperInvariant() };

    private static PanelContainer Panel(Control inner, float padX, float padY)
    {
        var p = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        p.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Side, Edge = Vx.Light(0.10f), Corner = 12f, Pad = new Vector2(Vx.F(padX), Vx.F(padY)) });
        p.AddChild(inner);
        return p;
    }
}
