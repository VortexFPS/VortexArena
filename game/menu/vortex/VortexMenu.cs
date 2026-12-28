using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Input;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Engine.Console;
using VortexArena.Common.Diagnostics;
using VortexArena.Game.Menu.Stage;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The Vortex main menu: a bar of tabs along the top, a bar of key hints along the bottom, one <see cref="VxPage"/>
/// between them, and the frozen battle scene (<see cref="MenuStage"/>) behind it all, whose camera moves to a spot of
/// its own for each page. The scene outlives this menu (<see cref="MenuStageHost"/>). During a match it is paused and the
/// match shows through a dark wash instead.
///
/// <para>It is an ordinary <see cref="MenuRoot"/> screen, so the older dialogs still open over it. Unlike them it is
/// laid out in window pixels: it undoes the scaling MenuRoot gives its screens and sizes itself through <see cref="Vx"/>.</para>
/// </summary>
public sealed partial class VortexMenu : MenuScreen, INexposeeDialog, ISelfFramedDialog
{
    public const float TopBar = 76f, SubBar = 52f, BottomBar = 50f;

    private sealed record Tab(string Title, params (string Title, Func<VxPage> Make)[] Pages);

    private static readonly Tab[] Tabs =
    {
        new("Home", ("Home", () => new HomePage())),
        new("Multiplayer", ("Quick play", () => new QuickPlayPage()), ("Servers", () => new ServersPage()), ("Host a match", () => new HostPage())),
        new("Singleplayer", ("Campaign", () => new CampaignPage()), ("Instant action", () => new InstantActionPage()), ("Bot brain", () => new BotBrainPage())),
        new("Media", ("Demos", () => new DemosPage()), ("Screenshots", () => new ScreenshotsPage()), ("Music", () => new MusicPage()),
            ("Guide", () => new GuidePage()), ("Credits", () => new CreditsPage())),
        new("Settings", SettingsPage.Tabs()),
    };

    /// <summary>Page to open on, as "tab" or "tab/page" ("settings/audio"); "title" for the title screen. Used once.</summary>
    public static string? OpenAt;
    private static bool _titleSeen;

    private readonly Dictionary<(int, int), VxPage> _pages = new();
    private readonly int[] _lastSub = new int[Tabs.Length];
    private readonly string? _start;
    private int _tab = -1, _sub;
    private VxPage? _page;
    private Control _root = null!, _pageHost = null!, _chrome = null!;
    private VxHints _hints = null!;
    private readonly List<VxItem> _tabItems = new(), _subItems = new();
    private Control? _overlay, _confirmOverlay, _popup;
    private Control? _focusBefore, _confirmFocusBefore, _popupFocusBefore;
    private Func<bool>? _overlayEscape;
    private Action? _overlayOnClose;
    private MenuStage? _stage;
    private Vector2 _window;
    private float _sizeSetting, _finishSetting;
    private bool _swallowEscape;
    private Tween? _slide;
    private int _lastCvarVer = int.MinValue;
    private string _lastAccountEntry = "";
    private static bool s_transitioning;
    private static ulong s_lastInteractionMsec;

    /// <summary>True during the short 0.22 s page-slide animation so background menu asset warming pauses cleanly.</summary>
    public static bool IsTransitioning => s_transitioning;

    /// <summary>Engine tick (ms) of the latest menu navigation or user input so background prefetching yields during active navigation.</summary>
    public static ulong LastInteractionMsec => System.Threading.Volatile.Read(ref s_lastInteractionMsec);

    internal static void NoteInteraction()
        => System.Threading.Volatile.Write(ref s_lastInteractionMsec, Time.GetTicksMsec());

    /// <summary>The main menu in the style the player picked. Every place that shows the main menu asks here.</summary>
    public static MenuScreen CreateMain()
    {
        if (!Vx.Enabled)
            return new MainMenu();
        return new VortexMenu();
    }

    /// <summary>The page that takes the place of one of Xonotic's dialogs (<see cref="MenuDialogRegistry"/>), or null.</summary>
    public static string? PageFor(string dialog) => !Vx.Enabled ? null : dialog.ToLowerInvariant() switch
    {
        "servers" => "multiplayer/servers",
        "create" or "host" => "multiplayer/hostamatch",
        "campaign" => "singleplayer/campaign",
        "instantaction" => "singleplayer/instantaction",
        "botpolicies" or "botbrain" or "bots" => "singleplayer/botbrain",
        "mutators" => "mutators",
        "serverinfo" => "serverinfo",
        "userbind" => "userbind",
        "cvarlist" => "cvarlist",
        "editorsettings" => "editorsettings",
        "profile" => "profile",
        "playerforge" => "forge",
        "settings" => "settings",
        "inputsettings" => "settings/keys",
        "videosettings" or "skinselector" => "settings/video",
        "languageselector" => "settings/other",
        "guide" => "media/guide",
        _ => null,
    };

    /// <summary>The menu opened on that page, as a dialog over a match; null when the classic menu is in use.</summary>
    public static Control? CreateFor(string dialog) => PageFor(dialog) is { } at ? new VortexMenu(at) : null;

    public VortexMenu(string? start = null) => _start = start;

    public static bool InMatch => MenuCommand.InMatch?.Invoke() == true;
    public Vector2 Window => _window;
    public bool OnTitle => _page is TitlePage;
    /// <summary>The page has the screen to itself, without the bars and their shortcuts.</summary>
    private static bool Alone(VxPage? page) => page is TitlePage or WelcomePage or MigrationWizardPage or ForgePage;
    public VxPage? CurrentPage => _page;

    protected override void BuildUi()
    {
        Name = "VortexMenu";
        MouseFilter = MouseFilterEnum.Pass;
        _root = new Control { Name = "Pixels", MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_root);
        FitWindow();
        BuildFrame();

        string? at = _start ?? OpenAt ?? ClassicStart();
        OpenAt = null;
        if (at is null && !_titleSeen && !InMatch) at = "title";
        Go(at ?? "home", instant: true);

        Resized += OnResized;
        if (Menu is not null) Menu.VisibilityChanged += SyncStage;
        SyncStage();
    }

    /// <summary>Where <c>--menu-screen nexposee:Multiplayer:Servers</c> points, so old launch lines keep working.</summary>
    private static string? ClassicStart()
    {
        string? at = MainMenu.AutoOpen?.Replace(':', '/');
        MainMenu.AutoOpen = null;
        return at;
    }

    public override void _ExitTree()
    {
        s_transitioning = false;
        VortexArena.Game.Client.MenuAssetWarmer.NotifyResume();
        if (Menu is not null && IsInstanceValid(Menu)) Menu.VisibilityChanged -= SyncStage;
        _stage = null;
        MenuStageHost.Hide(this, StageEvent.Away);
        foreach (VxPage p in _pages.Values)
            if (IsInstanceValid(p) && !p.IsInsideTree()) p.Free();
        _pages.Clear();
    }

    // ------------------------------------------------------------------------------------------------ layout

    private void FitWindow()
    {
        _window = FitPixels(this, _root);
        _sizeSetting = MenuState.Cvars.GetFloat(Vx.SizeCvar);
        _finishSetting = MenuState.Cvars.GetFloat(Vx.FinishCvar);
    }

    /// <summary>Undo the scaling MenuRoot gives a screen, so what is under <paramref name="root"/> is laid out in window
    /// pixels, and fit <see cref="Vx"/> to that window. Returns its size.</summary>
    public static Vector2 FitPixels(Control screen, Control root)
    {
        Vector2 host = screen.GetParent() is Control p ? p.Scale : Vector2.One;
        if (host.X <= 0f || host.Y <= 0f) host = Vector2.One;
        Vector2 window = (screen.Size * host).Round();
        if (window.X < 1f) window = screen.GetViewportRect().Size;
        root.Scale = Vector2.One / host;
        root.Size = window;
        Vx.Fit(window);
        return window;
    }

    private void OnResized()
    {
        Vector2 before = _window;
        FitWindow();
        if (before != _window) Rebuild();
    }

    /// <summary>Lay everything out again: the window or the menu size changed. Pages keep what the player had picked.</summary>
    public void Rebuild()
    {
        CloseOverlay();
        foreach (Node n in _root.GetChildren()) { _root.RemoveChild(n); if (n != _pageHost) n.QueueFree(); }
        foreach (VxPage p in _pages.Values) p.Stale = true;
        if (_page is not null) _page.Stale = true;      // the title and welcome pages are not in that list
        foreach (Node n in _pageHost.GetChildren()) _pageHost.RemoveChild(n);
        _pageHost.QueueFree();
        BuildFrame();
        VxPage? page = _page;
        _page = null;
        if (page is not null) Show(page, instant: true);
    }

    private void BuildFrame()
    {
        _root.Theme = Vx.Theme;
        _root.AddChild(new Wash(this).At(0f, 0f, 0f, 0f));
        _pageHost = new Control { Name = "Page", MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        _root.AddChild(_pageHost);
        _chrome = new Control { Name = "Bars", MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        _root.AddChild(_chrome);
        _match = NowMatch();
        _pageHost.OffsetTop = Vx.F(MatchBarFor(_page));
        BuildMatchBar();                    // under the active tab, which hangs over it

        // ---- the top bar
        var top = new Panel { MouseFilter = MouseFilterEnum.Stop }.At(0f, 0f, 0f, null, h: TopBar);
        top.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.A(Vx.Ink, 0.94f), Under = Vx.A(Vx.Blue, 0.6f) });
        _chrome.AddChild(top);
        var row = Vx.Row(0f).At(48f, 0f, 48f, null, h: TopBar + 5f);
        top.AddChild(row);
        var brand = new VxItem(0f, TopBar, null, () => Go("home")) { FocusMode = FocusModeEnum.None, SizeFlagsVertical = SizeFlags.ShrinkBegin };
        Texture2D? emblem = Vx.Svg("emblem", 40f), word = Vx.Svg("wordmark", 34f);
        float ew = emblem?.GetWidth() ?? 0f, ww = word?.GetWidth() ?? 0f;
        brand.CustomMinimumSize = new Vector2(ew + ww + Vx.F(12), Vx.F(TopBar));
        brand.Painter = x =>
        {
            if (emblem is not null) x.DrawTexture(emblem, new Vector2(0f, Mathf.Round((x.Size.Y - emblem.GetHeight()) * 0.5f)));
            if (word is not null) x.DrawTexture(word, new Vector2(ew + Vx.F(12), Mathf.Round((x.Size.Y - word.GetHeight()) * 0.5f)));
        };
        row.AddChild(brand);
        row.AddChild(Vx.Gap(40f));
        _tabItems.Clear();
        for (int i = 0; i < Tabs.Length; i++)
        {
            int at = i;
            string text = Localization.Tr(Tabs[i].Title).ToUpperInvariant();
            var t = new VxItem(0f, TopBar + 5f, x =>
            {
                float bar = Vx.F(TopBar);
                if (x.Selected) Vx.PaintSelection(x, x.Box);
                else if (x.Hot) x.DrawRect(new Rect2(0f, 0f, x.Size.X, bar - Vx.L(2)), Vx.Light(0.10f));
                x.Put(0f, bar * 0.5f, text, Vx.Face.Display, 18f, x.Selected ? Vx.SelectionText : null, x.Size.X, 0);
            }, () => GoTab(at)) { Selected = i == _tab };
            t.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Display, 18f) + Vx.F(40), Vx.F(TopBar + 5f));
            _tabItems.Add(t);
            row.AddChild(t);
        }
        row.AddChild(Vx.Spring());
        _profileOf = ProfileKey();
        row.AddChild(_profile = BuildProfile());

        // ---- the bottom bar
        var bottom = new Panel { MouseFilter = MouseFilterEnum.Stop }.At(0f, null, 0f, 0f, h: BottomBar);
        bottom.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.A(Vx.Ink, 0.94f) });
        _chrome.AddChild(bottom);
        bottom.AddChild(_hints = new VxHints(this).At(48f, 0f, 48f, 0f));
        BuildSubTabs();
        _chrome.Visible = !Alone(_page);
    }

    // ---- the match bar: what runs behind the menu, and the way back or out

    private MatchBarState _match = MatchBarState.Hidden;
    private VxItem? _matchText;
    private double _matchLook;

    /// <summary>How many design units lower this page begins because of the match bar. 0 without a match.</summary>
    public float MatchBarFor(VxPage? page) => MatchBarState.HeightFor(_match.Visible, Alone(page));

    private static MatchBarState NowMatch()
    {
        if (!InMatch) return MatchBarState.Hidden;
        MatchSnapshot? match = MenuCommand.Match?.Invoke();
        return MatchBarState.For(true, false, match, VxServers.ModeShort(match?.Gametype ?? ""), VxServers.MapTitle(match?.Map ?? ""), Localization.Tr);
    }

    /// <summary>The match goes on behind the menu: its clock and scores move, and it can begin or end.</summary>
    private void WatchMatch(double delta)
    {
        if (!IsVisibleInTree() || ((_matchLook += delta) < 0.25 && _match.Visible == InMatch)) return;
        _matchLook = 0;
        MatchBarState now = NowMatch();
        if (now.Visible != _match.Visible) { Rebuild(); return; }
        _match = now;
        _matchText?.QueueRedraw();
    }

    private void BuildMatchBar()
    {
        _matchText = null;
        if (!_match.Visible) return;
        const float high = MatchBarState.BarHeight;
        var bar = new Panel { Name = "MatchBar", MouseFilter = MouseFilterEnum.Stop }.At(0f, TopBar, 0f, null, h: high);
        bar.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.A(Vx.Ink.Lerp(Vx.Blue, 0.2f), 0.8f), Under = Vx.A(Vx.Blue, 0.6f) });
        _chrome.AddChild(bar);
        _matchText = new VxItem(0f, high, PaintMatch) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        bar.AddChild(Vx.Row(12f, _matchText,
            MatchPill("Resume", () => Menu?.RequestResume(), leave: false),
            // The same way out as in the quick menu, at once and for either kind of match.
            MatchPill("Leave match", () => Menu?.RequestDisconnect(), leave: true)).At(48f, 0f, 48f, null, h: high));
    }

    private void PaintMatch(VxItem x)
    {
        MatchBarState at = _match;
        float left = Vx.F(8), cy = Mathf.Round(x.Size.Y * 0.5f), end = x.Size.X - Vx.F(16);
        x.DrawCircle(new Vector2(left, cy), Vx.F(6), at.Tone switch { MatchBarTone.Recording => Vx.Cyan, MatchBarTone.Watching => Vx.Amber, _ => Vx.Green }, true, -1f, true);
        left += Vx.F(24);
        if (MenuCommand.MatchInfo?.Invoke().Gametype is { Length: > 0 } mode && Vx.ModeIcon(mode) is { } icon)
        {
            x.Icon(icon, left, cy, 32f, Vx.Frost);
            left += Vx.F(32 + 14);
        }
        // The teams keep their place on the right of the text; what is long is shortened before them.
        float teams = 0f;
        foreach (MatchBarTeam t in at.Teams) teams += Vx.Width(t.Text, Vx.Face.Bold, 21f) + Vx.F(20);
        if (teams > 0f) teams += Vx.F(22);
        float room = Mathf.Max(0f, end - teams - left);
        void Word(string text, Vx.Face face, float size, Color color, float gap)
        {
            if (text.Length == 0 || room <= Vx.F(24)) return;
            float w = Mathf.Min(Vx.Width(text, face, size), room);
            x.Put(left, cy, text, face, size, color, w + 1f);
            left += w + Vx.F(gap);
            room -= w + Vx.F(gap);
        }
        Word(at.Lead, Vx.Face.Semi, 21f, Vx.ChipText, 9f);
        Word(at.Title, Vx.Face.Bold, 23f, Vx.White, 12f);
        Word(at.Details, Vx.Face.Semi, 20f, Vx.ChipText, 0f);
        if (teams <= 0f || left + teams > end + Vx.F(24)) return;
        left += Vx.F(20);
        x.DrawRect(new Rect2(Mathf.Round(left), cy - Vx.F(14), Vx.L(1), Vx.F(28)), Vx.Light(0.3f));
        left += Vx.F(20);
        foreach (MatchBarTeam t in at.Teams)
            left += x.Put(left, cy, t.Text, Vx.Face.Bold, 21f, VxPaint.TeamTone(t.Id)) + Vx.F(20);
    }

    /// <summary>A button of the match bar. Leaving is dark red with a light edge, so that it is never taken for the way back.</summary>
    private static VxItem MatchPill(string text, Action press, bool leave)
    {
        string label = Localization.Tr(text);
        float arrow = leave ? 0f : 24f;
        return new VxItem(0f, 46f, x =>
        {
            float cut = Vx.F(11), cy = x.Size.Y * 0.5f;
            Rid rid = x.GetCanvasItem();
            if (leave)
            {
                Vx.Cut(rid, x.Box, Vx.Red, cut);
                Color fill = new Color(Vx.Ink, 1f).Lerp(Vx.Red, x.Down ? 0.55f : x.Hot ? 0.42f : 0.2f);
                Vx.Cut(rid, x.Box.Grow(-Vx.L(2)), fill, cut);
                x.Put(0f, cy, label, Vx.Face.Display, 19f, x.Hot ? Vx.White : Vx.Red.Lightened(0.25f), x.Size.X, 0);
                return;
            }
            Color blue = x.Hot ? Vx.Blue.Lightened(0.18f) : Vx.Blue;
            Vx.Cut(rid, x.Box, x.Down ? blue.Darkened(0.15f) : blue, cut);
            float left = (x.Size.X - Vx.Width(label, Vx.Face.Display, 19f) - Vx.F(arrow)) * 0.5f, r = Vx.F(8);
            x.DrawColoredPolygon(new[] { new Vector2(left, cy - r), new Vector2(left + r * 1.6f, cy), new Vector2(left, cy + r) }, Vx.OnBlue);
            x.Put(left + Vx.F(arrow), cy, label, Vx.Face.Display, 19f, Vx.OnBlue);
        }, press)
        {
            CustomMinimumSize = new Vector2(Vx.Width(label, Vx.Face.Display, 19f) + Vx.F(arrow + 48f), Vx.F(46)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
    }

    private Control _profile = null!;
    private (string, string, string, string) _profileOf;

    private static (string, string, string, string) ProfileKey() =>
        (MenuState.Cvars.GetString("_cl_name"), MenuState.Cvars.GetString("_cl_playermodel"), MenuState.Cvars.GetString("_cl_playerskin"), PlayerAccount.Entry);

    /// <summary>The name and model change in the profile dialog, and arrive late at start-up when the config loads.</summary>
    private void WatchProfile()
    {
        if (ProfileKey() == _profileOf) return;
        Node row = _profile.GetParent();
        int at = _profile.GetIndex();
        row.RemoveChild(_profile);
        _profile.QueueFree();
        _profileOf = ProfileKey();
        row.AddChild(_profile = BuildProfile());
        row.MoveChild(_profile, at);
    }

    private Control BuildProfile()
    {
        string name = MenuColorCodes.Strip(MenuState.Cvars.GetString("_cl_name"));
        if (name.Length == 0) name = "Player";
        string model = MenuState.Cvars.GetString("_cl_playermodel");
        if (model.Length == 0) model = ForgeModels.Default;
        Texture2D? face = MenuSkin.Image(model + "_" + (int)MenuState.Cvars.GetFloat("_cl_playerskin"));
        float w = Mathf.Min(Vx.Width(name, Vx.Face.Bold, 22f), Vx.F(260));
        string entry = Localization.Tr(PlayerAccount.Entry);
        float up = entry.Length > 0 ? Vx.F(11) : 0f, entryW = entry.Length > 0 ? Vx.Width(entry, Vx.Face.Semi, 18f) : 0f, both = Mathf.Max(w, entryW);
        var it = new VxItem(0f, TopBar, x =>
        {
            if (x.Selected) Vx.Cut(x.GetCanvasItem(), x.Box, Vx.Frost, Vx.F(12));
            else if (x.Hot) x.DrawRect(new Rect2(0f, 0f, x.Size.X, x.Size.Y - Vx.L(2)), Vx.Light(0.10f));
            float s = Vx.F(46), cy = x.Size.Y * 0.5f;
            var r = new Rect2(Vx.F(12), Mathf.Round(cy - s * 0.5f), s, s);
            x.DrawRect(r, x.Selected ? Vx.Ink : Vx.Light(0.12f));
            if (face is not null)
            {
                // The previews are tall full-body pictures; the head and shoulders are the top third.
                Vector2 t = face.GetSize();
                float side = Mathf.Min(t.X, t.Y) * 0.42f;
                x.DrawTextureRectRegion(face, r, new Rect2((t.X - side) * 0.5f, 0f, side, side));
            }
            x.Put(Vx.F(12 + 46 + 14), cy - up, name, Vx.Face.Bold, 22f, null, w + 2f);
        }, () => Go("profile")) { Selected = _page is ProfilePage };
        it.CustomMinimumSize = new Vector2(both + Vx.F(12 + 46 + 14 + 14), Vx.F(TopBar));
        it.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        it.TooltipText = Localization.Tr("Your name, player model and colors");
        if (entry.Length > 0)
            it.AddChild(new VxItem(0f, 26f, x => x.Put(0f, x.Size.Y * 0.5f, entry, Vx.Face.Semi, 18f, it.Selected ? Vx.MutedInk : x.Hot || _page is SignInPage or AccountPage ? Vx.Frost : Vx.Cyan),
                () => Go(PlayerAccount.SignedIn ? "account" : "signin"))
                { Position = new Vector2(Vx.F(12 + 46 + 14), Vx.F(TopBar * 0.5f)), Size = new Vector2(entryW + Vx.F(6), Vx.F(26)), TooltipText = Localization.Tr("Your player account") });
        return it;
    }

    private void BuildSubTabs()
    {
        if (_chrome.FindChild("SubBar", false, false) is { } old) { _chrome.RemoveChild(old); old.QueueFree(); }
        _subItems.Clear();
        if (_tab < 0 || _page is SettingsPage || Tabs[_tab].Pages.Length < 2)
            return;
        var bar = new Panel { Name = "SubBar", MouseFilter = MouseFilterEnum.Stop }.At(0f, TopBar, 0f, null, h: SubBar);
        // Moved by the rounded height, as the page is, so that no line of the match shows between them.
        bar.OffsetTop += Vx.F(MatchBarFor(_page));
        bar.OffsetBottom += Vx.F(MatchBarFor(_page));
        bar.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Side });
        _chrome.AddChild(bar);
        _chrome.MoveChild(bar, 0);          // under the active tab, which hangs over it
        var row = Vx.Row(32f).At(48f, 0f, 48f, null, h: SubBar);
        bar.AddChild(row);
        for (int i = 0; i < Tabs[_tab].Pages.Length; i++)
        {
            int at = i;
            string text = Localization.Tr(Tabs[_tab].Pages[i].Title);
            var t = new VxItem(0f, SubBar, x =>
            {
                Color c = x.Selected || x.Hot ? Vx.Frost : Vx.Muted;
                x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Semi, 21f, c);
                if (x.Selected) x.DrawRect(new Rect2(0f, x.Size.Y - Vx.L(3), x.Size.X, Vx.L(3)), Vx.Blue);
            }, () => GoPage(_tab, at)) { Selected = i == _sub };
            t.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Semi, 21f), Vx.F(SubBar));
            _subItems.Add(t);
            row.AddChild(t);
        }
        row.AddChild(Vx.Spring());
        Control? tools = _page?.BarTools();
        if (tools is not null) row.AddChild(tools);
    }

    // -------------------------------------------------------------------------------------------- navigation

    /// <summary>Open a page by name: "home", "multiplayer/servers", "settings/audio", "title".</summary>
    public void Go(string at, bool instant = false)
    {
        string[] part = at.Split('/', 2);
        if (part[0].Equals("title", StringComparison.OrdinalIgnoreCase))
        {
            _tab = -1;
            Show(new TitlePage(), instant);
            return;
        }
        if (part[0].Equals("forge", StringComparison.OrdinalIgnoreCase))
        {
            if (part.Length < 2 && _page is ForgePage) return;
            void Missing(string text)
            {
                Go("profile", instant);
                Ask("Player Forge unavailable", text, ("OK", () => { }));
            }
            if (MenuState.Vfs is not { } assets || !assets.Exists("forge/wardrobe.json")
                || !assets.Exists("forge/kits.json") || !assets.Exists("forge/meridian_m.vfk")
                || !assets.Exists(Formats.Forge.ForgeMesh.Donor))
            {
                Missing("Install the Vortex Arena character data and Erebus player rig.");
                return;
            }
            ForgePage forge;
            try
            {
                forge = new ForgePage(part.Length > 1 ? part[1] : "");
            }
            catch (Exception e)
            {
                GD.PushWarning(e.ToString());
                Missing("The character data is damaged. Install it again.");
                return;
            }
            (_titleSeen, _tab, _sub) = (true, -1, 3);
            Show(forge, instant);
            return;
        }
        if (part[0].Equals("profile", StringComparison.OrdinalIgnoreCase))
        {
            if (_page is ProfilePage) return;
            (_titleSeen, _tab, _sub) = (true, -1, 0);
            if (!_pages.TryGetValue((-1, 0), out VxPage? profile)) _pages[(-1, 0)] = profile = new ProfilePage();
            if (_page is ForgePage) profile.Stale = true;
            Show(profile, instant);
            return;
        }
        if (part[0].Equals("welcome", StringComparison.OrdinalIgnoreCase))
        {
            (_titleSeen, _tab, _sub) = (true, -1, 0);
            Show(new WelcomePage(), instant);
            return;
        }
        if (part[0].Equals("migrate", StringComparison.OrdinalIgnoreCase))
        {
            if (_page is MigrationWizardPage) return;
            (_titleSeen, _tab, _sub) = (true, -1, 0);
            Show(new MigrationWizardPage(), instant);
            return;
        }
        if (part[0].ToLowerInvariant() is "signin" or "account" && PlayerAccount.Entry.Length > 0)
        {
            // One of the two fits, whichever was asked for.
            bool signedIn = PlayerAccount.SignedIn;
            if (signedIn ? _page is AccountPage : _page is SignInPage) return;
            (_titleSeen, _tab, _sub) = (true, -1, signedIn ? 2 : 1);
            if (!_pages.TryGetValue((-1, _sub), out VxPage? account)) _pages[(-1, _sub)] = account = signedIn ? new AccountPage() : new SignInPage();
            Show(account, instant);
            return;
        }
        if (part[0].Equals("mutators", StringComparison.OrdinalIgnoreCase))
        {
            Go("multiplayer/hostamatch", instant);
            VxMutatorsOverlay.Open(this);
            return;
        }
        if (part[0].Equals("serverinfo", StringComparison.OrdinalIgnoreCase))
        {
            Go("multiplayer/servers", instant);
            VxServerInfoOverlay.Open(this, part.Length > 1 ? part[1] : "");
            return;
        }
        if (part[0].Equals("userbind", StringComparison.OrdinalIgnoreCase))
        {
            Go("settings/keys", instant);
            VxUserbindOverlay.Open(this, part.Length > 1 ? part[1] : "userbind1");
            return;
        }
        if (part[0].Equals("cvarlist", StringComparison.OrdinalIgnoreCase))
        {
            Go("settings/other", instant);
            VxCvarListOverlay.Open(this);
            return;
        }
        if (part[0].Equals("editorsettings", StringComparison.OrdinalIgnoreCase))
        {
            Go("settings/other", instant);
            Formats.Vmap.EditorSettingsPage? ep = part.Length > 1 && Formats.Vmap.EditorSettingsPageInfo.TryParse(part[1], out Formats.Vmap.EditorSettingsPage parsed)
                ? parsed
                : null;
            VxEditorSettingsOverlay.Open(this, ep);
            return;
        }
        int tab = Array.FindIndex(Tabs, t => t.Title.StartsWith(part[0], StringComparison.OrdinalIgnoreCase));
        if (tab < 0) tab = 0;
        int sub = part.Length < 2 ? _lastSub[tab]
            : Array.FindIndex(Tabs[tab].Pages, p => p.Title.Replace(" ", "").StartsWith(part[1].Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
        GoPage(tab, Mathf.Max(0, sub), instant);
    }

    private void GoTab(int tab) => GoPage(tab, _lastSub[tab]);

    private void GoPage(int tab, int sub, bool instant = false)
    {
        _titleSeen = true;
        if (tab == _tab && sub == _sub && _page is not null)
            return;
        // Every settings category is the same page: from one to the next nothing leaves or arrives, so nothing moves.
        bool settings = tab == SettingsTab, within = settings && _page is SettingsPage;
        (_tab, _sub, _lastSub[tab]) = (tab, sub, sub);
        (int, int) key = (tab, settings ? 0 : sub);
        if (!_pages.TryGetValue(key, out VxPage? page))
            _pages[key] = page = Tabs[tab].Pages[sub].Make();
        if (within && ReferenceEquals(page, _page))
        {
            NoteInteraction();
            CloseOverlay();
            EndSlide(page);
            ((SettingsPage)page).SwitchTo(sub);
            _hints.Refresh();
            if (Vx.KeyNav) Callable.From(FocusPage).CallDeferred();
            return;
        }
        (page as SettingsPage)?.SwitchTo(sub);
        Show(page, instant);
    }

    private static readonly int SettingsTab = Array.FindIndex(Tabs, t => t.Title == "Settings");

    /// <summary>Put a page that is still sliding in where it ends up.</summary>
    private void EndSlide(VxPage page)
    {
        _slide?.Kill();
        _slide = null;
        page.Modulate = Colors.White;
        page.Position = Vector2.Zero;
        if (!s_transitioning) return;
        s_transitioning = false;
        VortexArena.Game.Client.MenuAssetWarmer.NotifyResume();
    }

    private void Show(VxPage page, bool instant)
    {
        NoteInteraction();
        CloseOverlay();
        if (_page is { } old)
        {
            old.Leave();
            _pageHost.RemoveChild(old);
            if (Alone(old)) old.QueueFree();
        }
        _page = page;
        SyncStage();
        page.Host = this;
        _pageHost.OffsetTop = Vx.F(MatchBarFor(page));
        page.At(0f, 0f, 0f, 0f);
        _pageHost.AddChild(page);
        page.EnsureBuilt();
        _chrome.Visible = !Alone(page);
        if (_profile is VxItem who) { who.Selected = page is ProfilePage; foreach (Node n in who.GetChildren()) ((CanvasItem)n).QueueRedraw(); }
        for (int i = 0; i < _tabItems.Count; i++) _tabItems[i].Selected = i == _tab;
        BuildSubTabs();
        page.Enter();
        _hints.Refresh();
        _stage?.ShowShot(page.Shot, instant);

        _slide?.Kill();
        s_transitioning = false;
        page.Modulate = Colors.White;
        page.Position = Vector2.Zero;
        if (!instant && MenuState.Cvars.GetFloat("menu_animations") != 0f)
        {
            s_transitioning = true;
            page.Modulate = new Color(1f, 1f, 1f, 0f);
            page.Position = new Vector2(0f, Vx.F(14));
            _slide = CreateTween().SetParallel().SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            _slide.TweenProperty(page, "modulate:a", 1f, 0.22f);
            _slide.TweenProperty(page, "position:y", 0f, 0.22f);
            _slide.Finished += () => { s_transitioning = false; VortexArena.Game.Client.MenuAssetWarmer.NotifyResume(); };
        }
        else
        {
            VortexArena.Game.Client.MenuAssetWarmer.NotifyResume();
        }
        if (Vx.KeyNav) Callable.From(FocusPage).CallDeferred();
        if (_notice && !Alone(page)) ShowNotice();
    }

    public void RefreshHints() => _hints.Refresh();

    /// <summary>Ask the page for its <see cref="VxPage.BarTools"/> again.</summary>
    public void RefreshBar() => BuildSubTabs();

    private void FocusPage()
    {
        if (!IsInstanceValid(this) || _page is null || _overlay is not null || _popup is not null || GetViewport() is null) return;
        (_page.First is { } f && IsInstanceValid(f) && f.IsVisibleInTree() ? f : FirstFocusable(_page))?.GrabFocus();
    }

    private static Control? FirstFocusable(Node n)
    {
        foreach (Node c in n.GetChildren())
        {
            if (c is Control { Visible: true } k && k.FocusMode == FocusModeEnum.All && c is not VxItem { Disabled: true }) return k;
            if (FirstFocusable(c) is { } deep) return deep;
        }
        return null;
    }

    /// <summary>One page along: through this tab's pages, or the tabs themselves.</summary>
    private void Step(int by, bool pages)
    {
        if (Alone(_page)) return;
        if (pages && _page is ProfilePage profile) { profile.Step(by); return; }
        if (pages && _tab >= 0 && Tabs[_tab].Pages.Length > 1)
        {
            int n = Tabs[_tab].Pages.Length, sub = Mathf.PosMod(_sub + by, n);
            GoPage(_tab, sub);
        }
        else
            GoTab(_tab < 0 ? by > 0 ? 0 : Tabs.Length - 1 : Mathf.PosMod(_tab + by, Tabs.Length));
    }

    /// <summary>True while key presses are meant for this page: nothing is open over it and the menu is in front.</summary>
    public bool Listening(VxPage page) => ReferenceEquals(page, _page) && _overlay is null && _confirmOverlay is null && _popup is null && OnTop && IsVisibleInTree() && !VortexArena.Game.Console.ConsoleState.IsOpen;

    private bool OnTop => Menu is null || ReferenceEquals(Menu.Current, this);

    public override void _Input(InputEvent e)
    {
        if (!OnTop || !IsVisibleInTree())
            return;
        if (e is InputEventKey { Pressed: true } or InputEventMouseButton { Pressed: true } or InputEventJoypadButton { Pressed: true })
            NoteInteraction();
        if (Vx.NavFrom(e, GetViewport()) is { } now && now != Vx.KeyNav)
        {
            Vx.KeyNav = now;
            Control? f = GetViewport().GuiGetFocusOwner();
            f?.QueueRedraw();
            if (now && (f is null || !IsAncestorOf(f)))
            {
                FocusPage();
                // The first press only shows where the keyboard is, unless the page shows that already.
                if (!OnTitle && _page?.ShowsFirst != true) GetViewport().SetInputAsHandled();
            }
        }
        // An open list or prompt owns Escape, both halves of it: in a match the shell acts on the release.
        if (e is InputEventKey { Keycode: Key.Escape, Echo: false } esc)
        {
            if (esc.Pressed && _confirmOverlay is not null) { CloseConfirmOverlay(); _swallowEscape = true; GetViewport().SetInputAsHandled(); }
            else if (esc.Pressed && _popup is not null) { ClosePopup(); _swallowEscape = true; GetViewport().SetInputAsHandled(); }
            else if (esc.Pressed && _overlay is not null)
            {
                if (_overlayEscape?.Invoke() != true) CloseOverlay();
                _swallowEscape = true;
                GetViewport().SetInputAsHandled();
            }
            // Outside a match Escape arrives at Back by itself; in one the shell would close the menu first.
            else if (esc.Pressed && InMatch && _page is ProfilePage && !VortexArena.Game.Console.ConsoleState.IsOpen && _page.Back()) { _swallowEscape = true; GetViewport().SetInputAsHandled(); }
            else if (!esc.Pressed && _swallowEscape) { _swallowEscape = false; GetViewport().SetInputAsHandled(); }
        }
        if (OnTitle && _overlay is null && _confirmOverlay is null && _popup is null && e is (InputEventKey { Pressed: true, Echo: false } or InputEventMouseButton { Pressed: true } or InputEventJoypadButton { Pressed: true }))
        {
            if (VortexArena.Game.Console.ConsoleState.IsOpen) return;
            if (e is InputEventKey { Keycode: Key.Escape or Key.Quoteleft or Key.Print or Key.Alt or Key.Meta or Key.F12 }) return;
            GetViewport().SetInputAsHandled();
            Go(MigrationWizardPage.OfferAtStart() ? "migrate" : WelcomePage.Due ? "welcome" : "home");
        }
    }

    public override void _UnhandledInput(InputEvent e)
    {
        // An older window over this menu: nothing else closes it on Escape. In a match the shell does.
        if (!OnTop && !InMatch && IsVisibleInTree() && Menu is { CanPop: true, Current: not (VortexMenu or IQcDialog { QcClosable: false }) }
            && !VortexArena.Game.Console.ConsoleState.IsOpen
            && e is (InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } or InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B }))
        {
            GetViewport().SetInputAsHandled();
            Menu.Pop();
            return;
        }
        if (!OnTop || !IsVisibleInTree() || _overlay is not null || _confirmOverlay is not null || _popup is not null)
            return;
        int tab = 0, page = 0;
        if (e is InputEventKey { Pressed: true, Echo: false } k)
        {
            if (k.Keycode == Key.Escape && !InMatch) { GetViewport().SetInputAsHandled(); Back(); return; }
            tab = k.Keycode == Key.Q ? -1 : k.Keycode == Key.E ? 1 : 0;
            page = k.Keycode == Key.Pageup ? -1 : k.Keycode == Key.Pagedown ? 1 : 0;
        }
        else if (e is InputEventJoypadButton { Pressed: true } j)
        {
            if (j.ButtonIndex == JoyButton.B) { GetViewport().SetInputAsHandled(); Back(); return; }
            if (j.ButtonIndex is JoyButton.X or JoyButton.Y && _page is { } on && on.PadKey(j.ButtonIndex == JoyButton.X ? 0 : 1) is { } letter)
            {
                GetViewport().SetInputAsHandled();
                on.PressShortcut(letter);
                return;
            }
            tab = j.ButtonIndex == JoyButton.LeftShoulder ? -1 : j.ButtonIndex == JoyButton.RightShoulder ? 1 : 0;
        }
        else if (e is InputEventJoypadMotion { AxisValue: > 0.9f } m && _trigger != m.Axis)
        {
            page = m.Axis == JoyAxis.TriggerLeft ? -1 : m.Axis == JoyAxis.TriggerRight ? 1 : 0;
            if (page != 0) _trigger = m.Axis;
        }
        else if (e is InputEventJoypadMotion { AxisValue: < 0.3f } r && _trigger == r.Axis) _trigger = JoyAxis.Invalid;
        if (tab == 0 && page == 0)
            return;
        GetViewport().SetInputAsHandled();
        Step(tab + page, page != 0);
    }

    private JoyAxis _trigger = JoyAxis.Invalid;

    /// <summary>Escape: out of whatever the page has open, then to Home, then the question whether to quit.</summary>
    public void Back()
    {
        if (_confirmOverlay is not null) { CloseConfirmOverlay(); return; }
        if (_popup is not null) { ClosePopup(); return; }
        if (_overlay is not null)
        {
            if (_overlayEscape?.Invoke() != true) CloseOverlay();
            return;
        }
        if (_page?.Back() == true) return;
        if (InMatch) { Menu?.RequestResume(); return; }
        if (Menu?.CanPop == true && OnTop) { Menu.Pop(); return; }
        if (!OnTitle && _tab != 0) { Go("home"); return; }
        AskQuit();
    }

    public void AskQuit() => Ask(QuitTitle, null, QuitAnswers);

    internal const string QuitTitle = "Quit Vortex Arena?";
    internal static (string, Action)[] QuitAnswers => new (string, Action)[] { ("Quit", () => { MenuState.SaveUserConfig(); MenuCommand.Quit?.Invoke(); }), ("Stay", () => { }) };

    // ------------------------------------------------------------------------------------- lists and prompts

    /// <summary>Open a list of choices under a control (works over both pages and modal overlays).</summary>
    public void Pick(Control from, IReadOnlyList<string> labels, int selected, Action<int> pick)
    {
        ClosePopup();
        _popupFocusBefore = from;
        var box = new Rect2(_root.GetGlobalTransform().AffineInverse() * from.GetGlobalRect().Position, from.Size);
        _root.AddChild(_popup = new VxPopup(box, _window, labels, selected, pick, PopupClosed));
    }

    /// <summary>A question over the page. The first answer is the one the player asked for.</summary>
    public void Ask(string title, string? text, params (string Label, Action Do)[] answers)
    {
        (VxPanel panel, Control calm) = Question(title, text, CloseOverlay, answers);
        Overlay(panel, calm);
    }

    /// <summary>The panel of a question, and the answer that changes nothing, where the keyboard starts.</summary>
    internal static (VxPanel Panel, Control Calm) Question(string title, string? text, Action close, (string Label, Action Do)[] answers)
    {
        var panel = new VxPanel(gap: 18f, fill: Vx.Solid);
        panel.Body.AddChild(Vx.T(title, Vx.Face.Display, 27f));
        if (text is not null)
        {
            Label body = Vx.T(text, Vx.Face.Body, 18f, Vx.ChipText, wrap: true);
            body.CustomMinimumSize = new Vector2(Vx.F(520), 0f);
            panel.Body.AddChild(body);
        }
        HBoxContainer row = Vx.Row(12f);
        for (int i = 0; i < answers.Length; i++)
        {
            Action act = answers[i].Do;
            row.AddChild(new VxButton(answers[i].Label, i == 0 ? VxButton.Kind.Primary : VxButton.Kind.Plain, 2, () => { close(); act(); }, 160f));
        }
        panel.Body.AddChild(Vx.Pad(row, 0f, 8f, 0f, 0f));
        return (panel, row.GetChild<Control>(answers.Length > 1 ? 1 : 0));
    }

    /// <summary>Put a panel in the middle of the window, over everything, until <see cref="CloseOverlay"/>.</summary>
    public void Overlay(VxPanel panel, Control? focus, Func<bool>? onEscape = null, Action? onClose = null)
    {
        CloseOverlay();
        _focusBefore = GetViewport().GuiGetFocusOwner();
        _overlayEscape = onEscape;
        _overlayOnClose = onClose;
        _root.AddChild(_overlay = Veil(panel));
        // Also with the mouse, where it does not show: a key pressed next belongs to this, not to the page behind it.
        if (focus is not null) Callable.From(() => { if (IsInstanceValid(focus)) focus.GrabFocus(); }).CallDeferred();
    }

    /// <summary>A dark sheet over the window with a panel in the middle.</summary>
    internal static Control Veil(VxPanel panel)
    {
        var veil = new ColorRect { Color = Vx.A(Vx.Ink, 0.72f), MouseFilter = MouseFilterEnum.Stop }.At(0f, 0f, 0f, 0f);
        var centre = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        centre.AddChild(panel);
        veil.AddChild(centre);
        veil.Theme = Vx.Theme;
        return veil;
    }

    private bool _notice;

    /// <summary>The notice that this is a development build, shown once per start unless the player turned it off.</summary>
    public void ShowNotice()
    {
        _notice = true;
        if (Alone(_page) || _page is null) return;
        _notice = false;

        var panel = new VxPanel(gap: 14f, fill: Vx.Solid);
        panel.Body.AddChild(Vx.T("Development release", Vx.Face.Display, 27f));
        void Line(string text)
        {
            Label l = Vx.T(text, Vx.Face.Body, 18f, Vx.ChipText, wrap: true);
            l.CustomMinimumSize = new Vector2(Vx.F(640), 0f);
            panel.Body.AddChild(l);
        }
        Line("This is a development build of Vortex Arena, not a finished game. Some features are incomplete, some may be broken, and performance, balance and content still change between builds.");
        Line("If you run into something broken, please report it on our Discord.");
        bool again = MenuState.Cvars.GetFloat("cl_startup_disclaimer") != 0f;
        panel.Body.AddChild(new VxCheck("Don't show this again", !again, on => VxServers.Save("cl_startup_disclaimer", on ? "0" : "1")) { SizeFlagsHorizontal = SizeFlags.ShrinkBegin });
        var ok = new VxButton("Continue", VxButton.Kind.Primary, 2, () => { CloseOverlay(); MenuState.SaveUserConfig(); }, 180f);
        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, ok,
            new VxButton("Report a problem", VxButton.Kind.Plain, 2, () => ConfirmExternalLink("https://discord.gg/HnK4KfuQ2q")) { TooltipText = Localization.Tr("Opens the support Discord in your web browser") },
            new VxButton("Community Discord", VxButton.Kind.Plain, 2, () => ConfirmExternalLink("https://discord.gg/BVHvsefBqp")) { TooltipText = Localization.Tr("Opens the community Discord in your web browser") }), 0f, 8f, 0f, 0f));
        Overlay(panel, ok);
    }

    /// <summary>
    /// Confirm before opening an external web URL in the OS browser. Stacks above any active page or
    /// overlay (such as Licenses or the Development release notice) so Cancel or Escape returns cleanly
    /// without losing the underlying overlay.
    /// </summary>
    public void ConfirmExternalLink(string? url, Action<string>? open = null)
    {
        if (ExternalLinkGuard.CreatePrompt(url) is not { } prompt)
        {
            if (!string.IsNullOrWhiteSpace(url))
                Log.Warn($"[menu] refused to open non-web external link: {url}");
            return;
        }
        Action<string> opener = open ?? OpenExternalUrl;

        CloseConfirmOverlay();
        _confirmFocusBefore = GetViewport().GuiGetFocusOwner();

        var panel = new VxPanel(gap: 16f, fill: Vx.Solid);
        panel.Body.AddChild(Vx.T(prompt.Title, Vx.Face.Display, 27f));
        Label body = Vx.T(prompt.Body, Vx.Face.Body, 18f, Vx.ChipText, wrap: true);
        body.CustomMinimumSize = new Vector2(Vx.F(560), 0f);
        panel.Body.AddChild(body);

        var urlBox = new LineEdit
        {
            Text = prompt.Url,
            Editable = false,
            SelectingEnabled = true,
            CaretBlink = false,
            CaretColumn = 0,
            CustomMinimumSize = new Vector2(Vx.F(560), Vx.F(42)),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        urlBox.AddThemeFontOverride("font", Vx.Get(Vx.Face.Medium));
        urlBox.AddThemeFontSizeOverride("font_size", Vx.Fs(17f));
        urlBox.AddThemeColorOverride("font_uneditable_color", Vx.Frost);
        urlBox.AddThemeColorOverride("selection_color", Vx.A(Vx.Blue, 0.45f));
        var boxStyle = new StyleBoxFlat
        {
            BgColor = Vx.Ink,
            BorderColor = Vx.Light(0.22f),
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            ContentMarginLeft = Vx.F(12),
            ContentMarginRight = Vx.F(12),
            ContentMarginTop = Vx.F(6),
            ContentMarginBottom = Vx.F(6),
        };
        urlBox.AddThemeStyleboxOverride("read_only", boxStyle);
        urlBox.AddThemeStyleboxOverride("normal", boxStyle);
        urlBox.AddThemeStyleboxOverride("focus", boxStyle);
        panel.Body.AddChild(urlBox);

        var openBtn = new VxButton(prompt.OpenLabel, VxButton.Kind.Primary, 2, () => { CloseConfirmOverlay(); opener(prompt.Url); }, 160f);
        var cancelBtn = new VxButton(prompt.CancelLabel, VxButton.Kind.Plain, 2, CloseConfirmOverlay, 160f);
        panel.Body.AddChild(Vx.Pad(Vx.Row(12f, openBtn, cancelBtn), 0f, 8f, 0f, 0f));

        _root.AddChild(_confirmOverlay = Veil(panel));
        Callable.From(() => { if (IsInstanceValid(cancelBtn)) cancelBtn.GrabFocus(); }).CallDeferred();
    }

    public void CloseConfirmOverlay()
    {
        if (_confirmOverlay is null) return;
        _confirmOverlay.QueueFree();
        _confirmOverlay = null;
        if (Vx.KeyNav && _confirmFocusBefore is not null && IsInstanceValid(_confirmFocusBefore) && _confirmFocusBefore.IsVisibleInTree())
            _confirmFocusBefore.GrabFocus();
        _confirmFocusBefore = null;
    }

    internal static void OpenExternalUrl(string url)
    {
        if (Array.IndexOf(OS.GetCmdlineArgs(), "--menu-script") >= 0)
        {
            GD.Print($"[menu] external link to open: {url}");
            return;
        }
        Log.Info($"[menu] opening {url}");
        Error err = OS.ShellOpen(url);
        if (err != Error.Ok)
            Log.Warn($"[menu] could not open {url} ({err}) — copy the address from the dialog instead.");
    }

    private void PopupClosed()
    {
        _popup = null;
        if (Vx.KeyNav && _popupFocusBefore is not null && IsInstanceValid(_popupFocusBefore) && _popupFocusBefore.IsVisibleInTree())
            _popupFocusBefore.GrabFocus();
        _popupFocusBefore = null;
    }

    public void ClosePopup()
    {
        if (_popup is null) return;
        _popup.QueueFree();
        PopupClosed();
    }

    private void OverlayClosed()
    {
        _overlay = null;
        _overlayEscape = null;
        if (Vx.KeyNav && _focusBefore is not null && IsInstanceValid(_focusBefore) && _focusBefore.IsVisibleInTree()) _focusBefore.GrabFocus();
        _focusBefore = null;
    }

    public void CloseOverlay()
    {
        CloseConfirmOverlay();
        ClosePopup();
        if (_overlay is null) return;
        Action? onClose = _overlayOnClose;
        _overlayOnClose = null;
        _overlay.QueueFree();
        OverlayClosed();
        onClose?.Invoke();
    }

    // ------------------------------------------------------------------------------------------- every frame

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample("vortexmenu");
        int cv = MenuState.Cvars.ChangeVersion;
        string acct = PlayerAccount.Entry;
        if (cv == 0 || cv != _lastCvarVer || !ReferenceEquals(acct, _lastAccountEntry))
        {
            _lastCvarVer = cv;
            _lastAccountEntry = acct;
            if (MenuState.Cvars.GetFloat(Vx.SizeCvar) != _sizeSetting || MenuState.Cvars.GetFloat(Vx.FinishCvar) != _finishSetting)
            {
                FitWindow();
                Rebuild();
            }
            WatchProfile();
        }
        long picDeadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(System.Diagnostics.Stopwatch.Frequency * 0.0015);
        for (int n = 0; n < 4 && Vx.LoadNextPictureKey() is { } img; n++)
        {
            _page?.PictureLoaded(img);
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= picDeadline)
                break;
        }
        WatchMatch(delta);
        _page?.Tick(delta);
        _hints.Tick();
    }

    // ------------------------------------------------------------------------------------------------- scene

    /// <summary>The battle scene is drawn exactly as long as this menu is on screen with no match behind it.</summary>
    private void SyncStage()
    {
        bool shown = Menu is { Visible: true, IsOpen: true } && !InMatch && MenuState.Vfs is not null && IsInsideTree() && !Replaced();
        if (shown && _page is not ForgePage)
        {
            _stage ??= MenuStageHost.Show(this, MenuState.Vfs!, _page?.Shot ?? "home");
            return;
        }
        _stage = null;
        if (_page is ForgePage) Preview?.Clear();
        // The Player Forge has a stage of its own, and leads straight back.
        MenuStageHost.Hide(this, shown ? StageEvent.Covered : StageEvent.Away);
    }

    /// <summary>
    /// Whether another screen has taken this one's place. A replaced screen stays in the tree until the frame ends, and
    /// on the way back from a match the menu is shown in that same frame: without this check the outgoing screen
    /// started a scene of its own, only to throw it away.
    /// </summary>
    private bool Replaced()
    {
        for (Node? n = this; n is not null && n != Menu; n = n.GetParent())
            if (n.IsQueuedForDeletion()) return true;
        return false;
    }

    public bool HasScene => _stage is not null;
    /// <summary>The scene behind the page, for pages that direct the player in it. Null in a match.</summary>
    public MenuStage? Stage => IsInstanceValid(_stage) && MenuStageHost.Serves(this) ? _stage : null;

    private HeroPreview? _preview;
    /// <summary>The player in a studio of their own, if a page has asked for it while a match is on.</summary>
    internal HeroPreview? Preview => IsInstanceValid(_preview) && _preview!.IsInsideTree() ? _preview : null;

    /// <summary>The scene is put away during a match: get the studio that takes its place, which this menu then keeps, with
    /// the models in it, until it closes. Null when the scene is there or nothing can be drawn.</summary>
    internal HeroPreview? OpenPreview()
    {
        if (Stage is not null || !InMatch || !HeroPreview.Possible || !IsInsideTree()) return null;
        if (Preview is null) AddChild(_preview = new HeroPreview());
        return _preview;
    }

    /// <summary>What lies between the scene and the page: a gentle shade, or over a match a wash dark enough to read on.</summary>
    private sealed partial class Wash : Control
    {
        private readonly VortexMenu _menu;
        public Wash(VortexMenu menu) { _menu = menu; MouseFilter = MouseFilterEnum.Ignore; }

        public override void _Draw()
        {
            if (InMatch || !_menu.HasScene && MenuState.Vfs is null)
                DrawRect(new Rect2(Vector2.Zero, Size), Vx.A(Vx.Ink, 0.72f));
        }
    }
}

/// <summary>The key hints along the bottom, and the page's own line of status on the right.</summary>
public sealed partial class VxHints : Control
{
    private readonly VortexMenu _menu;
    private IReadOnlyList<(string Key, string Text)> _keys = Array.Empty<(string, string)>();
    private string _status = "";
    private bool _fps;
    private int _version = -1;
    private int _cvarVer = int.MinValue;

    public VxHints(VortexMenu menu) { _menu = menu; MouseFilter = MouseFilterEnum.Ignore; }

    public void Refresh()
    {
        _version = BindHints.Version;
        _keys = BindHints.Shown && _menu.CurrentPage is { } page ? page.Hints() : Array.Empty<(string, string)>();
        if (Vx.OnPad)
        {
            // The same actions by their gamepad buttons; what only a keyboard can do is left out.
            var pad = new List<(string, string)>();
            foreach ((string key, string text) in _keys)
                if ((PadName(key) ?? (key == _menu.CurrentPage?.PadKey(0) ? BindHints.Label("X360_X") : key == _menu.CurrentPage?.PadKey(1) ? BindHints.Label("X360_Y") : null)) is { } name) pad.Add((name, text));
            _keys = pad;
        }
        else if (MenuCommand.InMatch?.Invoke() == true)
        {
            // In a match the shell has Escape, and it leads back there from every page.
            var keys = new List<(string, string)>(_keys);
            for (int i = 0; i < keys.Count; i++)
                if (keys[i] is ("Esc", "Home" or "Quit")) keys[i] = ("Esc", "Back to the match");
            _keys = keys;
        }
        QueueRedraw();
    }

    private static string? PadName(string key) => key switch
    {
        "Enter" => BindHints.Label(GamepadKeys.A), "Esc" => BindHints.Label(GamepadKeys.B),
        "Q" => BindHints.Label(GamepadKeys.LeftShoulder), "E" => BindHints.Label(GamepadKeys.RightShoulder),
        "PgUp" => BindHints.Label(GamepadKeys.LeftTrigger), "PgDn" => BindHints.Label(GamepadKeys.RightTrigger),
        "Up" or "Down" or "Left" or "Right" => key,
        _ => null,
    };

    public void Tick()
    {
        if (_version != BindHints.Version) Refresh();
        string s = _menu.CurrentPage?.Status() ?? "";
        bool fps = VortexArena.Game.Hud.FpsPanel.IsVisibleBySettings;
        if (s == _status && fps == _fps) return;
        (_status, _fps) = (s, fps);
        QueueRedraw();
    }

    public override void _Draw()
    {
        float x = 0f, cy = Size.Y * 0.5f;
        foreach ((string key, string text) in _keys)
        {
            x += VxPaint.KeyCap(this, x, cy, key) + Vx.F(9);
            x += Vx.Text(this, x, cy, Localization.Tr(text), Vx.Face.Semi, 20f, Vx.ChipText) + Vx.F(28);
        }
        // The frame counter has the corner of the window when it is on.
        float free = Size.X - (_fps ? Vx.F(150) : 0f);
        Vx.Text(this, x, cy, _status, Vx.Face.Medium, 20f, Vx.Muted, Mathf.Max(0f, free - x), 1);
    }
}

/// <summary>One page of the menu. It keeps the player's choices in its own fields, so it can be laid out again at any
/// time (<see cref="Build"/>) without losing them.</summary>
public abstract partial class VxPage : Control
{
    public VortexMenu Host { get; set; } = null!;
    public bool Stale { get; set; } = true;
    /// <summary>The camera position in menu/stage.json this page is seen from.</summary>
    public virtual string Shot => "home";
    /// <summary>What the arrow keys start from.</summary>
    public Control? First { get; protected set; }
    /// <summary><see cref="First"/> is marked even before the keyboard is used, so the first key press may act on it.</summary>
    public virtual bool ShowsFirst => false;

    protected VxPage() => MouseFilter = MouseFilterEnum.Ignore;

    public void EnsureBuilt()
    {
        if (!Stale) return;
        Stale = false;
        Rebuild();
    }

    /// <summary>Lay the page out again from its fields.</summary>
    protected void Rebuild()
    {
        foreach (Node n in GetChildren()) { RemoveChild(n); n.QueueFree(); }
        First = null;
        Build();
    }

    protected abstract void Build();
    public virtual void Enter() { }
    public virtual void Leave() { }
    public virtual void Tick(double delta) { }
    /// <summary>A picture asked for with <see cref="Vx.Later"/> is there: draw what shows it again.</summary>
    public virtual void PictureLoaded() { }
    /// <summary>Key-aware overload so map grids redraw only the tile whose picture finished loading.</summary>
    public virtual void PictureLoaded(string image) => PictureLoaded();
    /// <summary>A key nothing on the page used, for the shortcuts in <see cref="Hints"/>. True when it was one.</summary>
    protected virtual bool Shortcut(Key key) => false;

    /// <summary>The page's letter keys on a gamepad: the first one it names in its hints is X, the second is Y.</summary>
    public string? PadKey(int n)
    {
        foreach ((string key, _) in Hints())
            if (key.Length == 1 && char.IsAsciiLetter(key[0]) && key is not ("Q" or "E") && n-- == 0) return key;
        return null;
    }

    public void PressShortcut(string letter) => Shortcut(OS.FindKeycodeFromString(letter));

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (e is InputEventKey { Pressed: true, Echo: false, CtrlPressed: false, AltPressed: false } k && Host is { } h && h.Listening(this) && Shortcut(k.Keycode))
            GetViewport().SetInputAsHandled();
    }
    /// <summary>Escape on this page. True when the page had something of its own to close.</summary>
    public virtual bool Back() => false;
    public virtual IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", "Home") };
    public virtual string Status() => "";
    /// <summary>Controls for the right end of the page bar (a search box).</summary>
    public virtual Control? BarTools() => null;

    protected const float Inset = 24f;
    protected static float SingleTop => VortexMenu.TopBar + Inset;
    protected static float Top => SingleTop + VortexMenu.SubBar;
    protected static float Bottom => VortexMenu.BottomBar + Inset;
    /// <summary>The page's width in design units.</summary>
    protected float Wide => Host.Window.X / Vx.S;
    /// <summary>The page's height, without the match bar when there is one: the page begins below it.</summary>
    protected float High => Host.Window.Y / Vx.S - Host.MatchBarFor(this);

    /// <summary>Where something this wide starts when it stands in the middle of the page.</summary>
    protected float Mid(float w) => Mathf.Max(0f, Mathf.Round((Wide - w) * 0.5f));

    /// <summary>A dark column or area tied to the page's edges, holding whatever is given.</summary>
    protected Control Area(Control inner, float? left, float top, float? right, float bottom, float w = 0f, Color? fill = null)
    {
        var p = new PanelContainer { MouseFilter = MouseFilterEnum.Stop }.At(left, top, right, bottom, w: w);
        p.AddThemeStyleboxOverride("panel", new CutBox { Fill = fill ?? Vx.Pane, Edge = Vx.Light(0.10f), Corner = 12f });
        p.AddChild(inner);
        AddChild(p);
        return p;
    }
}
