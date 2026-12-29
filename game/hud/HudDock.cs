using Godot;
using VortexArena.Engine.Hud;
using VortexArena.Game.Menu;   // MenuState.Cvars — the shared menu/console store
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Hud;

/// <summary>
/// The HUD dock background — port of the dock-draw block in Base/.../qcsrc/client/hud/hud.qc
/// (<c>HUD_Main</c>, the <c>if (autocvar_hud_dock != "" &amp;&amp; autocvar_hud_dock != "0")</c> branch,
/// hud.qc:708-748). When <c>hud_dock</c> names a dock art (anything but "" / "0") the engine draws a
/// full-screen background image (<c>gfx/hud/&lt;skin&gt;/&lt;hud_dock&gt;</c>, falling back to
/// <c>dock_medium</c> then the default skin) tinted by <c>hud_dock_color</c> (or the team color when
/// <c>hud_dock_color_team</c> and teamplay), at <c>hud_dock_alpha * hud_fade_alpha</c>, with NO aspect
/// forcing — it fills the whole viewport.
///
/// This is a standalone <see cref="Control"/> added FIRST (lowest z-order) in <see cref="Hud"/> so it
/// composites behind every panel, exactly as the QC dock is drawn before the panel walk. It self-blanks
/// when the dock is off (the common default <c>hud_dock 0</c>), so it is inert unless the player enables it
/// via the Dock slider / console.
/// </summary>
public partial class HudDock : Control
{
    /// <summary>QC <c>hud_fade_alpha</c>: the global HUD fade the host may dim the whole HUD by. Fed each
    /// frame from <see cref="Hud.HudFadeAlpha"/> so the dock fades with the rest of the HUD.</summary>
    public float HudFadeAlpha { get; set; } = 1f;

    /// <summary>QC <c>myteamcolors</c> (teamplay): the local player's team color, or null when not teamplay /
    /// not on a team. When set and <c>hud_dock_color_team</c> is on, the dock is tinted by it.</summary>
    public Color? TeamColor { get; set; }

    /// <summary>Resolve a canonical <see cref="VortexArena.Common.Gameplay.Teams"/> id (Red=4, Blue=13,
    /// Yellow=12, Pink=9) to Xonotic's HUD <c>myteamcolors</c>. Returns <c>false</c> for neutral/spectator.</summary>
    public static bool TryTeamRgb(int team, out Color color)
    {
        if (HudTeamColor.TryTeamRgb(team, out NVec3 rgb))
        {
            color = new Color(rgb.X, rgb.Y, rgb.Z);
            return true;
        }
        color = new Color(1f, 1f, 1f);
        return false;
    }

    /// <summary>QC <c>myteamcolors</c> (<c>colormapPaletteColor(myteam, true)</c>) for canonical team IDs
    /// (Red=4, Blue=13, Yellow=12, Pink=9). Anything else falls back to white.</summary>
    public static Color TeamRgb(int team) => TryTeamRgb(team, out Color c) ? c : new Color(1f, 1f, 1f);

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore; // the dock never eats input
        // Always cover the full viewport (QC draws at '0 0 0' for vid_conwidth × vid_conheight).
        SetAnchorsPreset(LayoutPreset.FullRect);
        SetProcess(false); // Driven directly by HudManager.TickFrame
    }

    internal SubViewport? CacheViewport;
    private int _dockCvarVer = int.MinValue;
    private bool _wasOn;
    private bool _visibleMirrored = true;
    private string _cvDock = "";
    private string _cvDockColor = "";
    private float _cvDockAlpha;
    private float _cvTeamFactor;
    private string _lastDock = "";
    private string _lastDockColor = "";
    private float _lastDockAlpha = float.NaN;
    private float _lastTeamFactor = float.NaN;
    private float _lastHudFade = float.NaN;
    private Color? _lastTeamColor;

    public new void QueueRedraw()
    {
        base.QueueRedraw();
        HudPanel.NotifyHudDirty();
        if (CacheViewport is { } vp && GodotObject.IsInstanceValid(vp))
            vp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
    }

    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        // Refresh dock cvars ONLY when ChangeVersion advances (0 dictionary lookups per frame even when dock is on).
        int cver = MenuState.Cvars.ChangeVersion;
        if (cver == 0 || cver != _dockCvarVer)
        {
            _dockCvarVer = cver;
            _cvDock = MenuState.Cvars.GetString("hud_dock");
            _cvDockColor = MenuState.Cvars.GetString("hud_dock_color");
            _cvDockAlpha = MenuState.Cvars.GetFloat("hud_dock_alpha");
            _cvTeamFactor = MenuState.Cvars.GetFloat("hud_dock_color_team");
        }

        bool on = !string.IsNullOrWhiteSpace(_cvDock) && _cvDock != "0";
        if (_visibleMirrored != on)
        {
            _visibleMirrored = on;
            Visible = on;
        }
        if (!on)
        {
            if (_wasOn)
            {
                _wasOn = false;
                QueueRedraw();
            }
            return;
        }
        if (!_wasOn || _cvDock != _lastDock || _cvDockColor != _lastDockColor
            || _cvDockAlpha != _lastDockAlpha || _cvTeamFactor != _lastTeamFactor
            || HudFadeAlpha != _lastHudFade || TeamColor != _lastTeamColor)
        {
            _wasOn = true;
            _lastDock = _cvDock;
            _lastDockColor = _cvDockColor;
            _lastDockAlpha = _cvDockAlpha;
            _lastTeamFactor = _cvTeamFactor;
            _lastHudFade = HudFadeAlpha;
            _lastTeamColor = TeamColor;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        string dock = MenuState.Cvars.GetString("hud_dock");
        // QC: hud_dock != "" && hud_dock != "0" — off by default.
        if (string.IsNullOrWhiteSpace(dock) || dock == "0")
            return;

        Vector2 vp = GetViewportRect().Size;
        if (!(vp.X > 0f) || !(vp.Y > 0f))
            return;

        // QC color resolution: team color when teamplay + hud_dock_color_team, else hud_dock_color rgb/literal.
        float teamFactor = MenuState.Cvars.GetFloat("hud_dock_color_team");
        string colStr = MenuState.Cvars.GetString("hud_dock_color");
        NVec3? teamVec = TeamColor is { } tc ? new NVec3(tc.R, tc.G, tc.B) : null;
        NVec3? shirtVec = HudPanel.LocalShirtColor is { } sh ? new NVec3(sh.R, sh.G, sh.B) : null;
        NVec3? pantsVec = HudPanel.LocalPantsColor is { } pa ? new NVec3(pa.R, pa.G, pa.B) : null;
        NVec3 resolved = HudTeamColor.ResolveDockColor(colStr, teamFactor, teamVec, shirtVec, pantsVec);
        Color tint = new(resolved.X, resolved.Y, resolved.Z, 1f);

        float dockAlpha = MenuState.Cvars.GetFloat("hud_dock_alpha");
        if (string.IsNullOrWhiteSpace(MenuState.Cvars.GetString("hud_dock_alpha")))
            dockAlpha = 1f; // unset → QC default 1
        float a = Mathf.Clamp(dockAlpha, 0f, 1f) * Mathf.Clamp(HudFadeAlpha, 0f, 1f);
        if (!(a > 0f) || !float.IsFinite(a))
            return;
        tint.A = a;

        // QC: pic = "gfx/hud/<skin>/<hud_dock>" → fallback "gfx/hud/<skin>/dock_medium" → "gfx/hud/default/dock_medium".
        Texture2D? tex = TextureCache.GetFirst(
            $"gfx/hud/{HudSkin.SkinName}/{dock}",
            $"gfx/hud/{HudSkin.SkinName}/dock_medium",
            "gfx/hud/default/dock_medium");

        var full = new Rect2(Vector2.Zero, vp);
        if (tex is not null)
            DrawTextureRect(tex, full, false, tint); // QC drawpic: full viewport, no aspect forcing
        else
            DrawRect(full, tint); // art missing: a flat tinted backdrop so the dock still reads
    }
}
