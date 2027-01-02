using Godot;
using System;
using System.Collections.Generic;

namespace VortexArena.Game.Menu;

/// <summary>
/// The menu host. Owns the full-rect background and a stack of screens, and is the single point every
/// screen talks to in order to navigate.
///
/// This is the C# successor to QuakeC's <c>MainWindow</c> / <c>Nexposee</c> / <c>ModalController</c>
/// trio (qcsrc/menu/xonotic/mainwindow.qc, item/nexposee.qc, item/modalcontroller.qc). The QC version
/// is a full retained-mode widget toolkit that draws itself every frame; here we lean on Godot's
/// <see cref="Control"/> scene graph instead — each screen is a Control subtree we show/hide.
///
/// Navigation model: a simple screen stack.
///  * <see cref="ShowScreen"/> replaces the whole stack with a single root screen (used for the main menu).
///  * <see cref="Push"/> overlays a new screen on top (e.g. opening Settings or the Quit dialog) and
///    remembers what was underneath.
///  * <see cref="Pop"/> closes the top screen and re-shows the one beneath it (the universal "Back").
///
/// Only the topmost screen is visible & interactive; the rest are hidden but kept alive so their state
/// (selected tab, typed text, …) survives a round-trip.
/// </summary>
public partial class MenuRoot : Control
{
    private Control _background = null!;
    // The in-match backdrop (SKINGFX_BACKGROUND_INGAME): for luma a 1x1 black pixel at 80% alpha, so the match stays
    // visible through it. Null when the skin has none or ALPHA_BACKGROUND_INGAME is 0.
    private Control? _ingameBackground;
    private readonly List<IngameLayer> _ingameLayers = new();
    private float _ingameAlpha = 1f; // the skin's ALPHA_BACKGROUND_INGAME, before menuAlpha
    private Control _screenHost = null!;

    // menu.qc menuAlpha: the whole menu fades in at 5 per second when it opens and out at the same rate when it
    // closes. The opaque main background is not faded with it: menu.qc draws that at menuLogoAlpha instead, which
    // only ever moves in the boot intro (PlayIntro), and it never shows during a fade-out, since the menu can only
    // be closed in a match.
    private const float FadeRate = 5f;
    private float _menuAlpha;
    private bool _closing;
    private Tween? _fade;

    // menu.qc menuLogoAlpha: once per launch it starts at -0.8 and climbs at 2 per second while menuAlpha waits at
    // 0; the background is drawn at bound(0, menuLogoAlpha, 1) and the menu starts its own fade-in when it reaches
    // 2. That is 0.4 s of nothing, the background fading in over 0.5 s, a 0.5 s hold, then the 0.2 s menu fade-in.
    private const float LogoRate = 2f;
    private const float LogoStart = -0.8f;
    private const float LogoEnd = 2f;
    private float _logoAlpha = 1f;
    private Tween? _intro;

    /// <summary>
    /// True while the menu is open for input: shown, and not fading out after <see cref="CloseAnimated"/>.
    /// menu.qc's m_hide gives input back to the game at once and keeps drawing only while menuAlpha falls to 0,
    /// so callers that decide who gets input (and whether the cursor is free) ask this rather than
    /// <see cref="CanvasItem.Visible"/>.
    /// </summary>
    public bool IsOpen => Enabled && Visible && !_closing;

    /// <summary>
    /// False on a dedicated server, which has nobody to show a menu to: the menu then loads no skin, builds no
    /// screen and discards the ones it is given. Set before the menu enters the tree.
    /// </summary>
    public bool Enabled { get; init; } = true;

    // The live screen stack. Each entry pairs the actual screen with its display Host: a root screen
    // (ShowScreen) is its own host and fills the viewport; a pushed sub-dialog (Push) is wrapped in a
    // centered, bordered DialogFrame so it looks like a Xonotic dialog panel. The last entry is on top.
    // ResumeOnClose marks a dialog opened by `menu_cmd directmenu` (QC m_goto(name, true)): closing it while a
    // match is live should DISMISS the whole menu (resume the match), not just pop back to the pause menu —
    // mirroring the QC "hide the menu when this dialog is closed" semantics. See OpenDialog in MenuCommand.
    private readonly List<(Control Host, Control Screen, bool ResumeOnClose, string? RouteName)> _stack = new();

    /// <summary>The screen currently on top of the stack (null before the first ShowScreen).</summary>
    public Control? Current => _stack.Count > 0 ? _stack[^1].Screen : null;
    internal string? CurrentRouteName => _stack.Count > 0 ? _stack[^1].RouteName : null;

    /// <summary>True when there's a screen above the root that <see cref="Pop"/> can close (drives ESC behavior).</summary>
    public bool CanPop => _stack.Count > 1;

    /// <summary>
    /// Raised by the in-game pause menu's "Resume" (the <see cref="Shell"/> hides the menu and recaptures the
    /// mouse). Lets a pushed screen ask the host to dismiss the whole menu rather than just pop one level.
    /// </summary>
    public event Action? ResumeRequested;

    /// <summary>Raised by the in-game pause menu's "Disconnect" (the <see cref="Shell"/> tears the match down).</summary>
    public event Action? DisconnectRequested;

    /// <summary>Fire <see cref="ResumeRequested"/> (a screen can only invoke an event on its declaring type).</summary>
    public void RequestResume() => ResumeRequested?.Invoke();

    /// <summary>Fire <see cref="DisconnectRequested"/>.</summary>
    public void RequestDisconnect() => DisconnectRequested?.Invoke();

    private void OnTextLookChanged() => Callable.From(() => { if (IsInsideTree()) RedrawTree(this); }).CallDeferred();

    private static void RedrawTree(Node node)
    {
        if (node is CanvasItem item) item.QueueRedraw();
        foreach (Node child in node.GetChildren(includeInternal: true)) RedrawTree(child);
    }

    private void SyncSnapping()
    {
        if (IsInsideTree()) GetViewport().GuiSnapControlsToPixels = !IsVisibleInTree() || Current is Vortex.VortexMenu or Vortex.VxPauseMenu or Vortex.VxTeamSelect;
    }

    // Whether keyboard focus lights a widget depends on whether the keyboard is what is moving it (QcLook).
    public override void _Input(InputEvent @event) => QcLook.NoteInput(@event);

    public override void _Ready()
    {
        Name = "MenuRoot";
        if (!Enabled)
        {
            Visible = false;
            return;
        }
        // Xonotic's menu draws its pictures at fractional positions (a dialog row is 21.4 menu px apart) and only
        // snaps text. Godot's per-control snapping rounds every nested control's position in the scaled design
        // space instead, which piles up into whole-pixel offsets against Xonotic's layout, so it is off while the
        // menu is showing (text is snapped by QcDraw as DrawQ_String snaps it).
        VisibilityChanged += SyncSnapping;
        SyncSnapping();
        // Whether a match is live can only have changed while the menu was hidden (starting or leaving a match
        // hides it or rebuilds the stack), so re-pick the backdrop whenever the menu is shown again.
        VisibilityChanged += () => { if (Visible) SyncBackdrop(); };
        // Text, and every colour the r_text* lift is folded into, is drawn once and kept; when DarkPlaces' text
        // look changes (the cvars arriving after the first frame, a window resize), the whole menu redraws.
        VortexArena.Game.Text.DpText.Changed += OnTextLookChanged;
        TreeExiting += () => VortexArena.Game.Text.DpText.Changed -= OnTextLookChanged;
        // Top-left anchors (not full-rect): a Control under a CanvasLayer isn't auto-sized to the viewport, so
        // we drive Position+Size ourselves via FitToViewport. Equal opposite anchors also avoid Godot's
        // "size overridden after _ready" warning that full-rect anchors + an explicit Size would trip.
        SetAnchorsPreset(LayoutPreset.TopLeft);
        // Eat input across the whole rect so clicks never fall through to anything behind the menu.
        MouseFilter = MouseFilterEnum.Stop;

        // Apply the Xonotic skin (luma) theme to the whole front-end. A Godot theme cascades to every
        // descendant Control, so this one assignment restyles all screens + cvar-bound widgets at once to the
        // authentic border-image / Xolonium / blue-white look (see MenuSkin). Built lazily from the asset VFS.
        Theme = MenuSkin.Theme;

        // The skinned mouse cursor (cursor.tga + its hotspot), like the engine's draw_setMousePointer. Global,
        // so it persists across the menu; in a match the mouse is captured/hidden so it doesn't show there.
        ApplySkinCursor();

        // Size to the window now and on every resize, so the full-rect children (background + screens) fill it.
        FitToViewport();
        GetViewport().SizeChanged += FitToViewport;

        // Give every scrollable in the front-end the Xonotic scroll feel. Hooked once, here, rather than at each
        // of the ~30 construction sites: a QC listbox eases toward its scroll target instead of snapping (see
        // SmoothScroll), and that is a property of the menu as a whole rather than of individual dialogs — a
        // list added to a screen later should get it without anyone having to remember to ask.
        GetTree().NodeAdded += OnNodeAdded;

        BuildBackground();

        // A dedicated host node keeps the screen subtrees separate from the background panel,
        // so z-ordering is trivial (host is always drawn above the background). It is NOT full-rect: it is laid
        // out in a fixed-height "design" space and uniformly scaled to the viewport (see LayoutScreenHost), so
        // the whole front-end — fonts, control sizes, paddings and all — scales as one with the resolution
        // instead of staying at a fixed pixel size while the panels shrink. (Top-left anchors; size driven by us.)
        _screenHost = new Control { Name = "ScreenHost" };
        _screenHost.SetAnchorsPreset(LayoutPreset.TopLeft);
        _screenHost.MouseFilter = MouseFilterEnum.Pass;
        _screenHost.PivotOffset = Vector2.Zero;
        AddChild(_screenHost);
        LayoutScreenHost();

        // Boot straight into the main menu, behind menu.qc's one-time intro.
        ShowScreen(Vortex.VortexMenu.CreateMain());
        if (!Visible)
            return;
        // A scripted capture (--screenshot) shoots after a fixed ~90 frames, about the length of the intro, so it
        // would catch the menu half faded in; those runs start with the menu already up.
        // The Vortex menu has a title screen with an entrance of its own.
        if (Current is Vortex.VortexMenu || Array.IndexOf(OS.GetCmdlineArgs(), "--screenshot") >= 0)
            SetMenuAlpha(1f);
        else
            PlayIntro();
    }

    /// <summary>
    /// menu.qc's first-frame intro (<c>menuNotTheFirstFrame == 0</c>): the background fades in on menuLogoAlpha,
    /// then the menu fades in on menuAlpha. It runs once per launch: coming back from a match leaves menuLogoAlpha
    /// at 2, so later openings only do the menuAlpha fade. Input waits for the menu to appear, so nothing invisible
    /// can be clicked.
    /// </summary>
    private void PlayIntro()
    {
        SetMenuAlpha(0f);
        SetLogoAlpha(0f);
        SetInputEnabled(false);
        _intro = CreateTween();
        _intro.TweenInterval(-LogoStart / LogoRate);
        _intro.TweenProperty(this, nameof(LogoFade), 1f, 1f / LogoRate).From(0f);
        _intro.TweenInterval((LogoEnd - 1f) / LogoRate);
        _intro.TweenCallback(Callable.From(() =>
        {
            _intro = null;
            FadeIn();
        }));
    }

    /// <summary>Cut the intro short (the menu was hidden for a match): the background is at full strength from now on.</summary>
    private void EndIntro()
    {
        if (_intro is null)
            return;
        _intro.Kill();
        _intro = null;
        SetLogoAlpha(1f);
    }

    /// <summary>Request initial dialog focus once the intro allows keyboard input.</summary>
    internal void FocusOnOpen(Control target)
    {
        void TryFocus()
        {
            // The dialog may have been replaced or the console opened during the intro.
            if (IsInstanceValid(target) && target.IsVisibleInTree() && Current?.IsAncestorOf(target) == true
                && target.GetFocusModeWithOverride() != FocusModeEnum.None && GetViewport().GuiGetFocusOwner() is null)
                target.GrabFocus();
        }

        if (_intro is { } intro)
            intro.Finished += TryFocus;
        else
            Callable.From(TryFocus).CallDeferred();
    }

    private void SetLogoAlpha(float a)
    {
        _logoAlpha = a;
        if (_background is not null)
            _background.Modulate = new Color(1f, 1f, 1f, a);
    }

    public override void _Notification(int what)
    {
        // A notification, not the VisibilityChanged signal: Godot sends it before the signal, so the Shell's
        // handler for the signal already sees IsOpen settled.
        if (what != NotificationVisibilityChanged || _screenHost is null)
            return;
        if (Visible)
        {
            // Shown again, possibly in the middle of a fade-out: the topmost screen is always the one on show.
            if (_stack.Count > 0)
                _stack[^1].Host.Visible = true;
            if (_intro is null) // the intro brings the menu in itself
                FadeIn();
        }
        else
        {
            // Hidden outright (or at the end of a fade-out): the next opening fades in from nothing.
            EndIntro();
            _fade?.Kill();
            _fade = null;
            _closing = false;
            SetInputEnabled(true);
            SetMenuAlpha(0f);
        }
    }

    /// <summary>
    /// Close the menu the way menu.qc m_hide does: input goes back to the game now, and the menu keeps drawing
    /// while it fades out at 5 per second, then hides. Opening a screen, or showing the menu, during the fade
    /// cancels it.
    /// </summary>
    public void CloseAnimated()
    {
        if (!Visible || _closing)
            return;
        _closing = true;
        if (GetViewport()?.GuiGetFocusOwner() is { } focused && IsAncestorOf(focused))
            focused.ReleaseFocus();
        SetInputEnabled(false);
        StartFade(0f, () =>
        {
            _closing = false;
            Visible = false;
        });
    }

    private void FadeIn()
    {
        _closing = false;
        SetInputEnabled(true);
        StartFade(1f, null);
    }

    private void StartFade(float target, Action? done)
    {
        _fade?.Kill();
        _fade = null;
        float seconds = Mathf.Abs(target - _menuAlpha) / FadeRate;
        if (seconds <= 0f || !IsInsideTree())
        {
            SetMenuAlpha(target);
            done?.Invoke();
            return;
        }
        _fade = CreateTween();
        _fade.TweenProperty(this, nameof(MenuFade), target, seconds).From(_menuAlpha);
        if (done is not null)
            _fade.TweenCallback(Callable.From(done));
    }

    // Properties for the tweens: compiled ahead of time for a browser, the generic Callable.From<float> cannot be called
    // back by the engine ("function signature mismatch").
    private float MenuFade { get => _menuAlpha; set => SetMenuAlpha(value); }
    private float LogoFade { get => _logoAlpha; set => SetLogoAlpha(value); }

    private void SetMenuAlpha(float a)
    {
        _menuAlpha = a;
        if (_screenHost is not null)
            _screenHost.Modulate = new Color(1f, 1f, 1f, a);
        if (_ingameBackground is not null)
            _ingameBackground.Modulate = new Color(1f, 1f, 1f, _ingameAlpha * a);
    }

    /// <summary>While the menu fades out the game has the input: no clicks, focus or key handling reach it.</summary>
    private void SetInputEnabled(bool enabled)
    {
        MouseFilter = enabled ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        if (_screenHost is null)
            return;
        _screenHost.MouseBehaviorRecursive = enabled ? MouseBehaviorRecursiveEnum.Inherited : MouseBehaviorRecursiveEnum.Disabled;
        _screenHost.FocusBehaviorRecursive = enabled ? FocusBehaviorRecursiveEnum.Inherited : FocusBehaviorRecursiveEnum.Disabled;
        // The screens' own _Input/_UnhandledInput handlers (Esc, Tab, ...) stop with processing; drawing does not.
        _screenHost.ProcessMode = enabled ? ProcessModeEnum.Inherit : ProcessModeEnum.Disabled;
    }

    /// <summary>
    /// Attach <see cref="SmoothScroll"/> to any scrollable Godot control that lands under this menu. The type
    /// test comes first so the signal — which fires for every node the game ever adds, including a map's tens
    /// of thousands — costs one type check for everything that isn't a list.
    /// </summary>
    private void OnNodeAdded(Node node)
    {
        if (!Visible)
            return;
        // Text-drawing controls anywhere under the menu draw DarkPlaces font-map glyphs, which have to land on
        // whole window pixels (MenuTextSnap). Cheap type test first; the ancestor walk only for those.
        if (node is Label or BaseButton or LineEdit or RichTextLabel or ItemList or Tree or TabBar or TextEdit or MenuListBox or PickerGrid)
        {
            // (The Vortex menu draws real vector fonts in window pixels and has nothing to snap.)
            for (Node? p = node.GetParent(); p is not null and not Vortex.VortexMenu and not Vortex.VxPauseMenu; p = p.GetParent())
                if (ReferenceEquals(p, this)) { MenuTextSnap.Apply(node); break; }
        }
        if (node is not (ItemList or Tree or ScrollContainer))
            return;
        for (Node? p = node.GetParent(); p is not null; p = p.GetParent())
        {
            if (!ReferenceEquals(p, this))
                continue;
            // Deferred: we are inside the tree's own node-added dispatch, and the control is still setting its
            // own children up.
            var control = (Control)node;
            Callable.From(() => { if (IsInstanceValid(control)) SmoothScroll.Attach(control); }).CallDeferred();
            return;
        }
    }

    public override void _ExitTree()
    {
        if (!Enabled)
            return;
        if (GetTree() is { } tree)
            tree.NodeAdded -= OnNodeAdded;

        // Release the skinned custom mouse cursor installed in _Ready/Restart BEFORE the RenderingServer is
        // torn down. The DisplayServer holds the cursor image's texture independently of the scene tree, so it
        // outlives every node we free; left set, its texture RID is released only after RenderingServer::finish(),
        // which the engine reports on quit as "N RIDs of type Texture were leaked at exit" /
        // "~ImageTexture: RenderingServer::get_singleton() is null" (godotengine/godot#98806). Resetting to the
        // default cursor here — _ExitTree fires during SceneTree teardown on EVERY quit path, server still alive —
        // frees it cleanly, whether the game is closed from the window button, the menu, or a direct CLI launch.
        Input.SetCustomMouseCursor(null, Input.CursorShape.Arrow);
    }

    /// <summary>
    /// QC <c>menu_restart</c> — rebuild the front-end so a skin or language change takes effect: discard the
    /// cached skin theme (<see cref="MenuSkin.Reload"/>), re-apply the freshly-built <see cref="Theme"/> (which
    /// cascades the new skin colours to every widget), refresh the skinned cursor + backdrop, and re-show the
    /// main menu (a fresh build re-translates every label through <see cref="Localization"/>). Mirrors
    /// <c>m_init_delayed</c> re-running on a restart; the QC "Set language"/"Set skin" buttons then re-open the
    /// User settings via the trailing <c>menu_cmd languageselect</c>/<c>skinselect</c>.
    /// </summary>
    /// <summary>
    /// Install the skinned pointer, falling back to the OS arrow when the skin has no usable cursor image.
    /// SetCustomMouseCursor with a zero-sized texture installs an INVISIBLE cursor rather than failing, so a
    /// missing or broken cursor.tga otherwise leaves the menu with no visible pointer at all.
    /// </summary>
    private static void ApplySkinCursor()
    {
        if (MenuSkin.Cursor is { } cursor && cursor.GetWidth() > 0 && cursor.GetHeight() > 0)
            Input.SetCustomMouseCursor(cursor, Input.CursorShape.Arrow, MenuSkin.CursorHotspot);
        else
            Input.SetCustomMouseCursor(null, Input.CursorShape.Arrow);
    }

    public void Restart()
    {
        if (!Enabled)
            return;
        MenuSkin.Reload();
        Vortex.Vx.Reset();
        Theme = MenuSkin.Theme; // re-built lazily from the (possibly new) skin; cascades to all descendants

        ApplySkinCursor();

        // Rebuild the backdrop (the skin's background.tga may have changed) and re-show the main menu, which
        // reconstructs every screen label through the (possibly new) active language catalog.
        _background?.QueueFree();
        _ingameBackground?.QueueFree();
        _ingameBackground = null;
        BuildBackground();
        // Keep the backdrops behind the screen host (BuildBackground appends them as the last children).
        if (_ingameBackground is not null)
            MoveChild(_ingameBackground, 0);
        if (_background is not null)
            MoveChild(_background, 0);

        ShowScreen(Vortex.VortexMenu.CreateMain());
    }

    /// <summary>Match the menu's rect to the current viewport size (called on ready + every window resize).</summary>
    private void FitToViewport()
    {
        // The SizeChanged signal can fire during teardown (window mode flip on quit) after we've left the tree;
        // guard so the handler never touches a gone viewport.
        if (!IsInsideTree())
            return;
        Viewport? vp = GetViewport();
        if (vp is null)
            return;
        Position = Vector2.Zero;
        Size = vp.GetVisibleRect().Size;
        LayoutScreenHost();
        LayoutIngameLayers();
    }

    /// <summary>
    /// The menu's "design height" in px. Every menu screen is laid out as if the viewport were this tall and then
    /// uniformly scaled to the real viewport (<see cref="LayoutScreenHost"/>). The skin's widget metrics — font
    /// sizes, control min-heights, paddings — are tuned for this height (~1080p), so laying out at it and scaling
    /// keeps the front-end proportioned identically at every resolution (the Xonotic menu scales as one whole).
    /// </summary>
    private const float DesignHeight = 1080f;

    /// <summary>
    /// Lay the screen host out in a fixed <see cref="DesignHeight"/>-tall design space and uniformly scale it to
    /// fill the current viewport. Without this, the dialog panels (whose size tracks the viewport) shrink at lower
    /// resolutions while their child widgets keep a fixed pixel size, so controls overflow and get clipped — the
    /// "settings dialog is unusable at small resolutions" bug. Scaling the whole host fixes every screen at once.
    /// </summary>
    private void LayoutScreenHost()
    {
        if (_screenHost is null)
            return;
        Vector2 vp = Size;
        if (vp.X <= 0f || vp.Y <= 0f)
            return;
        float k = vp.Y / DesignHeight;
        if (k <= 0f)
            k = 1f;
        // Design space is as wide as the viewport's aspect demands (so pillarboxing is computed in design coords)
        // and exactly DesignHeight tall; scaling by k = vp.Y/DesignHeight maps it back to fill the real viewport.
        // The width is DarkPlaces' vid_conwidth in design units, which vid_conwidthauto rounds DOWN (1066 at 1280x720,
        // not 1066.67): the menu is drawn 1280/1066 wide per unit but 720/600 high, and matching that keeps the
        // right-hand side of a dialog from drifting a fraction of a pixel against Xonotic's.
        float conWidth = MathF.Max(1f, MathF.Floor(MenuMetrics.ConHeight * vp.X / vp.Y));
        float designWidth = conWidth * MenuMetrics.DesignUnit;
        _screenHost.Position = Vector2.Zero;
        _screenHost.Scale = new Vector2(vp.X / designWidth, k);
        _screenHost.Size = new Vector2(designWidth, DesignHeight);
    }

    private void BuildBackground()
    {
        BuildMainBackground();
        SetLogoAlpha(_logoAlpha); // a skin change mid-intro keeps the intro's current strength
        BuildIngameBackground();
        SyncBackdrop();
    }

    /// <summary>
    /// menu.qc m_draw, in a match: <c>drawBackground(SKINGFX_BACKGROUND_INGAME, menuAlpha * SKINALPHA_BACKGROUND_INGAME,
    /// SKINALIGN_BACKGROUND_INGAME, false)</c>, with no fill under it, so the match shows through. Skipped entirely
    /// when the skin's ALPHA_BACKGROUND_INGAME is 0 (m_draw's <c>else if (SKINALPHA_BACKGROUND_INGAME)</c>).
    /// </summary>
    private void BuildIngameBackground()
    {
        _ingameLayers.Clear();
        _ingameAlpha = Mathf.Clamp(MenuSkin.SkinNumber("ALPHA_BACKGROUND_INGAME", 0.7f), 0f, 1f);
        if (_ingameAlpha <= 0f)
            return;
        var container = new Control
        {
            Name = "IngameBackground",
            MouseFilter = MouseFilterEnum.Ignore,
            Modulate = new Color(1f, 1f, 1f, _ingameAlpha * _menuAlpha),
            Visible = false,
        };
        container.SetAnchorsPreset(LayoutPreset.FullRect);

        // drawBackground walks SKINALIGN_BACKGROUND_INGAME (luma: "c5h5"): a letter sets the scale mode for the
        // pictures after it, and every digit draws the next layer (background_ingame, then _l2, _l3, ...) at that
        // numpad position. With force1 false (the in-game call) every layer is drawn at the same alpha, which the
        // container's Modulate gives each child separately, as DarkPlaces blends each picture separately.
        string align = MenuSkin.SkinString("ALIGN_BACKGROUND_INGAME", "5");
        char scale = 'c';
        int layer = 0;
        foreach (char c in align)
        {
            if (c is 'c' or 'l' or 'h' or 'w' or 's')
            {
                scale = c;
                continue;
            }
            // Upstream picks random() for any other character (per frame); nothing ships one, so centre it.
            float ax = c switch { '1' or '4' or '7' => 0f, '3' or '6' or '9' => 1f, _ => 0.5f };
            float ay = c switch { '7' or '8' or '9' => 0f, '1' or '2' or '3' => 1f, _ => 0.5f };
            Texture2D? tex = layer == 0 ? MenuSkin.IngameBackground : MenuSkin.SkinImage($"background_ingame_l{layer + 1}");
            if (tex is not null && tex.GetWidth() > 0 && tex.GetHeight() > 0)
            {
                var rect = new TextureRect
                {
                    Name = layer == 0 ? "Layer1" : $"Layer{layer + 1}",
                    Texture = tex,
                    StretchMode = TextureRect.StretchModeEnum.Scale,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    // Luma's first layer is a single pixel: filtering it would fade its edges into transparency.
                    TextureFilter = tex.GetWidth() <= 2 && tex.GetHeight() <= 2 ? TextureFilterEnum.Nearest : TextureFilterEnum.ParentNode,
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                container.AddChild(rect);
                _ingameLayers.Add(new IngameLayer(rect, scale, new Vector2(ax, ay), layer));
            }
            layer++;
        }

        _ingameBackground = container;
        AddChild(container);
        LayoutIngameLayers();
    }

    /// <summary>
    /// menu.qc draw_Picture_Aligned for each in-game backdrop layer: size the picture to the window by its scale
    /// mode (c crop/cover, l letterbox/fit, w fit width, h fit height, s stretch), then place it at
    /// align * (window - picture), so 5 centres it and 7 pins it to the top-left corner.
    /// </summary>
    private void LayoutIngameLayers()
    {
        Vector2 screen = Size;
        if (screen.X <= 0f || screen.Y <= 0f)
            return;
        foreach (var l in _ingameLayers)
        {
            Vector2 pic = l.Rect.Texture.GetSize();
            bool widthIsLarger = pic.X * screen.Y >= pic.Y * screen.X;
            var fitWidth = new Vector2(screen.X, screen.X * pic.Y / pic.X);
            var fitHeight = new Vector2(screen.Y * pic.X / pic.Y, screen.Y);
            Vector2 size = l.Scale switch
            {
                'l' => widthIsLarger ? fitWidth : fitHeight,
                'w' => fitWidth,
                'h' => fitHeight,
                's' => screen,
                _ => widthIsLarger ? fitHeight : fitWidth,
            };
            l.Rect.Position = l.Align * (screen - size);
            l.Rect.Size = size;
        }
    }

    /// <summary>One picture of the in-game backdrop: its scale mode letter, numpad alignment and layer index.</summary>
    private readonly record struct IngameLayer(TextureRect Rect, char Scale, Vector2 Align, int Layer);

    /// <summary>
    /// Pick the backdrop the way menu.qc m_draw and drawBackground do:
    /// <list type="bullet">
    /// <item>No match running: the opaque skin background (background.tga over SKINCOLOR_BACKGROUND).</item>
    /// <item>In a match, with the main-menu nexposee or one of its dialogs on screen: only the translucent in-game
    /// backdrop, over the live match.</item>
    /// <item>In a match, with a standalone dialog (Game menu, Team select, Welcome, the HUD and sandbox dialogs, ...)
    /// as the root: nothing at all. drawBackground returns early when <c>mainNexposee.ModalController_state == 0</c>
    /// while connected, which is the case once m_goto has made such a dialog the root.</item>
    /// </list>
    /// </summary>
    private void SyncBackdrop()
    {
        if (_background is null)
            return;
        bool inMatch = MenuCommand.InMatch?.Invoke() == true;
        // The Vortex menu brings its own background, the battle scene, which this picture would cover.
        bool vortex = _stack.Exists(e => e.Screen is Vortex.VortexMenu);
        _background.Visible = !inMatch && !vortex;
        if (_ingameBackground is not null)
            _ingameBackground.Visible = inMatch && !vortex && NexposeeShown();
        // The skin's later layers (luma's background_ingame_l2 is the logo) are what the main menu draws as its own
        // brand logo while the fan is on screen; drawing both would stack two logos. With the fan hidden (a dialog
        // opened over it, or a nexposee dialog opened on its own from the Game menu) the backdrop draws them.
        bool fanDrawsLogo = MainMenuShown();
        foreach (var l in _ingameLayers)
            l.Rect.Visible = l.Layer == 0 || !fanDrawsLogo;
    }

    private bool MainMenuShown()
    {
        foreach (var entry in _stack)
            if (entry.Screen is MainMenu && entry.Host.Visible)
                return true;
        return false;
    }

    private bool NexposeeShown()
    {
        foreach (var entry in _stack)
            if (entry.Screen is INexposeeDialog)
                return true;
        return false;
    }

    private void BuildMainBackground()
    {
        // The Xonotic menu backdrop: the luma skin's space/earth photo (gfx/menu/luma/background.tga), scaled to
        // cover the viewport and centred (the skin's ALIGN_BACKGROUND "c5h5": crop, centred). The full QC menu
        // also crossfades rotating map screenshots in front of this (nexposee.qc) — an animation polish item —
        // but the skinned space backdrop itself is the signature look, and it's real here.
        Texture2D? space = MenuSkin.Background;
        if (space != null)
        {
            var bg = new TextureRect
            {
                Name = "Background",
                Texture = space,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                // Without IgnoreSize the rect is never smaller than the 2560x2048 picture, and "covered" then
                // showed a zoomed-in corner of it (stars) instead of the whole photo cropped to the window.
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                MouseFilter = MouseFilterEnum.Stop,
                // drawBackground draws it untinted.
            };
            bg.SetAnchorsPreset(LayoutPreset.FullRect);
            _background = bg;
            AddChild(_background);
            return;
        }

        // Fallback (no content repo / headless): a skinned vertical gradient in the same palette.
        var gradient = new Gradient();
        gradient.SetColor(0, new Color(0.10f, 0.12f, 0.16f)); // top
        gradient.SetColor(1, new Color(0.04f, 0.05f, 0.07f)); // bottom

        var texture = new GradientTexture2D
        {
            Gradient = gradient,
            Fill = GradientTexture2D.FillEnum.Linear,
            FillFrom = new Vector2(0.5f, 0f),
            FillTo = new Vector2(0.5f, 1f),
            Width = 16,
            Height = 256,
        };

        var rect = new TextureRect
        {
            Name = "Background",
            Texture = texture,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = MouseFilterEnum.Stop,
        };
        rect.SetAnchorsPreset(LayoutPreset.FullRect);
        _background = rect;
        AddChild(_background);
    }

    // -------------------------------------------------------------------------------------------------
    //  Screen-stack navigation
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Replace the entire stack with a single root screen. Frees any screens currently in the stack.
    /// Use this for top-level entry (the main menu); use <see cref="Push"/> to layer dialogs on top.
    /// </summary>
    public void ShowScreen(Control screen) => ReplaceScreen(screen, framed: false);

    internal void ShowResumeOnClose(Control screen, string routeName) =>
        ReplaceScreen(screen, framed: true, resumeOnClose: true, routeName: routeName);

    private void ReplaceScreen(Control screen, bool framed, bool resumeOnClose = false, string? routeName = null)
    {
        for (int i = _stack.Count - 1; i >= 0; i--)
        {
            _stack[i].Host.Hide();
            _stack[i].Host.QueueFree();
        }
        _stack.Clear();

        AddScreen(screen, framed, resumeOnClose, routeName);
    }

    /// <summary>
    /// Overlay <paramref name="screen"/> on top of the current one, framed as a Xonotic dialog panel. The
    /// screen underneath is hidden (but kept) so <see cref="Pop"/> can restore it. The new screen is given a
    /// reference back to this host (via <see cref="MenuScreen"/>) when it implements it, so it can navigate on.
    /// </summary>
    public void Push(Control screen, string? routeName = null) => AddScreen(screen, framed: true, routeName: routeName);

    /// <summary>
    /// Push <paramref name="screen"/> framed (like <see cref="Push"/>), but mark it so that closing it while a
    /// match is live resumes the match (fires <see cref="ResumeRequested"/>) rather than popping back to the
    /// pause menu. This is the C# successor to QC <c>m_goto(name, true)</c> — the <c>menu_cmd directmenu</c>
    /// "hide the menu when this dialog is closed" behavior (dialog_gamemenu's Servers/Profile/Input buttons).
    /// </summary>
    public void PushResumeOnClose(Control screen, string? routeName = null) =>
        AddScreen(screen, framed: true, resumeOnClose: true, routeName: routeName);

    /// <summary>
    /// Add a screen to the stack. A root screen (<paramref name="framed"/> false) fills the viewport; a
    /// pushed sub-dialog is wrapped in a centered, bordered <see cref="PanelContainer"/> (the skin's border.tga
    /// dialog frame, via the menu theme) so every dialog gets the authentic translucent-blue Xonotic panel.
    /// </summary>
    private void AddScreen(Control screen, bool framed, bool resumeOnClose = false, string? routeName = null)
    {
        if (!Enabled)
        {
            screen.QueueFree();
            return;
        }
        if (_stack.Count > 0)
        {
            if (GetViewport().GuiGetFocusOwner() is { } focused && _stack[^1].Host.IsAncestorOf(focused))
                focused.ReleaseFocus();

            // ModalController state 2: under a QC dialog the screen it was opened from stays drawn, faded to
            // SKINALPHA_BEHIND (MainWindow.fadedAlpha); anything else replaces the screen beneath it.
            if (framed && screen is IQcDialog)
                _stack[^1].Host.Modulate = new Color(1f, 1f, 1f, MenuSkin.SkinNumber("ALPHA_BEHIND", 0.5f));
            else
                _stack[^1].Host.Visible = false;
        }

        if (screen is IMenuScreen ms)
            ms.Menu = this;

        Control host;
        // A dialog that draws its own modal frame (its own dim backdrop + centered panel, e.g. the quit
        // confirm) opts out of the outer frame so it isn't double-framed into a tiny panel-in-a-panel.
        // (The in-game menu is a root screen, framed all the same: Xonotic draws it as a dialog over the match.)
        if ((framed || screen is PauseMenu) && screen is IQcDialog qcDialog)
        {
            // A dialog that knows its QC size gets Xonotic's own frame for it, centred at that size.
            host = new QcDialogFrame(screen, qcDialog, Pop);
        }
        else if (framed && screen is not ISelfFramedDialog)
        {
            // A centered panel inset from the viewport edges; the PanelContainer lays the screen out to fill
            // its content area, so the screen's own layout reflows inside the frame with no per-dialog changes.
            var frame = new PanelContainer { Name = "DialogFrame", MouseFilter = MouseFilterEnum.Stop };
            frame.AnchorLeft = 0.045f;
            frame.AnchorTop = 0.05f;
            frame.AnchorRight = 0.955f;
            frame.AnchorBottom = 0.95f;
            frame.OffsetLeft = frame.OffsetTop = frame.OffsetRight = frame.OffsetBottom = 0;
            frame.AddChild(screen);
            host = frame;
        }
        else
        {
            screen.SetAnchorsPreset(LayoutPreset.FullRect);
            host = screen;
        }

        _stack.Add((host, screen, resumeOnClose, routeName));
        _screenHost.AddChild(host);
        host.Visible = true;
        SyncBackdrop();
        SyncSnapping();
        // A screen opened while the menu fades out (Esc pressed again at once) takes the menu back.
        if (_closing)
            FadeIn();
    }

    /// <summary>
    /// Close the top screen and re-show the one beneath it. No-op (keeps the last screen) if only the
    /// root remains, so the menu can never be left empty. This is the universal "Back" / "Cancel".
    /// </summary>
    public void Pop()
    {
        if (_stack.Count <= 1)
        {
            // At the root: if it's the nexposee with an open dialog, "Back" collapses it to the fan (the
            // top-level dialogs live inside the nexposee, not on the stack, so there's nothing to pop).
            if (Current is MainMenu nexposee)
                nexposee.CloseActivePanel();
            else if (Current is IPauseMenu || (_stack.Count == 1 && _stack[0].ResumeOnClose))
                RequestResume(); // the Game menu's close button closes the menu, back to the match
            return; // never pop the root screen away
        }

        bool resumeOnClose = _stack[^1].ResumeOnClose;
        Control top = _stack[^1].Host;
        _stack.RemoveAt(_stack.Count - 1);
        top.QueueFree();

        // A directmenu dialog closing in a match hides the whole menu, and m_goto(name, true) had already hidden
        // what it was opened from (the Game menu), so that stays hidden while the menu fades out rather than
        // flashing back for the fade. Showing the menu again re-shows the top screen (_Notification).
        bool closesMenu = resumeOnClose && MenuCommand.InMatch?.Invoke() == true;
        if (_stack.Count > 0)
        {
            _stack[^1].Host.Visible = !closesMenu;
            _stack[^1].Host.Modulate = Colors.White;
        }
        SyncBackdrop();
        SyncSnapping();

        // QC m_goto(name, true): a directmenu-opened dialog hides the whole menu on close, dropping the player
        // back into the live match. The Shell's ResumeRequested handler no-ops when no match is running, so this
        // is safe at the main menu (it just leaves the previous screen showing).
        if (resumeOnClose)
            ResumeRequested?.Invoke();
    }
}

/// <summary>
/// Implemented by every screen so it can reach back to its host for navigation. Screens get their
/// <see cref="Menu"/> assigned by <see cref="MenuRoot.Push"/> right before they enter the tree.
/// (Mirrors how QC dialogs hold a reference to <c>main</c>.)
/// </summary>
public interface IMenuScreen
{
    MenuRoot? Menu { get; set; }
}

/// <summary>
/// Marker for a screen that draws its OWN modal frame — a dim backdrop plus a small centered panel sized to
/// its content (the confirm-style dialogs). Such a screen is shown full-rect, bypassing <see cref="MenuRoot"/>'s
/// standard large bordered dialog frame, so a small prompt isn't stranded inside a big empty panel.
/// </summary>
public interface ISelfFramedDialog { }

/// <summary>
/// Marker for a screen that lives inside the main-menu nexposee in Xonotic: the nexposee itself, its six tiles
/// (Singleplayer, Multiplayer, Media, Settings, Credits, Quit) and the tabs of those that <c>menu_cmd</c> opens on
/// their own (Servers, Profile, the Settings tabs, Guide). Opening one of them in a match activates the nexposee, so
/// menu.qc draws the in-game backdrop over the match; a standalone dialog without one of these under it draws none
/// (<see cref="MenuRoot"/>.SyncBackdrop).
/// </summary>
public interface INexposeeDialog { }
