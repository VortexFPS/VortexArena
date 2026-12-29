using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Hud;

/// <summary>
/// The CSQC on-screen HUD root — the C# successor to QuakeC's <c>HUD_Main</c> / <c>HUD_Draw</c>
/// (Base/.../qcsrc/client/hud/hud.qc), which each frame walked the registered <c>hud_panels</c> and called
/// every panel's draw. Here a <see cref="CanvasLayer"/> hosts one child <see cref="HudPanel"/> per panel; Godot
/// composites them over the 3D view, so this manager creates the panels (now via reflection discovery —
/// <see cref="HudRegistry"/>), hands them the local <see cref="Player"/>, resolves each panel's cvar-driven
/// layout/skin each frame (<see cref="HudPanel.LoadConfig"/>), and pokes the dynamic ones to redraw.
///
/// Discovery replaces the old hand-maintained <c>new XxxPanel()</c> list: a panel exists by being a
/// <see cref="HudPanel"/> subclass, so new panels drop in without editing this file. Strongly-typed handles the
/// net/match layer feeds (<see cref="Scoreboard"/>, <see cref="CenterPrint"/>, …) are resolved from the
/// discovered set via <see cref="Get{T}"/>.
///
/// Layout/look come from the <c>hud_panel_&lt;id&gt;_*</c> cvars (luma defaults baked in <see cref="HudLayoutDefaults"/>)
/// resolved per-frame, NOT a hardcoded anchor table — so a console <c>set</c> or the menu HUD dialogs move/skin
/// panels live.
///
/// Port extras kept: <see cref="PingPanel"/>/<see cref="PositionPanel"/> (self-managing their own visibility — exempt
/// from the gating loop), <see cref="MinigameRenderer"/>/<see cref="MinigameMenu"/> (click-capturing, added
/// directly, not panels), the Pong key-drive, and the <c>FrameProfiler</c> scope.
/// </summary>
public partial class Hud : CanvasLayer
{
    /// <summary>The local player whose state the HUD reflects (QC <c>spectatee</c> / the view player).</summary>
    public Player? Player { get; private set; }

    // Strongly-typed handles the net/match layer commonly feeds data into (resolved from the registry).
    public HealthArmorPanel HealthArmor { get; private set; } = null!;
    public AmmoPanel Ammo { get; private set; } = null!;
    public WeaponsPanel Weapons { get; private set; } = null!;
    public PowerupsPanel Powerups { get; private set; } = null!;
    public ScoreboardPanel Scoreboard { get; private set; } = null!;
    public CenterPrintPanel CenterPrint { get; private set; } = null!;
    public ChatPanel Chat { get; private set; } = null!;
    public NotifyPanel Notify { get; private set; } = null!;
    public CrosshairPanel Crosshair { get; private set; } = null!;
    public DamageIndicatorPanel DamageIndicator { get; private set; } = null!;
    public KilledByPanel KilledBy { get; private set; } = null!;
    public TimerPanel Timer { get; private set; } = null!;
    public InfoMessagesPanel InfoMessages { get; private set; } = null!;
    public VehicleHud Vehicle { get; private set; } = null!;
    public RaceTimerPanel RaceTimer { get; private set; } = null!;
    public CheckpointsPanel Checkpoints { get; private set; } = null!;
    public VotePanel Vote { get; private set; } = null!;
    public ModIconsPanel ModIcons { get; private set; } = null!;
    public ItemsTimePanel ItemsTime { get; private set; } = null!;
    public PhysicsPanel Physics { get; private set; } = null!;
    public MapVotePanel MapVote { get; private set; } = null!;
    public PingPanel Ping { get; private set; } = null!;
    public PositionPanel Position { get; private set; } = null!;

    /// <summary>The active-minigame board overlay (CSQC minigame board draw + click-to-move). Not a HudPanel.</summary>
    public MinigameRenderer Minigame { get; private set; } = null!;

    /// <summary>The in-game minigame menu (CSQC HUD_MinigameMenu_*). Not a HudPanel.</summary>
    public MinigameMenu MinigameMenu { get; private set; } = null!;

    /// <summary>The HUD configure-mode editor overlay (CSQC <c>hud_config.qc</c>). Active while
    /// <c>_hud_configure 1</c>; drives panel drag/resize/keyboard editing + the grid/highlight draw. Not a
    /// HudPanel (it reads input via <see cref="HudConfigEditor.HandleInput"/>, routed from the net layer).</summary>
    public HudConfigEditor ConfigEditor { get; private set; } = null!;

    /// <summary>Read-only view of the live panels (for the configure-mode editor, which hit-tests + drag/resizes
    /// them via their <c>hud_panel_&lt;id&gt;_*</c> cvars). Mirrors QC's <c>hud_panels</c> registry walk.</summary>
    public IReadOnlyList<HudPanel> Panels => _panels;

    /// <summary>Scoreboard cross-fade (0 = not shown … 1 = fully up). The net/match layer drives it; non-WITH_SB
    /// panels fade their alpha by <c>1 − ScoreboardFade</c> (QC <c>panel_fade_alpha</c>), without losing Visible.</summary>
    public float ScoreboardFade { get; set; }

    /// <summary>Screen-space bounds of the active scoreboard (QC <c>scoreboard_left/top/right/bottom</c>), fed
    /// by the net/match layer so <see cref="NotifyPanel"/> can dim to 0.5 alpha when overlapping it.</summary>
    public Rect2 ScoreboardRect { get; set; }

    /// <summary>The scoreboard leaves room around itself: only the panels it stands on fade, so health, ammo and
    /// the crosshair stay in view. Off for the classic look, which clears the whole HUD as Xonotic does.</summary>
    public bool ScoreboardLeavesRoom { get; set; }

    /// <summary>Global HUD fade (QC <c>hud_fade_alpha</c>; 1 = opaque). Settable by the host if it wants the HUD
    /// to dim under a menu; defaults to fully on.</summary>
    public float HudFadeAlpha { get; set; } = 1f;

    /// <summary>QC <c>intermission</c> — true at the end-of-match screen. Fed by the host; gates off new damage
    /// shakes (QC <c>Hud_Dynamic_Frame</c> only triggers a shake when <c>!intermission</c>). Defaults false
    /// (normal play), so the effect works without any host wire-up.</summary>
    public bool Intermission { get; set; }

    /// <summary>QC <c>spectatee_status == -1</c>: the local view is a free-fly observer (not playing, not
    /// following anyone). Fed by the host each frame; gates the physics/strafehud "even observing" show-modes
    /// (their <c>hud_panel_&lt;id&gt;</c> 1/3 hide while observing, 2/4 keep showing). Defaults false (normal play).</summary>
    public bool Observing { get; set; }

    /// <summary>The damage-keyed whole-HUD shake (QC <c>Hud_Dynamic_Frame</c> shake block + <c>Hud_Shake_Update</c>).
    /// Driven each frame in <see cref="_Process"/> from the local player's health + the HUD clock.</summary>
    private readonly HudDynamicShake _dynamicShake = new();

    /// <summary>The viewmodel's current <c>calc_followmodel_ofs</c> result (QC <c>cl_followmodel_ofs</c>,
    /// view-space fwd/right/up), fed each frame by the host from the live <c>ViewModel.LastFollowOffset</c>. Drives
    /// the <c>hud_dynamic_follow</c> half of <c>Hud_Dynamic_Frame</c> — the HUD shift/scale with the weapon bob.
    /// Zero (the default) leaves the HUD un-swayed, so the effect is inert until both fed and the cvar is on.</summary>
    public System.Numerics.Vector3 FollowModelOffset { get; set; }

    /// <summary>The HUD clock (QC <c>time</c>) the shake decays against. The full HUD has no slaved sim clock
    /// here, so — as <see cref="HealthArmorPanel"/> does for its timed effects — we accumulate real frame delta.</summary>
    private double _shakeClock;

    private readonly List<HudPanel> _panels = new();
    private readonly List<PanelEntry> _panelEntries = new();
    private readonly List<HudPanel> _cachedPanels = new();
    private readonly record struct PanelEntry(
        HudPanel Panel,
        bool SelfManaged,
        bool StartHidden,
        bool CanBeOff,
        bool IsMain,
        bool WithScoreboard,
        bool DrawsWithOwnAlpha,
        bool IsDynamic,
        bool RedrawEveryFrame);
    private SubViewport? _hudCacheVp;
    private HudCacheBlit? _hudCacheBlit;
    private bool _hudCacheActive;
    private ulong _lastHudCacheHash;
    private Vector2I _lastHudCacheSize;
    private int _hudCacheFrames;
    private int _hudCacheRenders;
    private static readonly bool s_hudCacheDiag = System.Environment.GetEnvironmentVariable("VORTEX_GPU_PASSES") == "1";

    // Panels that use special blend modes (Add or hint_screen_texture), redraw every frame, or draw nothing
    // live directly on the Hud CanvasLayer; pure blend_mix panels live inside _hudCacheVp and composite with PremultAlpha.
    private static bool ShouldBypassHudCache(HudPanel panel)
        => panel is CrosshairPanel or DamageIndicatorPanel or KilledByPanel or RadarPanel or VehicleHud or ShownamesPanel;

    private sealed partial class HudCacheBlit : Control
    {
        public Texture2D? Texture;
        public readonly List<Rect2> Regions = new();
        public bool FullScreen;

        public override void _Draw()
        {
            if (Texture is null) return;
            Vector2 sz = Size;
            if (sz.X <= 0f || sz.Y <= 0f) return;
            if (FullScreen)
            {
                DrawTextureRect(Texture, new Rect2(Vector2.Zero, sz), false);
                return;
            }
            for (int i = 0; i < Regions.Count; i++)
            {
                Rect2 r = Regions[i];
                if (r.Size.X > 0f && r.Size.Y > 0f)
                    DrawTextureRectRegion(Texture, r, r);
            }
        }
    }

    // Panels that drive their OWN Visible + redraw in their own _Process (port extras) — the manager only
    // refreshes their cvar layout, it never sets their Visible (else it would fight them frame-to-frame).
    // (FpsPanel used to be here too. It moved to EngineOverlay — DP draws showfps from the engine screen pass,
    // so it must survive outside a match; see HudRegistry.EngineGlobal.)
    private static readonly HashSet<Type> SelfManaged = new() { typeof(PingPanel), typeof(PositionPanel), typeof(ClockPanel) };

    // Panels conditionally shown by the net/match layer or by a gameplay event (kept hidden until shown), and
    // the newly-discovered Radar (no data wiring yet). Matches the old manager's `{ Visible = false }` set.
    // NOTE: "physics" is NOT here — it is a cvar-gated always-evaluated panel (QC HUD_Physics), so the per-frame
    // loop below owns its Visible via ResolveVisible (hud_panel_physics show-mode), not the net layer.
    private static readonly HashSet<string> StartHiddenIds = new()
    {
        "racetimer", "checkpoints", "vote", "modicons", "itemstime", "mapvote",
        "vehicle", "ping", "position", "clock", "radar",
    };

    private string _skin = "luma";

    /// <summary>Last frame's <c>_hud_configure</c> state — detects the configure-mode entry/exit edge so the
    /// panels get one full re-resolve + repaint and the event-gated panels restore their hidden state on exit.</summary>
    private bool _configuringPrev;

    /// <summary>The full-screen HUD dock background (QC HUD_Main dock-draw block). Added first so it composites
    /// behind every panel; self-blanks unless <c>hud_dock</c> is enabled. Driven each frame from the HUD fade.</summary>
    public HudDock Dock { get; private set; } = null!;

    /// <summary>Full-screen damage/underwater blur and powerup screen-edge vignette overlay (Layer 1, below HUD).</summary>
    public VortexArena.Game.Client.PostProcessOverlay? PostProcess { get; private set; }

    /// <summary>The screen edges when hurt (Layer 2, below the HUD). Fed by <c>NetGame</c>.</summary>
    public VortexArena.Game.Client.DamageEdgeOverlay? DamageEdge { get; private set; }

    public override void _Ready()
    {
        // Build the dirty-driven transparent SubViewport cache for pure blend_mix HUD panels ONLY when enabled
        // (r_hud_cache 1) or auto-enabled on software rasterizers. On hardware GPUs live combat updates health/
        // armor/weapons frequently enough that a second full-res SubViewport pass + PremultAlpha blit regresses
        // both average FPS (-27% at 320p, -2.3x at 1440p) and 1% lows; direct CanvasLayer drawing is much faster.
        string hcRaw = global::VortexArena.Game.Menu.MenuState.Cvars.GetString("r_hud_cache");
        float hcVal = string.IsNullOrWhiteSpace(hcRaw) ? -1f : global::VortexArena.Game.Menu.MenuState.Cvars.GetFloat("r_hud_cache");
        if (hcVal >= 0f)
        {
            _hudCacheActive = hcVal != 0f;
        }
        else
        {
            string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
            _hudCacheActive = adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
                           || adapter.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
                           || adapter.Contains("softpipe", StringComparison.OrdinalIgnoreCase);
        }
        if (_hudCacheActive)
        {
            Vector2 initSize = GetViewport().GetVisibleRect().Size;
            _lastHudCacheSize = new Vector2I(Math.Max(1, (int)initSize.X), Math.Max(1, (int)initSize.Y));
            _hudCacheVp = new SubViewport
            {
                Name = "HudCacheViewport",
                TransparentBg = true,
                Disable3D = true,
                PositionalShadowAtlasSize = 0,
                GuiDisableInput = true,
                AudioListenerEnable2D = false,
                AudioListenerEnable3D = false,
                PhysicsObjectPicking = false,
                Size = _lastHudCacheSize,
                RenderTargetClearMode = SubViewport.ClearMode.Always,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            };
            AddChild(_hudCacheVp);

            _hudCacheBlit = new HudCacheBlit
            {
                Name = "HudCacheBlit",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Texture = _hudCacheVp.GetTexture(),
                Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha },
            };
            _hudCacheBlit.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            AddChild(_hudCacheBlit);
        }

        // The HUD dock background draws behind every panel (QC draws it before the panel walk). Add it FIRST so
        // it's the lowest-z child; it self-blanks while hud_dock is off (the default).
        Dock = new HudDock { Name = "Dock", CacheViewport = _hudCacheVp };
        if (_hudCacheVp is not null) _hudCacheVp.AddChild(Dock);
        else AddChild(Dock);

        // Discover + create every panel (QC registered them at load). Reflection runs once (HudRegistry).
        foreach (Type t in HudRegistry.PanelTypes)
            Add(HudRegistry.Create(t));

        // Resolve the strongly-typed handles the net/match layer feeds.
        HealthArmor  = Get<HealthArmorPanel>();
        Ammo         = Get<AmmoPanel>();
        Weapons      = Get<WeaponsPanel>();
        Powerups     = Get<PowerupsPanel>();
        Scoreboard   = Get<ScoreboardPanel>();
        CenterPrint  = Get<CenterPrintPanel>();
        ulong centerPrintId = CenterPrint.GetInstanceId();
        Menu.MenuState.Interp?.RegisterCommand("localprint", args =>
        {
            if (args.Count < 2 || string.IsNullOrEmpty(args[1]))
                VortexArena.Common.Diagnostics.Log.Help("Usage: cl_cmd localprint \"<message>\"");
            else if (GodotObject.InstanceFromId(centerPrintId) is CenterPrintPanel panel && panel.IsInsideTree())
                panel.Add(args[1]);
        }, "show a center-screen message on this client");
        Chat            = Get<ChatPanel>();
        Notify          = Get<NotifyPanel>();
        Crosshair       = Get<CrosshairPanel>();
        DamageIndicator = Get<DamageIndicatorPanel>();
        KilledBy        = Get<KilledByPanel>();
        Timer           = Get<TimerPanel>();
        InfoMessages = Get<InfoMessagesPanel>();
        Vehicle      = Get<VehicleHud>();
        Vehicle.CrosshairColors = Crosshair;
        RaceTimer    = Get<RaceTimerPanel>();
        Checkpoints  = Get<CheckpointsPanel>();
        Vote         = Get<VotePanel>();
        ModIcons     = Get<ModIconsPanel>();
        ItemsTime    = Get<ItemsTimePanel>();
        Physics      = Get<PhysicsPanel>();
        MapVote      = Get<MapVotePanel>();
        Ping         = Get<PingPanel>();
        Position     = Get<PositionPanel>();

        // Apply initial visibility (the conditionally-shown panels start hidden; net layer shows them).
        foreach (HudPanel p in _panels)
            if (StartHiddenIds.Contains(p.PanelId))
                p.Visible = false;

        // The minigame board overlay + menu aren't HudPanels (they capture clicks/keys) — add them directly
        // at ZIndex = 2 so overlays always draw cleanly over gameplay panels (Z=0 icons, Z=1 deferred text).
        Minigame = new MinigameRenderer { Name = "Minigame", ZIndex = 2 };
        AddChild(Minigame);
        MinigameMenu = new MinigameMenu { Name = "MinigameMenu", ZIndex = 2 };
        AddChild(MinigameMenu);

        SyncSkin();

        // The HUD configure-mode editor overlay (QC hud_config.qc). Added last so it draws over every panel
        // (QC HUD_Configure_PostDraw runs after the panel draws). Input is routed in from NetGame._UnhandledInput.
        ConfigEditor = new HudConfigEditor(this) { ZIndex = 2 };
        AddChild(ConfigEditor);

        // Fullscreen underwater blur (hud_postprocessing_maxbluralpha) and powerup edge
        // vignette (hud_powerup). Own CanvasLayer at Layer = 1 sits above the 3D view and below the HUD (Layer 4);
        // zero GPU/shader cost while disabled or idle.
        PostProcess = new VortexArena.Game.Client.PostProcessOverlay
        {
            Name = "PostProcessOverlay",
            PlayerProvider = () => Player,
            TimeProvider = () => VortexArena.Common.Services.Api.Services is not null
                ? VortexArena.Common.Services.Api.Clock.Time
                : (float)_shakeClock,
            SuppressProvider = () => Observing || Intermission,
        };
        AddChild(PostProcess);
        DamageEdge = new VortexArena.Game.Client.DamageEdgeOverlay { Name = "DamageEdgeOverlay" };
        AddChild(DamageEdge);

        ApplyPlayer();

        GetViewport().SizeChanged += OnViewportResized;
    }

    /// <summary>Point the HUD at the local player actor. Pass <c>null</c> to blank the HUD (pre-spawn/observing).</summary>
    public void SetPlayer(Player? player)
    {
        // A view change (respawn / spectatee switch) jumps health discontinuously; QC suppressed the shake for the
        // next frame in that case (HUD_Reset / main.qc:750 set hud_dynamic_shake_factor = -1). Mirror that so the
        // jump from 0/old-health to the new player's health doesn't trigger a spurious whole-HUD shake.
        if (!ReferenceEquals(player, Player))
            _dynamicShake.RequestReset();
        Player = player;
        ApplyPlayer();
    }

    /// <summary>Sink for Pong's paddle drive command (wired by the net layer). Bits = PONG_KEY bitset.</summary>
    public System.Action<int>? PongMoveSink { get; set; }

    private int _pongKeys;
    private int _pongKeysOld = -1;

    // ---- the redraw cap (hud_redraw_maxfps) ----
    private long _redrawInterval;        // Stopwatch ticks between redraws of one panel; 0 = every frame
    private int _redrawIntervalCvarVer = int.MinValue;
    private double _cachedDisplayRefreshHz;
    private bool _redrawIntervalKnown;

    /// <summary>
    /// The least time between two redraws of one panel, in <c>Stopwatch</c> ticks; 0 for no cap.
    /// <c>hud_redraw_maxfps</c>: 0 (the default) follows the display - its refresh rate, and 240 when the
    /// display reports none; a positive number is that many redraws a second; a negative number is no cap,
    /// which is what the HUD did before. Cached across frames and refreshed only when cvars change or the
    /// viewport resizes, avoiding a 1 Hz synchronous X11/XRandR roundtrip during gameplay.
    /// </summary>
    private long RedrawIntervalTicks(long now)
    {
        // [T65] Under video capture every panel redraws every frame: a wall-clock cap would decide per render
        // which frames show a panel's new state.
        if (VortexArena.Common.Presentation.PresentationDeterminism.Active)
            return _redrawInterval = 0;
        _ = now;
        var cvars = global::VortexArena.Game.Menu.MenuState.Cvars;
        int ver = cvars.ChangeVersion;
        if (_redrawIntervalKnown && ver != 0 && ver == _redrawIntervalCvarVer)
            return _redrawInterval;
        _redrawIntervalKnown = true;
        _redrawIntervalCvarVer = ver;
        float want = string.IsNullOrWhiteSpace(cvars.GetString("hud_redraw_maxfps")) ? 0f : cvars.GetFloat("hud_redraw_maxfps");
        double hz;
        if (want < 0f)
            return _redrawInterval = 0;
        if (want > 0f)
            hz = want;
        else
        {
            if (!(_cachedDisplayRefreshHz > 1.0))
            {
                double raw = DisplayServer.ScreenGetRefreshRate();
                _cachedDisplayRefreshHz = !(raw > 1.0) ? 240.0 : (raw < 60.0 ? 60.0 : raw);
            }
            hz = _cachedDisplayRefreshHz;
        }
        // A hair under the period, so a game running AT the cap redraws every frame instead of every other one.
        return _redrawInterval = (long)(System.Diagnostics.Stopwatch.Frequency / hz * 0.9); // capture-audit: the redraw cap, off under capture (every panel redraws every frame)
    }

    private int _hmCvarVer = int.MinValue;
    private bool _cvHudConfigure;
    private float _cvFollow;
    private float _cvFollowScale = DefFollowScale;
    private System.Numerics.Vector3 _cvFollowScaleXyz = System.Numerics.Vector3.One;
    private Vector2 _cachedViewport;
    private Vector2 _lastOffset;
    private Vector2 _lastScale = Vector2.One;

    // Presentation messages age on the recording clock, not the UI/input clock.
    internal float ReplayMessageScale { get; set; } = 1f;

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        using var _hudScope = VortexArena.Game.Client.FrameProfiler.Scope("hud.mgr");

        int hmCvarVer = global::VortexArena.Game.Menu.MenuState.Cvars.ChangeVersion;
        if (hmCvarVer == 0 || hmCvarVer != _hmCvarVer)
        {
            _hmCvarVer = hmCvarVer;
            _cvHudConfigure = global::VortexArena.Game.Menu.MenuState.Cvars.GetFloat("_hud_configure") != 0f;
            _cvFollow = CvarOr("hud_dynamic_follow", DefFollow);
            _cvFollowScale = CvarOr("hud_dynamic_follow_scale", DefFollowScale);
            _cvFollowScaleXyz = CvarVec3("hud_dynamic_follow_scale_xyz", System.Numerics.Vector3.One);
            SyncSkin();
        }
        if (_cachedViewport.X <= 0f || _cachedViewport.Y <= 0f)
            _cachedViewport = GetViewport().GetVisibleRect().Size;
        Vector2 vp = _cachedViewport;
        float fade = Mathf.Clamp(HudFadeAlpha, 0f, 1f);
        float sbFade = Mathf.Clamp(ScoreboardFade, 0f, 1f);

        if (Notify is not null)
        {
            Notify.ScoreboardFade = sbFade;
            Notify.ScoreboardRect = ScoreboardRect;
            Notify.SetIntermission(Intermission);
        }

        // Resolve the local player's colormap shirt/pants + team colors once per frame (QC HUD_Panel_GetColor's
        // "shirt"/"pants"/"team" literals + hud_panel_bg_color_team). In teamplay, free-fly observers reset to
        // neutral (null), while players and spectators following a player inherit that player's team color.
        Color? localTeamColor = null;
        if (Player is { } cp)
        {
            int cm = cp.ClientColors;
            (float r, float g, float b) sh = VortexArena.Engine.Simulation.CsqcModelAppearance.ColormapPaletteColor(
                (cm >> 4) & 0x0F, isPants: false, (float)_shakeClock);
            (float r, float g, float b) pa = VortexArena.Engine.Simulation.CsqcModelAppearance.ColormapPaletteColor(
                cm & 0x0F, isPants: true, (float)_shakeClock);
            HudPanel.LocalShirtColor = new Color(sh.r, sh.g, sh.b);
            HudPanel.LocalPantsColor = new Color(pa.r, pa.g, pa.b);
            int hudTeam = VortexArena.Common.Gameplay.Scoring.GameScores.Teamplay && !Observing
                ? (int)(cp.Spectatee?.Team ?? cp.Team)
                : Teams.None;
            localTeamColor = HudDock.TryTeamRgb(hudTeam, out Color tc) ? tc : (Color?)null;
            HudPanel.LocalTeamColor = localTeamColor;
        }
        else
        {
            HudPanel.LocalShirtColor = HudPanel.LocalPantsColor = HudPanel.LocalTeamColor = null;
        }

        // Drive the HUD dock background (QC HUD_Main dock block): it draws at hud_dock_alpha * hud_fade_alpha,
        // tinted by the local team color when hud_dock_color_team + teamplay. Self-blanks while hud_dock is off.
        if (Dock is not null)
        {
            Dock.HudFadeAlpha = fade;
            Dock.TeamColor = localTeamColor;
            Dock.TickFrame(delta);
        }

        // Damage-keyed whole-HUD shake (QC Hud_Dynamic_Frame): nudge the HUD root by the per-frame shake offset.
        // QC added hud_dynamic_shake_realofs to hud_shift_current, which every panel's draw applied to its origin;
        // here the equivalent is shifting the whole CanvasLayer via its Offset (one move, all panels follow).
        // Read STAT(HEALTH) off the local player (HealthArmorPanel reads the same RES_HEALTH); with no player
        // (pre-spawn/observing) pass 0 — RequestReset() on (re)spawn masks the resulting health jump.
        _shakeClock += delta;
        // Publish the shared HUD clock (QC `time`) so every panel's NumColor blink/pulse (and any other
        // wall-clock HUD animation) advances in lockstep with the shake clock.
        HudPanel.HudClock = (float)_shakeClock;
        float health = Player is { } pl ? pl.GetResource(ResourceType.Health) : 0f;
        System.Numerics.Vector2 shake = _dynamicShake.Update(
            health, (float)_shakeClock, new System.Numerics.Vector2(vp.X, vp.Y), Intermission);

        // hud_dynamic_follow (QC Hud_Dynamic_Frame follow block, hud.qc:595-617): sway/scale the whole HUD with
        // the viewmodel's followmodel offset. hud_shift_current/hud_scale_current map to the CanvasLayer's
        // Offset/Scale (one move/scale, all panels follow). Combined with the shake offset above.
        ComputeDynamicFollow(vp, out Vector2 followShift, out Vector2 followScale);

        Vector2 targetOffset = new Vector2(shake.X, shake.Y) + followShift;
        if (_lastOffset != targetOffset)
        {
            _lastOffset = targetOffset;
            Offset = targetOffset;
        }
        if (_lastScale != followScale)
        {
            _lastScale = followScale;
            Scale = followScale;
        }

        // hud_panel_<id> show gate (QC HUD_Panel_CheckFlags + each panel's top-of-draw enable test): resolve the
        // live gametype/observer/configure context once, then let each user-toggleable panel decide whether its
        // cvar permits drawing. The manager OWNS Visible for the always-on panels — so `set hud_panel_<id> 0` or
        // the physics/strafehud Race/CTS show-modes hide/show them live — while net/event-gated panels
        // (StartHiddenIds) keep their data-driven Visible but are still force-hidden when their cvar disables them.
        string gametype = VortexArena.Common.Gameplay.Scoring.GameScores.Gametype;
        var showCtx = new HudShowContext(
            RaceOrCts: gametype is "rc" or "cts",
            Observing: Observing,
            Configuring: _cvHudConfigure);

        // HUD configure-mode entry/exit edge (QC HUD_Configure_Frame pokes every panel's update_time on entry):
        // re-resolve + repaint every panel so the editor-mode bg/alpha overrides (HudPanel.Resolve) apply the
        // frame the mode flips — and on exit, drop the net/event-gated MAIN panels back to hidden (the net
        // layer re-shows them when their data next demands it). Editor-gated only; no normal-draw behavior.
        if (showCtx.Configuring != _configuringPrev)
        {
            for (int i = 0; i < _panelEntries.Count; i++)
            {
                PanelEntry pe = _panelEntries[i];
                pe.Panel.InvalidateConfig();
                pe.Panel.QueueRedraw();
                if (!showCtx.Configuring && pe.StartHidden && pe.IsMain)
                    pe.Panel.Visible = false;
            }
            _configuringPrev = showCtx.Configuring;
        }

        // (perf 2026-08-03, R1) Drive every panel's per-frame clock/state from THIS loop instead of letting
        // each panel own a Godot `_Process` callback. ~25 HUD panels each cost a native->managed crossing per
        // frame for what is usually `_localClock += delta`; the manager is already walking the same list, so
        // the work is free here and the callbacks are switched off in HudPanel._Ready. Panels opt in by
        // overriding HudPanel.DriveFrame. Runs BEFORE the visibility/redraw gating below so a panel whose
        // animation drives its own NeedsRedraw sees this frame's clock — and, unlike the old per-node
        // callback, it keeps ticking on the same schedule whether or not the panel ends up visible.
        Chat.MapVoteActive = MapVote.Visible;

        for (int i = 0; i < _panelEntries.Count; i++)
        {
            HudPanel panel = _panelEntries[i].Panel;
            panel.DriveFrame(panel is NotifyPanel or ChatPanel or CenterPrintPanel ? delta * ReplayMessageScale : delta);
        }

        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: the redraw cap, off under capture (every panel redraws every frame)
        long redrawInterval = RedrawIntervalTicks(nowTicks);

        for (int i = 0; i < _panelEntries.Count; i++)
        {
            PanelEntry pe = _panelEntries[i];
            HudPanel p = pe.Panel;

            // Port extras own their visibility/redraw — just keep their cvar layout fresh (full-viewport).
            if (pe.SelfManaged)
            {
                p.LoadConfig(vp, 1f, 1f);
                continue;
            }

            // Apply the cvar show gate to user-toggleable panels (PANEL_CONFIG_CANBEOFF).
            bool vis = p.Visible;
            if (pe.CanBeOff)
            {
                if (!p.ResolveVisible(showCtx))
                {
                    if (vis) p.Visible = false; // cvar / show-mode says off → hide, regardless of data
                    continue;
                }
                // cvar permits showing: assert Visible for the always-on panels; net/event-gated panels keep the
                // net layer's data-driven Visible (it runs this frame in the parent's _Process, before this child's).
                if (!pe.StartHidden && !vis)
                {
                    p.Visible = true;
                    vis = true;
                }
                // HUD configure mode shows EVERY editable panel (Base draws all registered MAIN panels with
                // forced backgrounds while _hud_configure) — assert per frame because the net layer re-hides
                // its event panels (no vote/race running) each frame in the parent's _Process.
                else if (showCtx.Configuring && !vis && pe.StartHidden && pe.IsMain)
                {
                    p.Visible = true;
                    vis = true;
                }
            }

            if (!vis) continue;

            // Non-scoreboard panels fade out as the scoreboard fades in (QC panel_fade_alpha).
            // The compact board repeats the match clock, but not the separate round countdown.
            bool duplicateClock = ScoreboardLeavesRoom && p == Timer && !Timer.HasRoundClock;
            bool keep = pe.WithScoreboard || ScoreboardLeavesRoom && !p.PanelRect.Intersects(ScoreboardRect);
            float panelFade = keep && !duplicateClock ? 1f : 1f - sbFade;

            // (R8) While the scoreboard is fully up a non-WithScoreboard panel renders at ~0 alpha. Each panel's
            // NeedsRedraw carries the fade alpha, so it has already drawn its final near-transparent frame on the
            // way down; stop re-resolving (LoadConfig) and re-recording it entirely until the scoreboard begins
            // closing (panelFade rises). Crosshair-style panels draw with their OWN alpha (crosshair_alpha), not
            // panelFade, so they must keep updating — never skip those.
            if (panelFade <= 0.004f && !pe.DrawsWithOwnAlpha && !duplicateClock)
                continue;

            p.LoadConfig(vp, fade, panelFade);

            // HUD configure mode: repaint every frame so the forced-frame pre-pass (HudPanel._Draw) tracks the
            // live drag/resize/alpha edits regardless of each panel's own NeedsRedraw throttle (editor-only
            // path; the throttle resumes the frame the editor exits).
            if (showCtx.Configuring)
            {
                p.QueueRedraw();
                continue;
            }

            // Re-record the canvas item only when the panel's displayed content actually changed (3.2-3).
            if (!pe.IsDynamic)
                continue;
            if (redrawInterval > 0 && !pe.RedrawEveryFrame && nowTicks - p.RedrawQueuedAt < redrawInterval)
                continue;
            if (p.NeedsRedraw())
            {
                p.RedrawQueuedAt = nowTicks;
                p.QueueRedraw();
            }
        }

        // Tick the configure-mode editor (QC HUD_Configure_Frame + HUD_Panel_Mouse + the PostDraw scheduling).
        // Runs after the panel loop so it sees this frame's resolved layout; it self-gates on _hud_configure.
        ConfigEditor.Update(vp, fade, showCtx.Configuring);

        UpdateHudCache(vp, showCtx.Configuring);

        DrivePongKeys();
    }

    private void UpdateHudCache(Vector2 vp, bool configuring)
    {
        if (!_hudCacheActive || _hudCacheVp is null || _hudCacheBlit is null)
            return;

        int w = Math.Max(1, (int)MathF.Ceiling(vp.X));
        int h = Math.Max(1, (int)MathF.Ceiling(vp.Y));
        var vpSize = new Vector2I(w, h);
        bool resized = vpSize != _lastHudCacheSize;
        if (resized)
        {
            _lastHudCacheSize = vpSize;
            _hudCacheVp.Size = vpSize;
        }

        // Hash every cached panel's visibility, bounds, alphas, and the global panel-redraw version.
        ulong hash = 14695981039346656037UL;
        static ulong Mix(ulong a, ulong b) => (a ^ b) * 1099511628211UL;
        static ulong F(float f) => (ulong)(uint)BitConverter.SingleToInt32Bits(f);
        hash = Mix(hash, HudPanel.HudDirtyVersion);
        hash = Mix(hash, ((ulong)(uint)w << 32) | (uint)h);
        bool dockVis = Dock is { Visible: true };
        hash = Mix(hash, dockVis ? 1UL : 0UL);
        hash = Mix(hash, configuring ? 1UL : 0UL);

        for (int i = 0; i < _cachedPanels.Count; i++)
        {
            HudPanel p = _cachedPanels[i];
            if (!p.Visible) continue;
            bool hasContent = configuring || p.HasVisibleContent;
            if (!hasContent) continue;
            Rect2 r = p.PanelRect;
            hash = Mix(hash, (ulong)(uint)i);
            hash = Mix(hash, F(r.Position.X) | (F(r.Position.Y) << 32));
            hash = Mix(hash, F(r.Size.X) | (F(r.Size.Y) << 32));
            hash = Mix(hash, F(p.LastBgAlpha) | (F(p.LastFgAlpha) << 32));
        }

        if (s_hudCacheDiag)
        {
            _hudCacheFrames++;
            if (_hudCacheFrames is 50 or 120 or 240)
                GD.Print($"[HudCache f={_hudCacheFrames}] renders={_hudCacheRenders}/{_hudCacheFrames} regions={_hudCacheBlit.Regions.Count} full={_hudCacheBlit.FullScreen} lastDirty={HudPanel.LastDirtyPanelName ?? "none"}");
        }

        if (!resized && !configuring && hash == _lastHudCacheHash)
            return;

        _hudCacheRenders++;
        _lastHudCacheHash = hash;
        _hudCacheVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;

        // Rebuild tight, guaranteed non-overlapping blit rectangles so transparent center pixels are never
        // alpha-blended AND overlapping semi-transparent panel edges are never double-blended.
        _hudCacheBlit.FullScreen = dockVis || configuring;
        _hudCacheBlit.Regions.Clear();
        if (!_hudCacheBlit.FullScreen)
        {
            var vpRect = new Rect2(Vector2.Zero, new Vector2(w, h));
            var regs = _hudCacheBlit.Regions;
            for (int i = 0; i < _cachedPanels.Count; i++)
            {
                HudPanel p = _cachedPanels[i];
                if (!p.Visible || !p.HasVisibleContent) continue;
                Rect2 r = p.PanelRect;
                if (r.Size.X <= 0f || r.Size.Y <= 0f) continue;
                // Pad by 8px to cover panel borders, drop shadows, and slight text overhang.
                r = r.Grow(8f).Intersection(vpRect);
                if (r.Size.X > 0f && r.Size.Y > 0f)
                    regs.Add(r);
            }
            // Merge any overlapping rects into their union so PremultAlpha never blends any pixel twice.
            bool merged = true;
            while (merged && regs.Count > 1)
            {
                merged = false;
                for (int i = 0; i < regs.Count && !merged; i++)
                {
                    for (int j = i + 1; j < regs.Count; j++)
                    {
                        if (regs[i].Intersects(regs[j], includeBorders: true))
                        {
                            regs[i] = regs[i].Merge(regs[j]);
                            regs.RemoveAt(j);
                            merged = true;
                            break;
                        }
                    }
                }
            }
        }
        bool anyBlit = _hudCacheBlit.FullScreen || _hudCacheBlit.Regions.Count > 0;
        if (_hudCacheBlit.Visible != anyBlit)
            _hudCacheBlit.Visible = anyBlit;
        if (anyBlit)
            _hudCacheBlit.QueueRedraw();
    }

    // -------------------------------------------------------------------------------------------------
    //  Internals
    // -------------------------------------------------------------------------------------------------

    // hud_dynamic_follow cvar defaults (Base _hud_common.cfg:282-284).
    private const float DefFollow = 0f;
    private const float DefFollowScale = 0.01f;

    /// <summary>
    /// QC <c>Hud_Dynamic_Frame</c> follow block (hud.qc:595-617): turn the viewmodel's <c>cl_followmodel_ofs</c>
    /// (view-space fwd/right/up, here <see cref="FollowModelOffset"/>) into the HUD's <c>hud_shift_current</c>
    /// (pixel offset) + <c>hud_scale_current</c>. Returns identity (no shift, unit scale) when
    /// <c>hud_dynamic_follow</c> is off (the Base default) so the effect is inert until enabled.
    /// </summary>
    private void ComputeDynamicFollow(Vector2 viewport, out Vector2 shift, out Vector2 scale)
    {
        shift = Vector2.Zero;
        scale = Vector2.One;

        if (_cvFollow == 0f)
            return;

        float followScale = _cvFollowScale;
        System.Numerics.Vector3 scaleXyz = _cvFollowScaleXyz;

        // QC: ofs = -cl_followmodel_ofs * scale; then per-axis remap by scale_xyz (z→x, x→y, y→z).
        System.Numerics.Vector3 src = FollowModelOffset;
        float ox = -src.X * followScale * scaleXyz.Z;
        float oy = -src.Y * followScale * scaleXyz.X;
        float oz = -src.Z * followScale * scaleXyz.Y;

        // QC: snap tiny values to 0, then bound each axis to ±0.1.
        if (MathF.Abs(ox) < 0.001f) ox = 0f;
        if (MathF.Abs(oy) < 0.001f) oy = 0f;
        if (MathF.Abs(oz) < 0.001f) oz = 0f;
        ox = Mathf.Clamp(ox, -0.1f, 0.1f);
        oy = Mathf.Clamp(oy, -0.1f, 0.1f);
        oz = Mathf.Clamp(oz, -0.1f, 0.1f);

        // QC: hud_shift_current.x = ofs.y * conwidth; .y = ofs.z * conheight; .z = ofs.x (the scale term).
        float shiftZ = ox;
        shift = new Vector2(oy * viewport.X, oz * viewport.Y);
        // QC: hud_scale_current.x = hud_scale_current.y = 1 + hud_shift_current.z.
        float s = 1f + shiftZ;
        scale = new Vector2(s, s);
    }

    private static float CvarOr(string name, float def)
    {
        string raw = global::VortexArena.Game.Menu.MenuState.Cvars.GetString(name);
        return string.IsNullOrWhiteSpace(raw) ? def : global::VortexArena.Game.Menu.MenuState.Cvars.GetFloat(name);
    }

    private static System.Numerics.Vector3 CvarVec3(string name, System.Numerics.Vector3 def)
    {
        string raw = global::VortexArena.Game.Menu.MenuState.Cvars.GetString(name);
        if (string.IsNullOrWhiteSpace(raw)) return def;
        string[] p = raw.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 3) return def;
        if (!float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y) ||
            !float.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
            return def;
        return new System.Numerics.Vector3(x, y, z);
    }

    /// <summary>Apply the <c>hud_skin</c> cvar live: on change, point the skin folder at it + clear the texture
    /// cache so panels reload art, and re-resolve every panel's config.</summary>
    private void SyncSkin()
    {
        string skin = global::VortexArena.Game.Menu.MenuState.Cvars.GetString("hud_skin");
        if (string.IsNullOrWhiteSpace(skin)) skin = "luma";
        if (skin == _skin) return;
        _skin = skin;
        HudSkin.SkinName = skin;
        TextureCache.Clear();
        foreach (HudPanel p in _panels) p.InvalidateConfig();
    }

    private void OnViewportResized()
    {
        _cachedViewport = Vector2.Zero;
        _cachedDisplayRefreshHz = 0.0;
        _redrawIntervalKnown = false;
        foreach (HudPanel p in _panels) p.InvalidateConfig();
    }

    private T Get<T>() where T : HudPanel
    {
        foreach (HudPanel p in _panels)
            if (p is T match) return match;
        return null!;
    }

    /// <summary>Public accessor for a discovered panel by type (the net/match layer feeds the newer panels —
    /// Score/Pickup/Chat/StrafeHud/QuickMenu/PressedKeys/MinigameHelp — that have no dedicated typed handle).
    /// Returns null if no such panel was discovered.</summary>
    private readonly System.Collections.Generic.Dictionary<System.Type, HudPanel> _panelByType = new();

    public T? GetPanel<T>() where T : HudPanel
    {
        if (_panelByType.TryGetValue(typeof(T), out HudPanel? cached))
            return (T)cached;
        return null;
    }

    /// <summary>Force a panel visible/hidden regardless of the StartHidden default (net/match layer gate). The
    /// per-frame loop preserves whatever Visible state callers set (it never seizes Visible for normal panels).</summary>
    public void SetPanelVisible<T>(bool visible) where T : HudPanel
    {
        T? p = GetPanel<T>();
        if (p is not null) p.Visible = visible;
    }

    private void Add(HudPanel panel)
    {
        // (MouseFilter.Ignore is asserted by HudPanel._EnterTree — it is a property of being a panel, not of
        // being added by this manager. See the comment there.)
        if (_hudCacheVp is not null && !ShouldBypassHudCache(panel))
        {
            panel.CacheViewport = _hudCacheVp;
            _hudCacheVp.AddChild(panel);
            _cachedPanels.Add(panel);
        }
        else
        {
            AddChild(panel);
            if (panel is ScoreboardPanel or VotePanel or MapVotePanel or QuickMenuPanel or MinigameHelpPanel)
            {
                panel.ZIndex = 2;
            }
            else if (panel is not (CrosshairPanel or RadarPanel or VehicleHud or ShownamesPanel))
            {
                panel.EnableDeferredTextLayer();
            }
        }
        _panels.Add(panel);
        _panelByType[panel.GetType()] = panel;
        PanelConfig cfgFlags = panel.ConfigFlags;
        PanelShow showFlags = panel.ShowFlags;
        _panelEntries.Add(new PanelEntry(
            panel,
            SelfManaged.Contains(panel.GetType()),
            StartHiddenIds.Contains(panel.PanelId),
            cfgFlags.HasFlag(PanelConfig.CanBeOff),
            cfgFlags.HasFlag(PanelConfig.Main),
            showFlags.HasFlag(PanelShow.WithScoreboard),
            panel.DrawsWithOwnAlpha,
            panel.IsDynamic,
            panel.RedrawEveryFrame));
    }

    private void ApplyPlayer()
    {
        if (HealthArmor is null) return; // not built yet (SetPlayer called before _Ready)
        HealthArmor.Player = Player;
        Ammo.Player        = Player;
        Weapons.Player     = Player;
        Powerups.Player    = Player;
        InfoMessages.Player = Player;
        Crosshair.Player   = Player;
        Physics.Player     = Player;
        Scoreboard.LocalPlayer = Player;
    }

    private void DrivePongKeys()
    {
        if (PongMoveSink is null && _pongKeysOld == 0)
            return;
        if (Minigame?.Session is not { } s && _pongKeysOld == 0)
            return;
        bool pongShown = PongMoveSink is not null
            && Minigame is { Session: { } ms } && ms.Game.NetName == "pong" && Minigame.Visible
            && (MinigameMenu is null || !MinigameMenu.Visible);

        int keys = 0;
        if (pongShown)
        {
            if (Input.IsKeyPressed(Key.Up) || Input.IsKeyPressed(Key.Left)) keys |= 0x02;
            if (Input.IsKeyPressed(Key.Down) || Input.IsKeyPressed(Key.Right)) keys |= 0x01;
        }
        _pongKeys = keys;
        if (_pongKeys != _pongKeysOld)
        {
            if (pongShown || _pongKeysOld > 0)
                PongMoveSink?.Invoke(_pongKeys);
            _pongKeysOld = _pongKeys;
        }
    }
}
