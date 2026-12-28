using Godot;
using VortexArena.Common.Gameplay;     // Teams.Red/Blue/Yellow/Pink (NUM_TEAM_* palette values)
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Net;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Hud;

/// <summary>
/// Draws the tactical minimap and networked player, waypoint and link markers.
/// The maximized Onslaught picker reuses the draw transform for its world-coordinate click.
/// </summary>
public partial class RadarPanel : HudPanel
{
    /// <summary>
    /// The network source. The radar reads the local player's predicted position and every remote
    /// entity's interpolated pose/state from this. <c>null</c> until the host wires up a live session;
    /// the panel draws nothing while it is.
    /// </summary>
    public ClientNet? Net { get; set; }

    /// <summary>
    /// Fallback world radius for a standalone panel without map bounds.
    /// </summary>
    [Export] public float RangeUnits { get; set; } = 2500f;

    /// <summary>
    /// The local player's view yaw (Quake yaw, degrees) — set by the host each frame so the radar rotates
    /// with the player and the direction they face points "up" in the player-aligned rotation mode
    /// (<c>hud_panel_radar_rotation</c> == 0). Ignored when a fixed rotation is selected.
    /// </summary>
    [Export] public float LocalYawDegrees { get; set; }

    /// <summary>
    /// The local player's world origin override (Quake units). When set (non-null) it is used as the radar
    /// center instead of <see cref="ClientNet.PredictedOrigin"/> — handy for the standalone path or when
    /// spectating. Left null the radar centers on the net predicted origin.
    /// </summary>
    public NVec3? CenterOrigin { get; set; }

    // =================================================================================================
    //  Maximized fullscreen / clickable tactical-overview mode (QC HUD_Radar maximized path +
    //  HUD_Radar_Mouse / HUD_Radar_Clickable, radar.qc). The ordinary maximized view is separate from mouse
    //  mode, which Onslaught uses as its spawn and teleport location selector.
    // =================================================================================================

    /// <summary>True while the radar is shown maximized over the whole screen (QC <c>hud_panel_radar_maximized</c>
    /// state). Set via <see cref="SetMaximized"/>. When false the panel renders exactly as the small radar.</summary>
    private bool _maximized;

    /// <summary>Last mouse position in this panel's local space (QC <c>mousepos</c> mapped into the radar rect),
    /// fed by the host each frame while maximized so the clickable spawn-selector can hover-glow the nearest
    /// waypoint. Stored via <see cref="SetMousePosition"/>.</summary>
    private Vector2 _mousePanelPos;

    // ---- cached WorldToScreen parameters from the last maximized DrawPanel, so HandleClick can invert the exact
    //      same transform the user clicked on (QC HUD_Radar_Mouse reads the live teamradar state). Only meaningful
    //      while _maximized; refreshed every maximized frame. ----
    private Vector2 _clickCenter;     // panel-local radar centre (center)
    private Vector2 _clickSize;       // maximized rect size (for the in-rect hit test)
    private float _clickWorldToPixels; // worldToPixels (px per world unit)
    private float _clickYawRad;       // yawRad (the radar angle; cos/sin used -yawRad in the forward transform)
    private float _clickFlipX = 1f;   // v_flipped X sign
    private NVec3 _clickSelfOrigin;   // selfOrigin (radar centre in world XY; Z carried for the spawn pick)
    private bool _clickValid;         // true when the cached transform is finite/usable
    private Rect2 _normalRect;
    private string? _lastSizeText;
    private Vector2 _lastSize;

    /// <summary>The transient mouse mode set by <c>cl_cmd hud clickradar</c>.</summary>
    public bool MouseMode { get; private set; }

    /// <summary>While dead, holding the scoreboard temporarily hides the click radar.</summary>
    public bool TemporarilyHidden { get; set; }

    public bool Clickable => _maximized && MouseMode && !TemporarilyHidden;

    /// <summary>True while maximized (QC <c>hud_panel_radar_maximized</c>).</summary>
    public bool Maximized => _maximized;

    /// <summary>Set the overview and optionally enter mouse mode. Hiding clears both modes.</summary>
    public void SetMaximized(bool on, bool clickable = false)
    {
        if (on != _maximized)
        {
            if (on) _normalRect = new Rect2(Position, Size);
            else
            {
                InvalidateConfig(); // size/cvars may have changed while the overview was open
                Position = _normalRect.Position;
                Size = _normalRect.Size;
            }
        }
        if (_maximized != on || clickable && !MouseMode)
            _clickValid = false;
        _maximized = on;
        MouseMode = on && (clickable || MouseMode);
        TemporarilyHidden = false;
        if (on) LayoutMaximized();
        QueueRedraw();
    }

    private void LayoutMaximized()
    {
        Vector2 screen = GetViewportRect().Size;
        Size = screen * ParseMaximizedSize();
        Position = (screen - Size) * 0.5f;
    }

    /// <summary>Store the current mouse position in panel-local space (QC feeds the radar <c>mousepos</c>). Only the
    /// clickable maximized path reads it (for the hover-glow); the small radar ignores it.</summary>
    public void SetMousePosition(Vector2 panelLocalPos) => _mousePanelPos = panelLocalPos;

    /// <summary>The local player's facing arrow color (QC draws the own player white). Public so the integration
    /// layer can tint it (e.g. to the local team color) if desired.</summary>
    public Color LocalColorTint { get; set; } = Colors.White;

    /// <summary>The live first-person zoom fraction (QC <c>current_zoomfraction</c>): 0 = not zoomed, 1 = fully
    /// zoomed. Fed by the host each frame. Drives the radar zoommode 0 (= current_zoomfraction) and 1
    /// (= 1 - current_zoomfraction) so the radar follows the player's +zoom the way Base does.</summary>
    [Export] public float ZoomFraction { get; set; }

    // ---- the real minimap image (QC minimapname + mi_min/mi_max) ----

    /// <summary>The short map name (e.g. "stormkeep"). Used to resolve the minimap image
    /// <c>gfx/&lt;map&gt;_radar</c> → <c>gfx/&lt;map&gt;_mini</c> (QC <c>minimapname</c>) through the VFS — the
    /// real Xonotic minimaps ship inside each map's pk3 as <c>gfx/&lt;map&gt;_mini.jpg</c>.</summary>
    public string? MapName
    {
        get => _mapName;
        set
        {
            _mapName = value;
            _radarPath = $"gfx/{value}_radar";
            _miniPath = $"gfx/{value}_mini";
        }
    }
    private string? _mapName, _radarPath, _miniPath;

    /// <summary>Radar world bounds before the padded square texture projection.</summary>
    public float MapDiagonal { get; set; }
    public int ViewerTeam { get; set; }
    public Vector2 MapMinXY { get; set; }
    public Vector2 MapMaxXY { get; set; }

    /// <summary>How the captured minimap was taken, and the picture itself; null to draw the map's own
    /// <c>gfx/&lt;map&gt;_radar</c>. It is an ordinary picture with a transparent surround, not one to be added to the
    /// screen, and its camera may lean, which the markers follow.</summary>
    public Common.MapCameras.MinimapProjection? Captured { get; private set; }
    private Texture2D? _capturedTex;

    public void SetCaptured(Common.MapCameras.MinimapProjection? projection, Texture2D? picture)
    {
        Captured = picture is null ? null : projection;
        _capturedTex = Captured is null ? null : picture;
        if (Captured is not { } p) return;
        MapMinXY = new Vector2(p.WorldMins.X, p.WorldMins.Y);
        MapMaxXY = new Vector2(p.WorldMaxs.X, p.WorldMaxs.Y);
    }

    private bool HasMapBounds => MapMaxXY.X > MapMinXY.X && MapMaxXY.Y > MapMinXY.Y;

    // DRAWFLAG_SCREEN uses (ONE_MINUS_DST_COLOR, ONE): out = dst + src * (1 - dst) = src + (1 - src) * dst.
    // Implemented as two zero-copy hardware-blend quads inside the single 2D pass — eliminating BackBufferCopy
    // and hint_screen_texture (which forced a full-screen Vulkan backbuffer copy + render-pass split every frame
    // on all teamplay modes):
    //   Pass 1 (blend_mul): output (1 - src, a = 1) -> dst' = (1 - src) * dst
    //   Pass 2 (blend_add): output (src,     a = 1) -> dst'' = src + (1 - src) * dst = dst + src * (1 - dst).
    private const string MinimapMulShader = """
        shader_type canvas_item;
        render_mode blend_mul, unshaded;
        void fragment() {
            COLOR = vec4(1.0 - COLOR.rgb, 1.0);
        }
        """;

    private const string MinimapAddShader = """
        shader_type canvas_item;
        render_mode blend_add, unshaded;
        void fragment() {
            COLOR = vec4(COLOR.rgb, 1.0);
        }
        """;

    private static Shader? _sharedMinimapMulShader;
    private static Shader? _sharedMinimapAddShader;
    private static ShaderMaterial? s_minimapMulMaterial;
    private static ShaderMaterial? s_minimapAddMaterial;

    private static ShaderMaterial SharedMinimapMulMaterial()
        => s_minimapMulMaterial ??= new ShaderMaterial { Shader = _sharedMinimapMulShader ??= new Shader { Code = MinimapMulShader } };

    private static ShaderMaterial SharedMinimapAddMaterial()
        => s_minimapAddMaterial ??= new ShaderMaterial { Shader = _sharedMinimapAddShader ??= new Shader { Code = MinimapAddShader } };

    internal static ShaderMaterial SharedMinimapMulMaterialForWarmup => SharedMinimapMulMaterial();
    internal static ShaderMaterial SharedMinimapAddMaterialForWarmup => SharedMinimapAddMaterial();

    private Control _minimapBackdrop = null!;
    private Control _minimapMulLayer = null!;
    private Control _minimapLayer = null!;
    private bool _showBackdrop;
    private Vector2 _lastBackdropSize = new(-1f, -1f);
    private float _lastBackdropAlpha = -1f;
    private bool _lastBackdropMax;
    private string? _lastBackdropBg;
    private Color _lastBackdropColor;

    private Texture2D? _minimapTex;
    private float _minimapShade;
    private bool _hasMinimapDraw;
    private readonly Vector2[] _miniPts = new Vector2[4];
    private readonly Vector2[] _miniUvs = new Vector2[4];
    private readonly Color[] _miniCols = new Color[4];
    // Batched triangle scratch for all Onslaught links (1 call) and all player arrows (22 DrawColoredPolygon -> 1 call).
    private readonly System.Collections.Generic.List<Vector2> _polyVerts = new(128);
    private readonly System.Collections.Generic.List<Color> _polyCols = new(128);
    private readonly System.Collections.Generic.List<int> _polyIdx = new(192);

    // Cached cvars refreshed only when MenuState.Cvars.ChangeVersion ticks.
    private int _radarCvarVer = int.MinValue;
    private int _cvRadarEnable = 1;
    private float _cvVidConHeight = 600f;
    private float _cvFgAlpha = 0.8f;
    private int _cvRotation;
    private int _cvMaxRotation = 1;
    private bool _cvVFlipped;
    private float _cvScale = 4096f;
    private float _cvMaxScale = 8192f;
    private int _cvZoomMode;
    private int _cvMaxZoomMode = 3;

    // Cached static radar textures (invalidated on map change / invalid GodotObject).
    private string? _cachedMiniMapName;
    private Texture2D? _cachedMiniTex;
    private Texture2D? _cachedIcon1;
    private Texture2D? _cachedIconGlow;
    private Texture2D? _cachedPingTex;

    private void RefreshRadarCvars()
    {
        int ver = Menu.MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _radarCvarVer)
            return;
        _radarCvarVer = ver;
        _cvRadarEnable = Mathf.RoundToInt(GlobalF("hud_panel_radar", 1f));
        _cvVidConHeight = GlobalF("vid_conheight", 600f);
        float fg = CvarF("foreground_alpha", 1f);
        _cvFgAlpha = (!float.IsFinite(fg) || fg <= 0f) ? 0.8f : fg;
        float rot = CvarF("rotation", 0f);
        _cvRotation = float.IsFinite(rot) ? (int)rot : 0;
        float mrot = CvarF("maximized_rotation", 1f);
        _cvMaxRotation = float.IsFinite(mrot) ? (int)mrot : 1;
        _cvVFlipped = GlobalF("v_flipped", 0f) != 0f;
        float sc = CvarF("scale", 4096f);
        _cvScale = (float.IsFinite(sc) && sc > 0f) ? sc : 4096f;
        float msc = CvarF("maximized_scale", 8192f);
        _cvMaxScale = (float.IsFinite(msc) && msc > 0f) ? msc : _cvScale;
        float zm = CvarF("zoommode", 0f);
        _cvZoomMode = float.IsFinite(zm) ? (int)zm : 0;
        float mzm = CvarF("maximized_zoommode", 3f);
        _cvMaxZoomMode = float.IsFinite(mzm) ? (int)mzm : 3;
    }

    internal static void PrimeShader()
    {
        _ = SharedMinimapMulMaterial();
        _ = SharedMinimapAddMaterial();
    }
    private Control _pingLayer = null!;
    private readonly System.Collections.Generic.List<(Rect2 Rect, Color Color)> _pingDraws = new();
    private bool _wasDrawn;

    public override void _Ready()
    {
        ClipContents = true;
        _minimapBackdrop = new Control { MouseFilter = MouseFilterEnum.Ignore, ShowBehindParent = true, Visible = false };
        _minimapBackdrop.Draw += () =>
        {
            if (_showBackdrop)
                DrawBackgroundRect(new Rect2(Vector2.Zero, Size), LiveBgAlpha, null, _minimapBackdrop,
                    _maximized ? "border_default" : null);
        };
        AddChild(_minimapBackdrop);
        _minimapMulLayer = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ShowBehindParent = true,
            Visible = false,
            Material = SharedMinimapMulMaterial(),
        };
        _minimapMulLayer.Draw += DrawMinimapMul;
        AddChild(_minimapMulLayer);
        _minimapLayer = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ShowBehindParent = true,
            Visible = false,
            Material = SharedMinimapAddMaterial(),
        };
        _minimapLayer.Draw += DrawMinimap;
        AddChild(_minimapLayer);
        _pingLayer = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
            Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
        };
        _pingLayer.Draw += DrawPingPulses;
        AddChild(_pingLayer);
    }

    // ---- visual constants (the modernized stand-ins for the QC hud_panel_radar_* skin cvars) ----

    private static readonly Color BackgroundColor = new(0.05f, 0.06f, 0.08f, 0.45f);

    // QC HUD_Radar_GetZoomFactor / scale constants. hud_panel_radar_scale is pixels-per (mi_scale) world unit in
    // the QC; without the loaded minimap bounds we treat _scale as "how many world units fill the radar width"
    // via a reference divisor so the cvar still meaningfully zooms. Larger _scale = wider world coverage.
    private const float ScaleReferenceDivisor = 4f; // tuned so the code default 4096 ≈ 1024u radius

    /// <summary>The radar reads live net state, so it must repaint every frame while active.</summary>
    public override void DriveFrame(double delta)
    {
        if (_maximized) LayoutMaximized();
        if (!Visible)
            return;
        bool active = ShouldDrawInCurrentMode();
        if (!active)
        {
            if (_wasDrawn)
            {
                _wasDrawn = false;
                QueueRedraw();
            }
            return;
        }
        _wasDrawn = true;
        QueueRedraw();
    }

    // =================================================================================================
    //  Identity / layout (luma defaults: radar sits in the top-left corner with a corner frame)
    // =================================================================================================

    /// <summary>QC <c>panel.panel_name</c> = "radar".</summary>
    public override string PanelId => "radar";

    // -------------------------------------------------------------------------------------------------
    //  Behaviour-cvar defaults (HudConfig invokes this by reflection). Mirrors radar.qh + teamradar defaults.
    // -------------------------------------------------------------------------------------------------
    public static void RegisterDefaults(CvarService c)
    {
        const CvarFlags S = CvarFlags.Save;
        const string P = "hud_panel_radar_";

        // QC ships these cvars as "" in _hud_descriptions.cfg and teamradar_loadcvars fills the CODE defaults
        // when they read 0/unset: scale → 4096, foreground_alpha → 0.8 (* panel_fg_alpha). Register those code
        // defaults so a user who never touches the cvar (and loads no skin) gets the faithful Base values, not
        // the luma-skin overrides (8192 / 1). See teamradar.qc:182-185.
        c.Register(P + "foreground_alpha", "0.8", S); // teamradar_loadcvars: 0 → 0.8
        c.Register(P + "rotation", "0", S);            // 0 = player-aligned, 1=west 2=south 3=east 4=north
        c.Register(P + "zoommode", "0", S);            // 0 = current_zoomfraction, 1 inverse-zoom, 2 normal, 3 big
        c.Register(P + "scale", "4096", S);            // teamradar_loadcvars: 0 → 4096
        c.Register(P + "maximized_scale", "8192", S);  // luminos code-default (luma skin overrides to 5120)
        c.Register(P + "maximized_size", "0.5 0.5", S);
        c.Register(P + "maximized_rotation", "1", S);  // skin default (luma/luminos all ship 1)
        c.Register(P + "maximized_zoommode", "3", S);  // skin default (all ship 3 = always big)
        c.Register(P + "dynamichud", "1", S);
    }

    /// <summary>True when radar will actually draw something in the current gametype and cvar state.</summary>
    public bool ShouldDrawInCurrentMode()
    {
        if (Net is null || TemporarilyHidden)
            return false;
        if (_maximized || IsConfiguring)
            return true;
        RefreshRadarCvars();
        int enable = _cvRadarEnable;
        return enable == 2 || (enable != 0 && VortexArena.Common.Gameplay.Scoring.GameScores.Teamplay);
    }

    protected override void DrawPanel()
    {
        using var scope = Client.FrameProfiler.Scope("hud.radar");
        _showBackdrop = false;
        _hasMinimapDraw = false;
        _pingDraws.Clear();
        _clickValid = false;
        DrawRadar();

        // Keep child layers in sync even on early exits. Only redraw the static backdrop when its
        // geometry, alpha, skin background, or color actually changed.
        if (_minimapBackdrop.Visible != _showBackdrop)
        {
            _minimapBackdrop.Visible = _showBackdrop;
            _lastBackdropAlpha = -1f;
        }
        if (_showBackdrop)
        {
            string bg = _maximized ? "border_default" : Cfg.Bg;
            if (_lastBackdropSize != Size || MathF.Abs(_lastBackdropAlpha - LiveBgAlpha) > 0.001f
                || _lastBackdropMax != _maximized || !string.Equals(_lastBackdropBg, bg, System.StringComparison.Ordinal)
                || _lastBackdropColor != Cfg.BgColor)
            {
                _lastBackdropSize = Size;
                _lastBackdropAlpha = LiveBgAlpha;
                _lastBackdropMax = _maximized;
                _lastBackdropBg = bg;
                _lastBackdropColor = Cfg.BgColor;
                _minimapBackdrop.QueueRedraw();
            }
        }
        bool plain = Captured is not null && ReferenceEquals(_minimapTex, _capturedTex);
        if (_minimapMulLayer.Visible != (_hasMinimapDraw && !plain))
            _minimapMulLayer.Visible = _hasMinimapDraw && !plain;
        if (_minimapLayer.Material is null != plain)
            _minimapLayer.Material = plain ? null : SharedMinimapAddMaterial();
        if (_minimapLayer.Visible != _hasMinimapDraw)
            _minimapLayer.Visible = _hasMinimapDraw;
        if (_hasMinimapDraw)
        {
            _minimapMulLayer.QueueRedraw();
            _minimapLayer.QueueRedraw();
        }
        bool hasPings = _pingDraws.Count > 0;
        if (_pingLayer.Visible != hasPings)
            _pingLayer.Visible = hasPings;
        if (hasPings)
            _pingLayer.QueueRedraw();
    }

    private void DrawRadar()
    {
        ClientNet? net = Net;
        if (net is null || !ShouldDrawInCurrentMode())
            return;

        RefreshRadarCvars();

        // Missing art suppresses the whole panel in play. The editor still shows its frame.
        Texture2D? mini = null;
        bool captured = Captured is not null && _capturedTex is not null && GodotObject.IsInstanceValid(_capturedTex);
        if (captured)
            mini = _capturedTex;
        else if (!string.IsNullOrEmpty(MapName))
        {
            if (!string.Equals(_cachedMiniMapName, MapName, System.StringComparison.Ordinal)
                || (_cachedMiniTex is not null && !GodotObject.IsInstanceValid(_cachedMiniTex)))
            {
                _cachedMiniMapName = MapName;
                _cachedMiniTex = TextureCache.Get(_radarPath) ?? TextureCache.Get(_miniPath);
            }
            mini = _cachedMiniTex;
            if (mini is null || !HasMapBounds)
                return;
        }

        float unit = Client.ShowNamesLayer.PixelsPerVirtualUnit(GetViewportRect().Size.Y, _cvVidConHeight);
        Vector2 center = Size * 0.5f;
        Vector2 size = Size - Vector2.One * (2f * Cfg.Padding * unit);

        float radius = Mathf.Min(size.X, size.Y) * 0.5f;
        if (radius <= 0f)
            return;

        // ---- skin border frame (QC HUD_Panel_DrawBg → draw_BorderPicture). No-op when the panel's bg is "0". ----
        _showBackdrop = !IsConfiguring;

        float panelAlpha = Mathf.Clamp(LiveFgAlpha, 0f, 1f);
        float fgAlpha = Mathf.Clamp(_cvFgAlpha, 0f, 1f) * panelAlpha;
        if (panelAlpha <= 0.001f)
            return;

        float localYaw = float.IsFinite(LocalYawDegrees) ? LocalYawDegrees : 0f;
        int rotation = _maximized ? _cvMaxRotation : _cvRotation;
        float radarYawDeg = rotation != 0 ? 90f * rotation : localYaw - 90f;

        bool vFlipped = _cvVFlipped;
        float flipX = vFlipped ? -1f : 1f;
        float yawRad = Mathf.DegToRad(radarYawDeg);
        float cos = Mathf.Cos(-yawRad);
        float sin = Mathf.Sin(-yawRad);

        float scale = _maximized ? _cvMaxScale : _cvScale;
        int zoommode = _maximized ? _cvMaxZoomMode : _cvZoomMode;
        float zoomFactor = Mathf.Clamp(GetZoomFactor(zoommode), 0f, 1f);
        // QC HUD_Radar: the clickable spawn-selector forces the fit-arena view so the whole map is reachable and the
        // click→world inverse is well-defined (no per-player pan/zoom). Override after the zoommode resolve.
        if (Clickable)
            zoomFactor = 1f;

        Vector2 mapSpan = MapMaxXY - MapMinXY;
        // QC mi_picmin/mi_picmax extend the shorter side to a square, then pad both sides by 1/64.
        float pictureSpan = Mathf.Max(mapSpan.X, mapSpan.Y) * (1f + 2f / 64f);
        float worldToPixels;
        if (HasMapBounds)
        {
            // QC applies scale2d = pictureSpan in its fit, then divides by that same span in 3D->UV.
            // The factors cancel for world-to-screen scaling. They still affect pulse size and image UVs.
            Vector2 rotatedSpan = new(
                Mathf.Abs(cos) * mapSpan.X + Mathf.Abs(sin) * mapSpan.Y,
                Mathf.Abs(sin) * mapSpan.X + Mathf.Abs(cos) * mapSpan.Y);
            float bigsize = rotation == 0
                ? Mathf.Min(size.X, size.Y) / (1.05f * mapSpan.Length())
                : Mathf.Min(size.X / rotatedSpan.X, size.Y / rotatedSpan.Y) / 1.05f;
            float normalsize = Mathf.Max(bigsize, Mathf.Max(size.X, size.Y) / scale);
            worldToPixels = Mathf.Lerp(normalsize, bigsize, zoomFactor);
        }
        else
        {
            // No map bounds (degenerate / non-standalone): fall back to the RangeUnits world-coverage heuristic.
            float normalRange = scale / ScaleReferenceDivisor;
            float bigRange = Mathf.Max(RangeUnits, normalRange);
            float rangeUnits = Mathf.Lerp(normalRange, bigRange, zoomFactor);
            if (!float.IsFinite(rangeUnits))
                rangeUnits = bigRange;
            rangeUnits = Mathf.Max(rangeUnits, 1f);
            worldToPixels = radius / rangeUnits;
        }
        NVec3 viewOrigin = CenterOrigin ?? net.PredictedOrigin;
        // QC HUD_Radar: the radar center blends between the player origin (normal) and the MAP center (big zoom)
        // by the zoom factor. Retain camera height for the Onslaught click coordinates.
        NVec3 selfOrigin = viewOrigin;
        selfOrigin.Y += Lean(viewOrigin.Z);
        if (HasMapBounds && zoomFactor > 0f)
        {
            float cx = (MapMinXY.X + MapMaxXY.X) * 0.5f;
            float cy = (MapMinXY.Y + MapMaxXY.Y) * 0.5f;
            selfOrigin.X = zoomFactor * cx + (1f - zoomFactor) * viewOrigin.X;
            selfOrigin.Y = zoomFactor * cy + (1f - zoomFactor) * selfOrigin.Y;
        }
        // A non-finite radar center would poison the map and marker transforms.
        bool selfFinite = float.IsFinite(selfOrigin.X) && float.IsFinite(selfOrigin.Y);
        float now = net.LatestServerTime;
        if (!float.IsFinite(now))
            now = 0f;
        int localId = net.LocalNetId;

        // World ground-plane XY → radar screen — the shared transform (QC teamradar_texcoord_to_2dcoord, but in
        // world units): delta from the radar center, Rotate by the radar angle, screen-Y flip, scale, recenter.
        // The minimap image AND every blip go through this, so they always stay aligned.
        Vector2 WorldToScreen(float wx, float wy)
        {
            float ddx = wx - selfOrigin.X, ddy = wy - selfOrigin.Y;
            float rrx = ddx * cos - ddy * sin, rry = ddx * sin + ddy * cos;
            return center + new Vector2(rrx * flipX, -rry) * worldToPixels;
        }

        // A leaning camera shows high things further north than the ground below them.
        float Lean(float z) => captured && float.IsFinite(z) ? Captured!.NorthShift(z) : 0f;
        Vector2 Mark(NVec3 at) => WorldToScreen(at.X, at.Y + Lean(at.Z));

        if (selfFinite && captured)
        {
            for (int i = 0; i < 4; i++)
            {
                // Same order as below: south west, south east, north east, north west.
                var uv = new System.Numerics.Vector2(i is 1 or 2 ? 1f : 0f, i < 2 ? 1f : 0f);
                NVec3 corner = Captured!.UvToWorld(uv, Captured.ReferenceZ);
                _miniPts[i] = WorldToScreen(corner.X, corner.Y);
                _miniUvs[i] = new Vector2(uv.X, uv.Y);
            }
            if (AllFinite(_miniPts))
            {
                _minimapTex = mini;
                _minimapShade = fgAlpha;
                _hasMinimapDraw = true;
            }
        }
        else if (selfFinite && HasMapBounds && mini is not null)
        {
            // Draw just the raw map rectangle using its cropped UVs in the padded square image.
            Vector2 margin = (Vector2.One - mapSpan / pictureSpan) * 0.5f;
            _miniPts[0] = WorldToScreen(MapMinXY.X, MapMinXY.Y);
            _miniPts[1] = WorldToScreen(MapMaxXY.X, MapMinXY.Y);
            _miniPts[2] = WorldToScreen(MapMaxXY.X, MapMaxXY.Y);
            _miniPts[3] = WorldToScreen(MapMinXY.X, MapMaxXY.Y);
            _miniUvs[0] = new Vector2(margin.X, 1f - margin.Y);
            _miniUvs[1] = Vector2.One - margin;
            _miniUvs[2] = new Vector2(1f - margin.X, margin.Y);
            _miniUvs[3] = margin;
            if (vFlipped)
            {
                (_miniPts[0], _miniPts[3]) = (_miniPts[3], _miniPts[0]);
                (_miniPts[1], _miniPts[2]) = (_miniPts[2], _miniPts[1]);
                (_miniUvs[0], _miniUvs[3]) = (_miniUvs[3], _miniUvs[0]);
                (_miniUvs[1], _miniUvs[2]) = (_miniUvs[2], _miniUvs[1]);
            }
            if (AllFinite(_miniPts))
            {
                _minimapTex = mini;
                _minimapShade = fgAlpha;
                _hasMinimapDraw = true;
            }
        }
        else
        {
            DrawRadarFallback(size, fgAlpha);
        }

        // ---- Onslaught radar links (QC draw_teamradar_link over g_radarlinks, radar.qc:301): the control-point /
        // generator power-connection lines, drawn UNDER the player blips + objective icons (QC draws links before
        // the entcs players + icons). Each link is a quad between the two endpoints, colored at each end by that
        // end's palette color. ----
        if (selfFinite && net.RadarLinks.Count > 0)
        {
            _polyVerts.Clear();
            _polyCols.Clear();
            _polyIdx.Clear();
            foreach (ClientNet.RadarLink link in net.RadarLinks)
            {
                if (!float.IsFinite(link.A.X) || !float.IsFinite(link.A.Y) ||
                    !float.IsFinite(link.B.X) || !float.IsFinite(link.B.Y))
                    continue;
                Vector2 a = Mark(link.A);
                Vector2 b = Mark(link.B);
                if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y))
                    continue;
                NVec3 start = Teams.ColormapPaletteColor(link.TeamA, now);
                NVec3 end = Teams.ColormapPaletteColor(link.TeamB, now);
                Color ca = new(start.X, start.Y, start.Z, panelAlpha);
                Color cb = new(end.X, end.Y, end.Z, panelAlpha);
                AppendLinkQuad(a, b, ca, cb, unit);
            }
            FlushPolyBatch(ref _linkIdxBuf, ref _linkVertsBuf, ref _linkColsBuf);
        }

        if (selfFinite)
        {
            // ---- waypoint objective icons (QC draw_teamradar_icon over g_radaricons): CTF flags / DOM points /
            // KH keys / player pings — networked as waypoint sprites + team/rule-filtered server-side. A small
            // teamradar sprite at each waypoint's world position, tinted by its networked radar color, drawn UNDER
            // the local arrow so the player's own marker stays on top. ----
            // QC draw_teamradar_icon: a FIXED 8x8 px sprite centered on the icon (drawpic coord-'4 4 0', '8 8 0').
            // Every core REGISTER_RADARICON resolves m_radaricon to 0/1, so the only sprite Base ever draws is
            // gfx/teamradar_icon_1 — there is no id-2 sprite. Size is NOT radius-relative.
            float iconPx = 8f * unit;
            Texture2D? glow = null;
            if (Clickable)
            {
                if (_cachedIconGlow is null || !GodotObject.IsInstanceValid(_cachedIconGlow))
                    _cachedIconGlow = TextureCache.Get("gfx/teamradar_icon_glow");
                glow = _cachedIconGlow;
            }
            float pulseSize = HasMapBounds ? worldToPixels * pictureSpan : iconPx;
            if (_cachedIcon1 is null || !GodotObject.IsInstanceValid(_cachedIcon1))
                _cachedIcon1 = TextureCache.Get("gfx/teamradar_icon_1");
            Texture2D? icon = _cachedIcon1;
            foreach (VortexArena.Common.Gameplay.Waypoints.WaypointNet wp in net.Waypoints)
            {
                if (wp.RadarIcon <= 0)
                    continue; // not a radar waypoint (some pings are 3D-only)
                if (!float.IsFinite(wp.Origin.X) || !float.IsFinite(wp.Origin.Y))
                    continue;
                Vector2 op = Mark(wp.Origin);
                if (!float.IsFinite(op.X) || !float.IsFinite(op.Y))
                    continue;
                // Only live, selectable team objectives glow. Radar icons ignore the 3D lifetime fade.
                NVec3 tint = wp.Extra >= 0 ? Common.Gameplay.Waypoints.WaypointRegistry.Resolve(wp.SpriteName, wp.Extra).Color : wp.Color;
                Color oc = new(tint.X, tint.Y, tint.Z, panelAlpha);
                if (glow is not null && wp.Health >= 0f && (wp.Team == ViewerTeam || !Common.Gameplay.Scoring.GameScores.Teamplay)
                    && _mousePanelPos.DistanceTo(op) < iconPx)
                {
                    var gc = new Color(Mathf.Min(oc.R * 1.5f, 1f), Mathf.Min(oc.G * 1.5f, 1f), Mathf.Min(oc.B * 1.5f, 1f), panelAlpha);
                    HudIconAtlas.DrawPic(this, glow, new Rect2(op - Vector2.One * iconPx, Vector2.One * (2f * iconPx)), gc);
                }
                var orect = new Rect2(op - new Vector2(iconPx, iconPx) * 0.5f, new Vector2(iconPx, iconPx));
                if (icon is not null)
                    HudIconAtlas.DrawPic(this, icon, orect, oc);
                else
                    DrawRect(orect, oc); // fallback marker if the teamradar sprite is missing

                foreach (float stamp in net.RadarPingTimes(wp.Id))
                {
                    float age = now - stamp;
                    if (age <= 0f || age >= 1f)
                        continue;
                    Vector2 extent = Vector2.One * (2f * pulseSize * age);
                    _pingDraws.Add((new Rect2(op - extent * 0.5f, extent), new Color(1f, 1f, 1f, (1f - age) * panelAlpha)));
                }
            }
        }

        // Draw all player arrows (remote contacts + local arrow on top) in ONE batched triangle array call
        // instead of 2*N DrawColoredPolygon calls (22 Vulkan draws -> 1 draw in a 10-bot match).
        _polyVerts.Clear();
        _polyCols.Clear();
        _polyIdx.Clear();
        if (selfFinite)
        {
            foreach (int id in net.RemoteIdKeys)
            {
                if (id == localId || id == net.SpectatingNetId || !net.TryGetRemoteState(id, out var state)
                    || !state.IsRadarContact)
                    continue;
                if (!net.SampleRemote(id, now, out NVec3 origin, out NVec3 angles))
                {
                    origin = state.Origin;
                    angles = state.Angles;
                }
                AppendPlayerArrow(Mark(origin), angles.Y, radarYawDeg,
                    TeamColor(state.Colormap), panelAlpha, unit, flipX);
            }
        }

        // Cache the live WorldToScreen parameters so HandleClick can invert the exact transform the user sees.
        if (_maximized)
        {
            _clickCenter = center;
            _clickSize = Size;
            _clickWorldToPixels = worldToPixels;
            _clickYawRad = yawRad;
            _clickFlipX = flipX;
            _clickSelfOrigin = selfOrigin;
            _clickValid = selfFinite && float.IsFinite(worldToPixels) && worldToPixels > 0f;
        }
        else
        {
            _clickValid = false;
        }

        // Local player last, on top: a facing arrow (QC draws own player white at view_angles).
        NVec3 playerOrigin = net.PredictedOrigin;
        if (net.SpectatingNetId != 0 && net.SampleRemote(net.SpectatingNetId, now, out NVec3 spectated, out _))
            playerOrigin = spectated;
        Vector2 localPos = center;
        if (selfFinite && float.IsFinite(playerOrigin.X) && float.IsFinite(playerOrigin.Y))
        {
            Vector2 lp = Mark(playerOrigin);
            if (float.IsFinite(lp.X) && float.IsFinite(lp.Y))
                localPos = lp;
        }
        AppendPlayerArrow(localPos, localYaw, radarYawDeg, LocalColorTint, panelAlpha, unit, flipX);
        FlushPolyBatch(ref _arrowIdxBuf, ref _arrowVertsBuf, ref _arrowColsBuf);

        if (Clickable && selfFinite)
        {
            string prompt = net.Health <= 0 ? "Click to select spawn location" : "Click to select teleport destination";
            DrawTextCentered(new Vector2(0, 4f), Size.X, prompt, new Color(1f, 1f, 1f, fgAlpha));
        }
    }

    private void DrawRadarFallback(Vector2 size, float alpha)
    {
        HudIconAtlas.DrawSolidRect(this, new Rect2(Vector2.Zero, size), WithAlpha(BackgroundColor, BackgroundColor.A * alpha / 0.9f));
    }

    private void DrawMinimapMul()
    {
        if (!_hasMinimapDraw || _minimapTex is null)
            return;
        Color shade = new(_minimapShade, _minimapShade, _minimapShade, 1f);
        _miniCols[0] = _miniCols[1] = _miniCols[2] = _miniCols[3] = shade;
        _minimapMulLayer.DrawPolygon(_miniPts, _miniCols, _miniUvs, _minimapTex);
    }

    private void DrawMinimap()
    {
        if (!_hasMinimapDraw || _minimapTex is null)
            return;
        Color shade = _minimapLayer.Material is null ? new(1f, 1f, 1f, _minimapShade) : new(_minimapShade, _minimapShade, _minimapShade, 1f);
        _miniCols[0] = _miniCols[1] = _miniCols[2] = _miniCols[3] = shade;
        _minimapLayer.DrawPolygon(_miniPts, _miniCols, _miniUvs, _minimapTex);
    }

    private void DrawPingPulses()
    {
        if (_pingDraws.Count == 0)
            return;
        if (_cachedPingTex is null || !GodotObject.IsInstanceValid(_cachedPingTex))
            _cachedPingTex = TextureCache.Get("gfx/teamradar_ping");
        if (_cachedPingTex is not { } texture)
            return;
        foreach (var (rect, color) in _pingDraws)
            HudIconAtlas.DrawPic(_pingLayer, texture, rect, color);
    }

    private int[] _linkIdxBuf = System.Array.Empty<int>();
    private Vector2[] _linkVertsBuf = System.Array.Empty<Vector2>();
    private Color[] _linkColsBuf = System.Array.Empty<Color>();
    private int[] _arrowIdxBuf = System.Array.Empty<int>();
    private Vector2[] _arrowVertsBuf = System.Array.Empty<Vector2>();
    private Color[] _arrowColsBuf = System.Array.Empty<Color>();

    private void FlushPolyBatch(ref int[] idxBuf, ref Vector2[] vertsBuf, ref Color[] colsBuf)
    {
        int ic = _polyIdx.Count;
        int vc = _polyVerts.Count;
        if (ic == 0 || vc == 0)
            return;
        if (idxBuf.Length != ic) idxBuf = new int[ic];
        if (vertsBuf.Length != vc) vertsBuf = new Vector2[vc];
        if (colsBuf.Length != vc) colsBuf = new Color[vc];
        _polyIdx.CopyTo(idxBuf);
        _polyVerts.CopyTo(vertsBuf);
        _polyCols.CopyTo(colsBuf);
        RenderingServer.CanvasItemAddTriangleArray(GetCanvasItem(), idxBuf, vertsBuf, colsBuf);
        _polyVerts.Clear();
        _polyCols.Clear();
        _polyIdx.Clear();
    }

    private void AppendLinkQuad(Vector2 a, Vector2 b, Color colorA, Color colorB, float unit)
    {
        Vector2 dir = b - a;
        float len = dir.Length();
        if (len < 0.001f)
            return;
        Vector2 perp = new Vector2(-dir.Y, dir.X) * (unit / len); // half-width 1px → ~2px band (QC link thickness)
        int v = _polyVerts.Count;
        _polyVerts.Add(a - perp);
        _polyVerts.Add(b - perp);
        _polyVerts.Add(b + perp);
        _polyVerts.Add(a + perp);
        _polyCols.Add(colorA);
        _polyCols.Add(colorB);
        _polyCols.Add(colorB);
        _polyCols.Add(colorA);
        _polyIdx.Add(v); _polyIdx.Add(v + 1); _polyIdx.Add(v + 2);
        _polyIdx.Add(v); _polyIdx.Add(v + 2); _polyIdx.Add(v + 3);
    }

    /// <summary>True when every point is finite (guards the textured-quad / polygon draw against a NaN vertex).</summary>
    private static bool AllFinite(Vector2[] pts)
    {
        foreach (Vector2 p in pts)
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y))
                return false;
        return true;
    }

    // QC HUD_Radar_GetZoomFactor (radar.qc:160-169). Mode 0 follows the live +zoom (current_zoomfraction),
    // mode 1 inverts it, mode 2 is always normal (0), mode 3 always big (1). ZoomFraction is fed by the host.
    private float GetZoomFactor(int zoommode)
    {
        float zf = float.IsFinite(ZoomFraction) ? Mathf.Clamp(ZoomFraction, 0f, 1f) : 0f;
        return zoommode switch
        {
            1 => 1f - zf,  // QC 1 - current_zoomfraction
            2 => 0f,       // always normal (fixed scale)
            3 => 1f,       // always big (fit arena)
            _ => zf,       // QC current_zoomfraction (follow the player's zoom)
        };
    }

    /// <summary>
    /// Draw a player marker as a facing-oriented arrow — the C# port of QC <c>draw_teamradar_player</c>. The QC
    /// draws two stacked quads: a slightly larger contrast quad (white behind a colored player, black behind the
    /// white own-player) and the colored arrow on top, both rotated by the entity's yaw relative to the radar
    /// angle. <paramref name="yawDeg"/> is the entity's Quake yaw; <paramref name="radarYawDeg"/> is the radar's
    /// rotation so the arrow points the right way on a rotated map.
    /// </summary>
    private void AppendPlayerArrow(Vector2 pos, float yawDeg, float radarYawDeg, Color color, float alpha, float unit, float flipX)
    {
        if (alpha <= 0.001f)
            return;
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y))
            return;
        if (!float.IsFinite(yawDeg)) yawDeg = 0f;
        if (!float.IsFinite(radarYawDeg)) radarYawDeg = 0f;

        float screenYaw = Mathf.DegToRad(yawDeg - radarYawDeg);
        float c = Mathf.Cos(screenYaw), sn = Mathf.Sin(screenYaw);
        var forward = new Vector2(c, -sn);
        var right = new Vector2(sn, c);
        if (flipX < 0f) { forward.X = -forward.X; right.X = -right.X; }

        forward *= unit;
        right *= unit;
        Color contrast = IsNearWhite(color)
            ? new Color(0f, 0f, 0f, alpha)
            : new Color(1f, 1f, 1f, alpha);
        AppendArrowQuad(pos, forward, right, 3f, 4f, 2.5f, 2f, contrast);
        AppendArrowQuad(pos, forward, right, 2f, 3f, 2f, 1f, WithAlpha(color, alpha));
    }

    /// <summary>The four-vertex kite the QC builds for a radar player: tip ahead, two wings to the sides-back, a
    /// tail behind — a chevron/arrowhead pointing along <paramref name="forward"/>.</summary>
    private void AppendArrowQuad(Vector2 c, Vector2 forward, Vector2 right,
        float tip, float wing, float wingBack, float tail, Color color)
    {
        // Note: the kite is concave at the tail (p2 = c - forward*tail lies strictly inside the triangle
        // (tip, rightWing, leftWing) when tail < wingBack), so split along the symmetry axis (p0 -> p2):
        // (p0, p1, p2) + (p0, p2, p3) — exact match for Godot's ear-clipped concave polygon!
        int v = _polyVerts.Count;
        _polyVerts.Add(c + forward * tip);
        _polyVerts.Add(c + right * wing - forward * wingBack);
        _polyVerts.Add(c - forward * tail);
        _polyVerts.Add(c - right * wing - forward * wingBack);
        _polyCols.Add(color); _polyCols.Add(color); _polyCols.Add(color); _polyCols.Add(color);
        _polyIdx.Add(v); _polyIdx.Add(v + 1); _polyIdx.Add(v + 2);
        _polyIdx.Add(v); _polyIdx.Add(v + 2); _polyIdx.Add(v + 3);
    }

    private static Color TeamColor(int colormap)
    {
        NVec3 rgb = Teams.ColorRgb(colormap & 0xFF);
        return new Color(rgb.X, rgb.Y, rgb.Z);
    }

    /// <summary>Parse <c>hud_panel_radar_maximized_size</c> ("w h", each a SCREEN fraction) and clamp to the QC
    /// 0.2..1 bound per axis (radar.qc teamradar_loadcvars). Defaults to 0.5 0.5 when unset / malformed.</summary>
    private Vector2 ParseMaximizedSize()
    {
        string s = CvarStr("maximized_size");
        if (s == _lastSizeText) return _lastSize;
        _lastSizeText = s;
        float w = 0.5f, h = 0.5f;
        if (!string.IsNullOrWhiteSpace(s))
        {
            string[] p = s.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2 &&
                float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pw) &&
                float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ph))
            {
                w = pw;
                h = ph;
            }
        }
        if (!float.IsFinite(w)) w = 0.5f;
        if (!float.IsFinite(h)) h = 0.5f;
        return _lastSize = new Vector2(Mathf.Clamp(w, 0.2f, 1f), Mathf.Clamp(h, 0.2f, 1f));
    }

    /// <summary>
    /// Invert <c>WorldToScreen</c> for the clickable maximized radar — the C# port of QC <c>HUD_Radar_Mouse</c>'s
    /// screen→world unproject used by the Onslaught spawn picker. Given a panel-local click point, undoes the
    /// recentre, the px-per-unit scale, the v_flipped/screen-Y flips, and the radar rotation (inverse uses
    /// <c>+yawRad</c>) to recover the world ground-plane (x, y); the world Z is taken from the radar centre origin
    /// (the server's <c>NearestControlPoint2D</c> only uses XY). Returns <c>false</c> (and leaves
    /// <paramref name="worldPoint"/> default) when the click falls outside the maximized rect or the cached
    /// transform is not usable.
    /// </summary>
    public bool HandleClick(Vector2 panelLocalPos, out NVec3 worldPoint)
    {
        worldPoint = default;
        if (!Clickable || !_clickValid)
            return false;

        // In-rect hit test: the maximized rect is centred on _clickCenter with _clickSize extent (QC ignores clicks
        // outside the radar rectangle).
        Vector2 half = _clickSize * 0.5f;
        if (panelLocalPos.X < _clickCenter.X - half.X || panelLocalPos.X > _clickCenter.X + half.X ||
            panelLocalPos.Y < _clickCenter.Y - half.Y || panelLocalPos.Y > _clickCenter.Y + half.Y)
            return false;

        // Undo (p - center) and the px-per-unit scale.
        float sx = (panelLocalPos.X - _clickCenter.X) / _clickWorldToPixels;
        float sy = (panelLocalPos.Y - _clickCenter.Y) / _clickWorldToPixels;
        // Undo the v_flipped X mirror (±1, self-inverse) and the screen-Y negate to recover the rotated world delta.
        float rrx = sx * _clickFlipX;
        float rry = -sy;
        // Inverse rotation: the forward rotated by -yawRad, so undo with +yawRad.
        float c = Mathf.Cos(_clickYawRad), s = Mathf.Sin(_clickYawRad);
        float ddx = rrx * c - rry * s;
        float ddy = rrx * s + rry * c;
        float wx = ddx + _clickSelfOrigin.X;
        float wy = ddy + _clickSelfOrigin.Y;
        if (!float.IsFinite(wx) || !float.IsFinite(wy))
            return false;

        // Server NearestControlPoint2D uses only XY; carry the radar-centre Z so the emitted point is well-formed.
        worldPoint = new NVec3(wx, wy, _clickSelfOrigin.Z);
        return true;
    }

    private static bool IsNearWhite(Color c) => c.R > 0.85f && c.G > 0.85f && c.B > 0.85f;

    private static Color WithAlpha(Color c, float a) => new(c.R, c.G, c.B, Mathf.Clamp(a, 0f, 1f));
}
