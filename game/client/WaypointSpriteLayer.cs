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

    public override void _Draw()
    {
        using var scope = FrameProfiler.Scope("hud.waypoints");
        if (Camera is null || Source is null)
            return;
        IReadOnlyList<WaypointNet> list = Source();
        if (list.Count == 0)
            return;

        // QC autocvar_cl_hidewaypoints >= 2 hides ALL in-world waypoints (radar only); == 1 hides only the
        // hideflag&1 "fixed/static" waypoints (Hideable here), keeping team/objective markers.
        int hideWaypoints = (int)CvarF("cl_hidewaypoints", 0f);
        if (hideWaypoints >= 2)
            return;

        Vector2 vp = GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0) return;
        float unit = ShowNamesLayer.PixelsPerVirtualUnit(vp.Y, CvarF("vid_conheight", 600f));
        float panelAlpha = CvarF("hud_panel_fg_alpha", 1f);
        float globalAlpha = CvarF("g_waypointsprite_alpha", 1f) * (1f - CvarF("_menu_alpha", 0f));
        float scale = unit * CvarF("g_waypointsprite_scale", 1f);
        if (globalAlpha <= 0 || scale <= 0) return;
        float iconSize = unit * CvarF("g_waypointsprite_iconsize", 32f);
        float fontSize = unit * CvarF("g_waypointsprite_fontsize", 12f);
        float saturation = CvarF("g_waypointsprite_iconcolor", 0f);
        bool forceText = CvarF("g_waypointsprite_text", 0f) != 0f;
        bool uppercase = CvarF("g_waypointsprite_uppercase", 1f) != 0f;
        bool flipped = CvarF("v_flipped", 0f) != 0f;
        int itemTimes = (int)CvarF("g_waypointsprite_itemstime", 2f);
        float normal = CvarF("g_waypointsprite_normdistance", 512f);
        float distanceExponent = CvarF("g_waypointsprite_distancealphaexponent", 2f);
        float timeExponent = CvarF("g_waypointsprite_timealphaexponent", 1f);
        float Edge(string name) => Math.Clamp(CvarF(name, 0.06f), 0f, 0.49f);
        float l = vp.X * Edge("g_waypointsprite_edgeoffset_left");
        float t = vp.Y * Edge("g_waypointsprite_edgeoffset_top");
        float r = vp.X * (1f - Edge("g_waypointsprite_edgeoffset_right"));
        float b = vp.Y * (1f - Edge("g_waypointsprite_edgeoffset_bottom"));

        // QC WaypointSprite_Load distance/edge/crosshair-fade cvars (xonotic-client.cfg defaults).
        float distFadeAlpha = CvarF("g_waypointsprite_distancefadealpha", 1f);
        float distFadeScale = CvarF("g_waypointsprite_distancefadescale", 0.7f);
        // distancefadedistance = mapsize * g_waypointsprite_distancefadedistancemultiplier (default 0.5).
        float distFadeDist = MapSize * (CvarF("g_waypointsprite_distancefadedistancemultiplier", 0.5f));
        float edgeFadeAlpha = CvarF("g_waypointsprite_edgefadealpha", 0.5f);
        float edgeFadeScale = CvarF("g_waypointsprite_edgefadescale", 1f);
        float edgeFadeDist = unit * CvarF("g_waypointsprite_edgefadedistance", 50f);
        float xhairFadeAlpha = CvarF("g_waypointsprite_crosshairfadealpha", 0.25f);
        float xhairFadeScale = CvarF("g_waypointsprite_crosshairfadescale", 1f);
        float xhairFadeDist = unit * CvarF("g_waypointsprite_crosshairfadedistance", 150f);

        Vector2 ctr = vp * 0.5f;
        NVec2 screen = new(vp.X, vp.Y);
        var cameraTransform = Camera.GetCameraTransform();
        var projection = Camera.GetCameraProjection() * new Projection(cameraTransform.AffineInverse());
        NVec3 camQ = Coords.ToQuake(cameraTransform.Origin);
        // QC waypointsprites.qc Draw_WaypointSprite: "draw_beginBoldFont();" around the sprite's name.
        const int bold = DpText.HudBold;

        foreach (WaypointNet wp in list)
        {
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
            DrawArrow(sp, new Vector2(layout.Inward.X, layout.Inward.Y), col, ws);

            // In QC the faded scale applies to the arrow and bar. Text and icons keep their configured size.
            Texture2D? icon = null;
            if (!forceText && wp.SpriteName == "Weapon" && (uint)wp.Extra < Weapons.Count)
                icon = WeaponHud.Icon(Weapons.ById(wp.Extra));
            else if (!forceText && !string.IsNullOrEmpty(def.Icon))
                icon = TextureCache.GetFirst($"gfx/hud/{HudSkin.SkinName}/{def.Icon}", $"gfx/hud/default/{def.Icon}");
            string txt = def.Text;
            if (icon is null)
            {
                if (wp.Helpme) txt += " needing help!";
                if (uppercase) txt = txt.ToUpperInvariant();
            }
            float width = icon is null ? DpText.Measure(bold, txt, fontSize) : iconSize;
            float height = icon is null ? fontSize : iconSize;
            float boxWidth = wp.Health >= 0f ? MathF.Max(width, 108f * ws) : width;
            NVec2 center = layout.LabelCenter(screen, new(boxWidth, height), ws);
            Vector2 topLeft = new(center.X - width * 0.5f, center.Y - height * 0.5f);
            if (icon is null)
                DpText.Draw(this, bold, topLeft, txt, fontSize, col);
            else
            {
                Color tint = saturation == 0f ? new Color(1f, 1f, 1f, a)
                    : Color.FromHsv(col.H, col.S * saturation, col.V, a);
                DrawTextureRect(icon, new Rect2(topLeft, new Vector2(width, height)), false, tint);
            }
            if (wp.Health >= 0f)
            {
                float barY = layout.Inward.Y > 0f ? topLeft.Y + height + 6f * ws : topLeft.Y - 17f * ws;
                DrawHealthBar(new Vector2(center.X, barY), wp.Health, col, ws, wp.Building);
            }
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

    private void DrawArrow(Vector2 tip, Vector2 inward, Color col, float scale)
    {
        Vector2 axis = inward * scale;
        Vector2 side = new(-axis.Y, axis.X);
        const float border = 1.5f;
        float diagonal = border * MathF.Sqrt(2f);
        Vector2 line = tip + axis * (9f + diagonal);
        Vector2 wing = side * (9f + diagonal);
        DrawColoredPolygon(new[] { tip, line - wing, line + axis * border - wing,
            line + axis * border + wing, line + wing }, new Color(0, 0, 0, col.A));
        DrawColoredPolygon(new[] { tip + axis * diagonal, line - side * 9f, line + side * 9f }, col);
    }

    private void DrawHealthBar(Vector2 top, float fraction, Color col, float scale, bool building)
    {
        float width = 104f * scale, height = 7f * scale, border = 2f * scale;
        float fill = width * Math.Clamp(fraction, 0f, 1f);
        DrawRect(new Rect2(top.X - (width + border) * 0.5f, top.Y + border * 0.5f,
            width + border, height + border), col, filled: false, width: border);
        float left = top.X - (building ? fill : width) * 0.5f;
        DrawRect(new Rect2(left, top.Y + border, fill, height), new Color(col, col.A * 0.5f));
    }

}
