using System;
using System.Globalization;
using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Hud;

/// <summary>
/// Pure Godot-free HUD team color resolution — port of Xonotic's <c>myteamcolors</c> (<c>hud.qc</c>) and
/// <c>HUD_Panel_GetColor</c> / <c>HUD_Panel_GetColorTeam</c> (<c>hud.qh</c>). Kept in <c>VortexArena.Engine</c>
/// so headless tests verify team palette mapping, per-panel/global <c>bg_color_team</c> inheritance, team
/// switching, spectator/observer neutrality, and FFA resets directly.
/// </summary>
public static class HudTeamColor
{
    /// <summary>Default luma panel background RGB (<c>hud_panel_bg_color "0 0.14 0.25"</c>).</summary>
    public static readonly Vector3 DefaultPanelBgRgb = new(0f, 0.14f, 0.25f);

    /// <summary>
    /// Map a canonical team ID (<see cref="Teams.Red"/>=4, <see cref="Teams.Blue"/>=13,
    /// <see cref="Teams.Yellow"/>=12, <see cref="Teams.Pink"/>=9) to Xonotic's HUD <c>myteamcolors</c>
    /// (<c>colormapPaletteColor(myteam, true)</c>). Returns <c>false</c> for <see cref="Teams.None"/>,
    /// spectators, or unknown values so non-team players never receive a bogus tint.
    /// </summary>
    public static bool TryTeamRgb(int team, out Vector3 rgb)
    {
        switch (team)
        {
            case Teams.Red:
                rgb = new Vector3(1f, 0f, 0f);
                return true;
            case Teams.Blue:
                rgb = new Vector3(0f, 1f / 3f, 1f);
                return true;
            case Teams.Yellow:
                rgb = new Vector3(1f, 1f, 0f);
                return true;
            case Teams.Pink:
                rgb = new Vector3(1f, 0f, 1f);
                return true;
            default:
                rgb = Vector3.One;
                return false;
        }
    }

    /// <summary>
    /// Resolve the local player's HUD team color (<c>myteamcolors</c>). Returns <c>null</c> in non-team modes,
    /// when free-fly observing, or when <paramref name="teamId"/> is not one of the four real teams.
    /// </summary>
    public static Vector3? ResolveLocalTeamColor(bool teamplay, bool observing, int teamId)
    {
        if (!teamplay || observing)
            return null;
        return TryTeamRgb(teamId, out Vector3 rgb) ? rgb : null;
    }

    /// <summary>
    /// Resolve a HUD panel's background RGB using Xonotic's <c>HUD_Panel_GetColor</c> +
    /// <c>HUD_Panel_GetColorTeam</c> rules:
    /// <list type="number">
    ///   <item>Base color comes from <paramref name="panelBgColor"/>, inheriting <paramref name="globalBgColor"/>
    ///         when blank. Supports <c>"shirt"</c>, <c>"pants"</c>, <c>"team"</c>, or an <c>"r g b"</c> triple.</item>
    ///   <item>Team factor comes from <paramref name="panelBgColorTeam"/>, inheriting
    ///         <paramref name="globalBgColorTeam"/> when blank (<c>"0"</c> explicitly disables team coloring).</item>
    ///   <item>In configure mode with <paramref name="configureTeamColorForced"/> and a positive team factor,
    ///         applies Xonotic's red test tint (<c>'1 0 0' * factor</c>).</item>
    ///   <item>Otherwise, when <paramref name="localTeamColor"/> is present and the team factor is positive,
    ///         tints the panel to <c>clamp(localTeamColor * factor, 0, 1)</c>.</item>
    /// </list>
    /// </summary>
    public static Vector3 ResolvePanelBgColor(
        string? panelBgColor,
        string? globalBgColor,
        string? panelBgColorTeam,
        string? globalBgColorTeam,
        Vector3? localTeamColor,
        Vector3? localShirtColor,
        Vector3? localPantsColor,
        bool configuring,
        bool configureTeamColorForced,
        Vector3? defaultBgColor = null)
    {
        Vector3 fallback = defaultBgColor ?? DefaultPanelBgRgb;
        Vector3 bgCol = ResolveBaseBgColor(panelBgColor, globalBgColor, localTeamColor, localShirtColor, localPantsColor, fallback);

        float teamFactor = ResolveTeamColorFactor(panelBgColorTeam, globalBgColorTeam);
        if (teamFactor > 0f && float.IsFinite(teamFactor))
        {
            if (configuring && configureTeamColorForced)
            {
                return new Vector3(Math.Clamp(teamFactor, 0f, 1f), 0f, 0f);
            }
            if (localTeamColor is { } tc)
            {
                return new Vector3(
                    Math.Clamp(tc.X * teamFactor, 0f, 1f),
                    Math.Clamp(tc.Y * teamFactor, 0f, 1f),
                    Math.Clamp(tc.Z * teamFactor, 0f, 1f));
            }
        }

        return bgCol;
    }

    /// <summary>
    /// Resolve the HUD dock tint RGB from <c>hud_dock_color</c> and <c>hud_dock_color_team</c>.
    /// </summary>
    public static Vector3 ResolveDockColor(
        string? dockColor,
        float dockColorTeam,
        Vector3? localTeamColor,
        Vector3? localShirtColor = null,
        Vector3? localPantsColor = null)
    {
        if (localTeamColor is { } tc && dockColorTeam > 0f && float.IsFinite(dockColorTeam))
        {
            return new Vector3(
                Math.Clamp(tc.X * dockColorTeam, 0f, 1f),
                Math.Clamp(tc.Y * dockColorTeam, 0f, 1f),
                Math.Clamp(tc.Z * dockColorTeam, 0f, 1f));
        }

        string trimmed = (dockColor ?? string.Empty).Trim();
        if (trimmed == "team" && localTeamColor is { } team) return team;
        if (trimmed == "shirt" && localShirtColor is { } shirt) return shirt;
        if (trimmed == "pants" && localPantsColor is { } pants) return pants;
        return TryParseRgb(trimmed, out Vector3 parsed) ? parsed : Vector3.Zero;
    }

    /// <summary>Resolve per-panel <c>bg_color_team</c> falling back to global <c>hud_panel_bg_color_team</c>.</summary>
    public static float ResolveTeamColorFactor(string? panelBgColorTeam, string? globalBgColorTeam)
    {
        string raw = string.IsNullOrWhiteSpace(panelBgColorTeam)
            ? (globalBgColorTeam ?? string.Empty)
            : panelBgColorTeam;
        if (string.IsNullOrWhiteSpace(raw))
            return 0f;
        return float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
            ? v
            : 0f;
    }

    private static Vector3 ResolveBaseBgColor(
        string? panelBgColor,
        string? globalBgColor,
        Vector3? localTeamColor,
        Vector3? localShirtColor,
        Vector3? localPantsColor,
        Vector3 fallback)
    {
        if (TryResolveColorToken(panelBgColor, localTeamColor, localShirtColor, localPantsColor, out Vector3 panelCol))
            return panelCol;
        if (TryResolveColorToken(globalBgColor, localTeamColor, localShirtColor, localPantsColor, out Vector3 globalCol))
            return globalCol;
        return fallback;
    }

    private static bool TryResolveColorToken(
        string? raw,
        Vector3? localTeamColor,
        Vector3? localShirtColor,
        Vector3? localPantsColor,
        out Vector3 color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim();
        if (trimmed == "shirt")
        {
            if (localShirtColor is { } shirt) { color = shirt; return true; }
            return false;
        }
        if (trimmed == "pants")
        {
            if (localPantsColor is { } pants) { color = pants; return true; }
            return false;
        }
        if (trimmed == "team")
        {
            if (localTeamColor is { } team) { color = team; return true; }
            return false;
        }
        return TryParseRgb(trimmed, out color);
    }

    /// <summary>Parse a space-separated <c>"r g b"</c> (0..1) triple.</summary>
    public static bool TryParseRgb(string? s, out Vector3 rgb)
    {
        rgb = default;
        if (string.IsNullOrWhiteSpace(s))
            return false;
        string[] p = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 3)
            return false;
        if (!float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) || !float.IsFinite(r))
            return false;
        if (!float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) || !float.IsFinite(g))
            return false;
        if (!float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b) || !float.IsFinite(b))
            return false;
        rgb = new Vector3(r, g, b);
        return true;
    }
}
