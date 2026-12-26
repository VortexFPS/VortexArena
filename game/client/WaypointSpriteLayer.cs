using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Text;   // DpText: DarkPlaces-accurate text (font slots, baked outline, colour lift)
using VortexArena.Common.Gameplay.Waypoints;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Menu;
using NVec2 = System.Numerics.Vector2;
using NVec4 = System.Numerics.Vector4;
using VortexArena.Game.Hud;   // HudSkin, TextureCache, HudPanel.HudFont
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The 3D in-world waypoint sprites (client draw) — the C# port of QuakeC's <c>Draw_WaypointSprite</c>
/// (common/mutators/mutator/waypoints/waypointsprites.qc). For each networked waypoint
/// (<see cref="ClientNet.Waypoints"/>) it projects the world position through the first-person
/// <see cref="Camera3D"/> (QC <c>project_3d_to_2d</c>) and draws the floating marker: the objective ICON
/// (<c>gfx/hud/&lt;skin&gt;/&lt;icon&gt;</c>) or, when the def has none, its TEXT ("Flag", "Here", "Danger",
/// "… needing help!"); a directional ARROW clamped to the screen edge when the objective is off-screen or
/// behind the camera; an optional HEALTH BAR (Assault objectives / FreezeTag revival / generators); and the
/// lifetime / max-distance / helpme fades + blink. Modeled on <see cref="DamageTextLayer"/> (the existing
/// world→screen overlay). A plain <see cref="Control"/> that never eats input.
/// </summary>
public partial class WaypointSpriteLayer : Control
{
    /// <summary>The host's first-person camera, for projecting world positions to screen (QC project_3d_to_2d).</summary>
    public Camera3D? Camera { get; set; }

    /// <summary>Supplies the live per-frame waypoint list (the host wires this to <c>ClientNet.Waypoints</c>).</summary>
    public Func<IReadOnlyList<WaypointNet>>? Source { get; set; }

    /// <summary>QC <c>waypointsprite_fadedistance = vlen(mi_scale)</c> (the BSP worldspawn extent length), set by
    /// the host from the map bounds. Scales the distance-fade ramp distance. 0 (unset/headless) disables distance-fade.</summary>
    public float MapSize { get; set; }

    public bool Spectator { get; set; }
    public float ServerTime { get; set; }

    // Read the same client store as the HUD editor, even on a listen server.
    private static float CvarF(string name, float fallback)
    {
        var c = MenuState.Cvars;
        float value = string.IsNullOrWhiteSpace(c.GetString(name)) ? fallback : c.GetFloat(name);
        return float.IsFinite(value) ? value : fallback;
    }

    public override void _Ready() => MouseFilter = MouseFilterEnum.Ignore; // QC hud_cursormode off

    private bool _hadWaypoints;

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        bool hasAny = Camera is not null && Source is not null && Source().Count > 0;
        if (!hasAny)
        {
            if (_hadWaypoints)
            {
                _hadWaypoints = false;
                QueueRedraw();
            }
            return;
        }
        _hadWaypoints = true;
        QueueRedraw();
    }

    // Cached cvars refreshed only on MenuState.Cvars.ChangeVersion (eliminates 27 dictionary/parse lookups/frame).
    private int _wpCvarVer = int.MinValue;
    private int _cvHideWaypoints;
    private float _cvVidConHeight = 600f;
    private float _cvPanelAlpha = 1f;
    private float _cvGlobalAlpha = 1f;
    private float _cvScale = 1f;
    private float _cvIconSize = 32f;
    private float _cvFontSize = 12f;
    private float _cvSaturation;
    private bool _cvForceText;
    private bool _cvUppercase = true;
    private bool _cvFlipped;
    private int _cvItemTimes = 2;
    private float _cvNormalDist = 512f;
    private float _cvDistExp = 2f;
    private float _cvTimeExp = 1f;
    private float _cvEdgeL = 0.06f, _cvEdgeT = 0.06f, _cvEdgeR = 0.06f, _cvEdgeB = 0.06f;
    private float _cvDistFadeAlpha = 1f, _cvDistFadeScale = 0.7f, _cvDistFadeMult = 0.5f;
    private float _cvEdgeFadeAlpha = 0.5f, _cvEdgeFadeScale = 1f, _cvEdgeFadeDist = 50f;
    private float _cvXhairFadeAlpha = 0.25f, _cvXhairFadeScale = 1f, _cvXhairFadeDist = 150f;

    // Reusable batched arrow geometry + per-frame draw item list (collapses 2*N DrawColoredPolygon + interleaved
    // icon/text/bar draws into 4 flat passes: 1 arrow triangle batch + 1 atlas draw + 1 bar draw + 1 text draw).
    private readonly record struct WaypointDrawItem(
        Vector2 Tip, Vector2 Inward, Color Col, float Scale,
        Texture2D? Icon, Color IconTint, string Text,
        Vector2 TopLeft, float Width, float Height,
        float Health, bool Building, Vector2 BarPos);
    private readonly List<WaypointDrawItem> _drawItems = new(16);
    private readonly List<Vector2> _arrowVerts = new(128);
    private readonly List<Color> _arrowCols = new(128);
    private readonly List<int> _arrowIdx = new(192);
    private string? _cachedIconSkin;
    private readonly Dictionary<string, Texture2D?> _iconCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Text, bool Helpme, bool Upper), string> _labelCache = new();

    private void RefreshCvars()
    {
        int ver = MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _wpCvarVer)
            return;
        _wpCvarVer = ver;
        _cvHideWaypoints = (int)CvarF("cl_hidewaypoints", 0f);
        _cvVidConHeight = CvarF("vid_conheight", 600f);
        _cvPanelAlpha = CvarF("hud_panel_fg_alpha", 1f);
        _cvGlobalAlpha = CvarF("g_waypointsprite_alpha", 1f) * (1f - CvarF("_menu_alpha", 0f));
        _cvScale = CvarF("g_waypointsprite_scale", 1f);
        _cvIconSize = CvarF("g_waypointsprite_iconsize", 32f);
        _cvFontSize = CvarF("g_waypointsprite_fontsize", 12f);
        _cvSaturation = CvarF("g_waypointsprite_iconcolor", 0f);
        _cvForceText = CvarF("g_waypointsprite_text", 0f) != 0f;
        _cvUppercase = CvarF("g_waypointsprite_uppercase", 1f) != 0f;
        _cvFlipped = CvarF("v_flipped", 0f) != 0f;
        _cvItemTimes = (int)CvarF("g_waypointsprite_itemstime", 2f);
        _cvNormalDist = CvarF("g_waypointsprite_normdistance", 512f);
        _cvDistExp = CvarF("g_waypointsprite_distancealphaexponent", 2f);
        _cvTimeExp = CvarF("g_waypointsprite_timealphaexponent", 1f);
        _cvEdgeL = Math.Clamp(CvarF("g_waypointsprite_edgeoffset_left", 0.06f), 0f, 0.49f);
        _cvEdgeT = Math.Clamp(CvarF("g_waypointsprite_edgeoffset_top", 0.06f), 0f, 0.49f);
        _cvEdgeR = Math.Clamp(CvarF("g_waypointsprite_edgeoffset_right", 0.06f), 0f, 0.49f);
        _cvEdgeB = Math.Clamp(CvarF("g_waypointsprite_edgeoffset_bottom", 0.06f), 0f, 0.49f);
        _cvDistFadeAlpha = CvarF("g_waypointsprite_distancefadealpha", 1f);
        _cvDistFadeScale = CvarF("g_waypointsprite_distancefadescale", 0.7f);
        _cvDistFadeMult = CvarF("g_waypointsprite_distancefadedistancemultiplier", 0.5f);
        _cvEdgeFadeAlpha = CvarF("g_waypointsprite_edgefadealpha", 0.5f);
        _cvEdgeFadeScale = CvarF("g_waypointsprite_edgefadescale", 1f);
        _cvEdgeFadeDist = CvarF("g_waypointsprite_edgefadedistance", 50f);
        _cvXhairFadeAlpha = CvarF("g_waypointsprite_crosshairfadealpha", 0.25f);
        _cvXhairFadeScale = CvarF("g_waypointsprite_crosshairfadescale", 1f);
        _cvXhairFadeDist = CvarF("g_waypointsprite_crosshairfadedistance", 150f);
    }

    private Texture2D? ResolveCachedIcon(string iconName)
    {
        string skin = HudSkin.SkinName;
        if (!string.Equals(_cachedIconSkin, skin, StringComparison.Ordinal))
        {
            _cachedIconSkin = skin;
            _iconCache.Clear();
        }
        if (_iconCache.TryGetValue(iconName, out Texture2D? cached) && (cached is null || GodotObject.IsInstanceValid(cached)))
            return cached;
        Texture2D? tex = TextureCache.GetFirst($"gfx/hud/{skin}/{iconName}", $"gfx/hud/default/{iconName}");
        _iconCache[iconName] = tex;
        return tex;
    }

    private string FormatLabel(string raw, bool helpme, bool uppercase)
    {
        if (!helpme && !uppercase)
            return raw;
        var key = (raw, helpme, uppercase);
        if (_labelCache.TryGetValue(key, out string? cached))
            return cached;
        string s = helpme ? raw + " needing help!" : raw;
        if (uppercase) s = s.ToUpperInvariant();
        if (_labelCache.Count < 256)
            _labelCache[key] = s;
        return s;
    }

    private int[] _arrowIdxBuf = System.Array.Empty<int>();
    private Vector2[] _arrowVertsBuf = System.Array.Empty<Vector2>();
    private Color[] _arrowColsBuf = System.Array.Empty<Color>();

    public override void _Draw()
    {
        using var scope = FrameProfiler.Scope("hud.waypoints");
        if (Camera is null || Source is null)
            return;
        IReadOnlyList<WaypointNet> list = Source();
        if (list.Count == 0)
            return;

        RefreshCvars();

        // QC autocvar_cl_hidewaypoints >= 2 hides ALL in-world waypoints (radar only); == 1 hides only the
        // hideflag&1 "fixed/static" waypoints (Hideable here), keeping team/objective markers.
        int hideWaypoints = _cvHideWaypoints;
        if (hideWaypoints >= 2)
            return;

        Vector2 vp = GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0) return;
        float unit = ShowNamesLayer.PixelsPerVirtualUnit(vp.Y, _cvVidConHeight);
        float panelAlpha = _cvPanelAlpha;
        float globalAlpha = _cvGlobalAlpha;
        float scale = unit * _cvScale;
        if (globalAlpha <= 0 || scale <= 0) return;
        float iconSize = unit * _cvIconSize;
        float fontSize = unit * _cvFontSize;
        float saturation = _cvSaturation;
        bool forceText = _cvForceText;
        bool uppercase = _cvUppercase;
        bool flipped = _cvFlipped;
        int itemTimes = _cvItemTimes;
        float normal = _cvNormalDist;
        float distanceExponent = _cvDistExp;
        float timeExponent = _cvTimeExp;
        float l = vp.X * _cvEdgeL;
        float t = vp.Y * _cvEdgeT;
        float r = vp.X * (1f - _cvEdgeR);
        float b = vp.Y * (1f - _cvEdgeB);

        // QC WaypointSprite_Load distance/edge/crosshair-fade cvars (xonotic-client.cfg defaults).
        float distFadeAlpha = _cvDistFadeAlpha;
        float distFadeScale = _cvDistFadeScale;
        float distFadeDist = MapSize * _cvDistFadeMult;
        float edgeFadeAlpha = _cvEdgeFadeAlpha;
        float edgeFadeScale = _cvEdgeFadeScale;
        float edgeFadeDist = unit * _cvEdgeFadeDist;
        float xhairFadeAlpha = _cvXhairFadeAlpha;
        float xhairFadeScale = _cvXhairFadeScale;
        float xhairFadeDist = unit * _cvXhairFadeDist;

        Vector2 ctr = vp * 0.5f;
        NVec2 screen = new(vp.X, vp.Y);
        Projection projection = CameraFrustumCache.GetViewProjection(Camera);
        Transform3D cameraTransform = CameraFrustumCache.Valid ? CameraFrustumCache.CameraTransform : Camera.GetCameraTransform();
        NVec3 camQ = Coords.ToQuake(cameraTransform.Origin);
        // QC waypointsprites.qc Draw_WaypointSprite: "draw_beginBoldFont();" around the sprite's name.
        const int bold = DpText.HudBold;

        _drawItems.Clear();
        for (int wi = 0; wi < list.Count; wi++)
        {
            WaypointNet wp = list[wi];
            if (!float.IsFinite(wp.Origin.X) || !float.IsFinite(wp.Origin.Y) || !float.IsFinite(wp.Origin.Z))
                continue;
            if (!wp.ShowInWorld(hideWaypoints, itemTimes, Spectator) || wp.SpriteName.Length == 0)
                continue;
            WaypointDef def = WaypointRegistry.Resolve(wp.SpriteName, wp.Extra);
            float dist = NVec3.Distance(wp.Origin, camQ);
            float a = panelAlpha * MathF.Pow(Math.Clamp(wp.Fade, 0f, 1f), timeExponent)
                * WaypointLayout.DistanceAlpha(dist, wp.MaxDistance, normal, distanceExponent);
            float blinkTime = wp.Health >= 0f ? wp.Health * 10f : ServerTime;
            if (blinkTime - MathF.Floor(blinkTime) > 0.5f)
                a *= wp.Helpme ? 2f : wp.Fading ? 1f : def.Blink;
            if (!float.IsFinite(a) || a <= 0.003f) continue;

            NVec3 rgb = wp.Extra >= 0 ? def.Color : wp.Color;
            if (rgb == NVec3.Zero) rgb = new(1f, 0f, 1f);
            if (a > 1f)
            {
                rgb = Brighten(rgb * a);
                a = 1f;
            }

            Vector3 g = Coords.ToGodot(wp.Origin);
            Vector4 clip = projection * new Vector4(g.X, g.Y, g.Z, 1f);
            if (!clip.IsFinite()) continue;
            var layout = WaypointLayout.Project(new NVec4(clip.X, clip.Y, clip.Z, clip.W),
                screen, new(l, t), new(r, b), flipped);
            Vector2 sp = new(layout.Tip.X, layout.Tip.Y);

            // ---- scale (t) + distance / edge / crosshair fades (QC Draw_WaypointSprite lines 629-643) ----
            float ws = scale;                       // QC: t = waypointsprite_scale (per-sprite scale, faded below)
            a *= globalAlpha;                       // QC: a *= waypointsprite_alpha
            // distance-fade: ramps alpha+scale down as the objective recedes (0 at distancefadedistance).
            if (distFadeDist > 0f)
            {
                float k = Math.Clamp(dist / distFadeDist, 0f, 1f);
                a  *= 1f - (1f - distFadeAlpha) * k;
                ws *= 1f - (1f - distFadeScale) * k;
            }
            // edge-fade: dims the marker as it nears the inset screen edge (edgedistance_min < edgefadedistance).
            float edgeDistMin = MathF.Min(MathF.Min(sp.Y - t, sp.X - l), MathF.Min(r - sp.X, b - sp.Y));
            if (edgeFadeDist > 0f && edgeDistMin < edgeFadeDist)
            {
                float k = 1f - Math.Clamp(edgeDistMin / edgeFadeDist, 0f, 1f);
                a  *= 1f - (1f - edgeFadeAlpha) * k;
                ws *= 1f - (1f - edgeFadeScale) * k;
            }
            // crosshair-fade: dims the marker as it nears the screen center / crosshair.
            float xhairDist = (sp - ctr).Length();
            if (xhairFadeDist > 0f && xhairDist < xhairFadeDist)
            {
                float k = 1f - Math.Clamp(xhairDist / xhairFadeDist, 0f, 1f);
                a  *= 1f - (1f - xhairFadeAlpha) * k;
                ws *= 1f - (1f - xhairFadeScale) * k;
            }
            if (a <= 0.003f)
                continue;
            if (ws <= 0f) continue;

            Color col = new(rgb.X, rgb.Y, rgb.Z, a);

            // In QC the faded scale applies to the arrow and bar. Text and icons keep their configured size.
            Texture2D? icon = null;
            if (!forceText && wp.SpriteName == "Weapon" && (uint)wp.Extra < Weapons.Count)
                icon = WeaponHud.Icon(Weapons.ById(wp.Extra));
            else if (!forceText && !string.IsNullOrEmpty(def.Icon))
                icon = ResolveCachedIcon(def.Icon);
            string txt = icon is null ? FormatLabel(def.Text, wp.Helpme, uppercase) : def.Text;
            float width = icon is null ? DpText.Measure(bold, txt, fontSize) : iconSize;
            float height = icon is null ? fontSize : iconSize;
            float boxWidth = wp.Health >= 0f ? MathF.Max(width, 108f * ws) : width;
            NVec2 center = layout.LabelCenter(screen, new(boxWidth, height), ws);
            Vector2 topLeft = new(center.X - width * 0.5f, center.Y - height * 0.5f);
            Color tint = icon is null
                ? col
                : (saturation == 0f ? new Color(1f, 1f, 1f, a) : Color.FromHsv(col.H, col.S * saturation, col.V, a));
            float barY = layout.Inward.Y > 0f ? topLeft.Y + height + 6f * ws : topLeft.Y - 17f * ws;
            _drawItems.Add(new WaypointDrawItem(
                sp, new Vector2(layout.Inward.X, layout.Inward.Y), col, ws,
                icon, tint, txt, topLeft, width, height,
                wp.Health, wp.Building, new Vector2(center.X, barY)));
        }

        if (_drawItems.Count == 0)
            return;

        // Pass 1: all waypoint arrows merged into ONE CanvasItemAddTriangleArray draw call.
        _arrowVerts.Clear();
        _arrowCols.Clear();
        _arrowIdx.Clear();
        for (int i = 0; i < _drawItems.Count; i++)
        {
            WaypointDrawItem it = _drawItems[i];
            AppendArrow(it.Tip, it.Inward, it.Col, it.Scale);
        }
        int aic = _arrowIdx.Count;
        int avc = _arrowVerts.Count;
        if (aic > 0 && avc > 0)
        {
            if (_arrowIdxBuf.Length != aic) _arrowIdxBuf = new int[aic];
            if (_arrowVertsBuf.Length != avc) _arrowVertsBuf = new Vector2[avc];
            if (_arrowColsBuf.Length != avc) _arrowColsBuf = new Color[avc];
            _arrowIdx.CopyTo(_arrowIdxBuf);
            _arrowVerts.CopyTo(_arrowVertsBuf);
            _arrowCols.CopyTo(_arrowColsBuf);
            RenderingServer.CanvasItemAddTriangleArray(GetCanvasItem(), _arrowIdxBuf, _arrowVertsBuf, _arrowColsBuf);
        }

        // Pass 2: all waypoint icons on HudIconAtlas (1 batched draw call).
        for (int i = 0; i < _drawItems.Count; i++)
        {
            WaypointDrawItem it = _drawItems[i];
            if (it.Icon is not null)
                HudIconAtlas.DrawPic(this, it.Icon, new Rect2(it.TopLeft, new Vector2(it.Width, it.Height)), it.IconTint);
        }

        // Pass 3: all waypoint health bars (batched rect draw).
        for (int i = 0; i < _drawItems.Count; i++)
        {
            WaypointDrawItem it = _drawItems[i];
            if (it.Health >= 0f)
                DrawHealthBar(it.BarPos, it.Health, it.Col, it.Scale, it.Building);
        }

        // Pass 4: all waypoint text labels on LegacyGlyphAtlas (1 batched draw call).
        for (int i = 0; i < _drawItems.Count; i++)
        {
            WaypointDrawItem it = _drawItems[i];
            if (it.Icon is null)
                DpText.Draw(this, bold, it.TopLeft, it.Text, fontSize, it.Col);
        }
    }

    // Redistribute excess brightness during a help flash using the reference luminance weights.
    private static NVec3 Brighten(NVec3 rgb)
    {
        NVec3 weights = new(0.299f, 0.587f, 0.114f);
        for (int i = 0; i < 3; ++i)
        {
            var excess = NVec3.Max(rgb - NVec3.One, NVec3.Zero);
            var room = new NVec3(rgb.X < 1 ? 1 : 0, rgb.Y < 1 ? 1 : 0, rgb.Z < 1 ? 1 : 0);
            rgb = NVec3.Min(rgb, NVec3.One);
            if (excess == NVec3.Zero || room == NVec3.Zero) break;
            rgb += room * (NVec3.Dot(excess, weights) / NVec3.Dot(room, weights));
        }
        return NVec3.Min(rgb, NVec3.One);
    }

    private void AppendArrow(Vector2 tip, Vector2 inward, Color col, float scale)
    {
        Vector2 axis = inward * scale;
        Vector2 side = new(-axis.Y, axis.X);
        const float border = 1.5f;
        const float diagonal = border * 1.41421356f;
        Vector2 line = tip + axis * (9f + diagonal);
        Vector2 wing = side * (9f + diagonal);
        Color borderCol = new(0, 0, 0, col.A);

        int b0 = _arrowVerts.Count;
        _arrowVerts.Add(tip);
        _arrowVerts.Add(line - wing);
        _arrowVerts.Add(line + axis * border - wing);
        _arrowVerts.Add(line + axis * border + wing);
        _arrowVerts.Add(line + wing);
        for (int k = 0; k < 5; k++) _arrowCols.Add(borderCol);
        // Convex pentagon fan (0,1,2), (0,2,3), (0,3,4).
        _arrowIdx.Add(b0); _arrowIdx.Add(b0 + 1); _arrowIdx.Add(b0 + 2);
        _arrowIdx.Add(b0); _arrowIdx.Add(b0 + 2); _arrowIdx.Add(b0 + 3);
        _arrowIdx.Add(b0); _arrowIdx.Add(b0 + 3); _arrowIdx.Add(b0 + 4);

        int f0 = _arrowVerts.Count;
        _arrowVerts.Add(tip + axis * diagonal);
        _arrowVerts.Add(line - side * 9f);
        _arrowVerts.Add(line + side * 9f);
        _arrowCols.Add(col); _arrowCols.Add(col); _arrowCols.Add(col);
        _arrowIdx.Add(f0); _arrowIdx.Add(f0 + 1); _arrowIdx.Add(f0 + 2);
    }

    private void DrawHealthBar(Vector2 top, float fraction, Color col, float scale, bool building)
    {
        float width = 104f * scale, height = 7f * scale, border = 2f * scale;
        float fill = width * Math.Clamp(fraction, 0f, 1f);
        DrawRect(new Rect2(top.X - (width + border) * 0.5f, top.Y + border * 0.5f,
            width + border, height + border), col, filled: false, width: border);
        float left = top.X - (building ? fill : width) * 0.5f;
        HudIconAtlas.DrawSolidRect(this, new Rect2(left, top.Y + border, fill, height), new Color(col, col.A * 0.5f));
    }

}
