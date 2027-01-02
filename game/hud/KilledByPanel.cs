using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Hud;

/// <summary>
/// "KILLED BY name" under the middle of the screen while the death camera follows the killer, with the weapon's
/// icon and a stripe in the weapon's colour. In a team game the plate's lower edge has the killer's team colour.
/// </summary>
public partial class KilledByPanel : HudPanel
{
    private static readonly Color Crimson = new(1f, 0.16f, 0.2f);

    private string _name = "", _weaponLine = "", _country = "";
    private Texture2D? _icon;
    private Color _accent = Crimson;
    private Color _edge = Crimson;
    private float _shown, _drawn;
    private bool _dirty;

    /// <summary>How visible the banner is, 0 to 1.</summary>
    public float Shown
    {
        get => _shown;
        set
        {
            if (_shown == value) return;
            _shown = value;
            _dirty = true;
        }
    }

    public static void RegisterDefaults(VortexArena.Engine.Simulation.CvarService c) =>
        c.Register("hud_panel_killedby_country", "0", VortexArena.Common.Services.CvarFlags.Save,
            "the country of whoever killed you, if they chose to show one: 0 = do not show it, 1 = flag before the name, 2 = large flag at the end of the plate, 3 = its name after the weapon");

    /// <param name="country">The country the killer chose to show, or "".</param>
    /// <param name="name">May hold colour codes.</param>
    /// <param name="team">The killer's team, 0 when there are none.</param>
    public void SetKiller(string name, Weapon? weapon, int team, string country = "")
    {
        _name = name;
        _country = country;
        _weaponLine = weapon is null ? "" : string.IsNullOrEmpty(weapon.DisplayName) ? weapon.NetName : weapon.DisplayName;
        _icon = weapon is null ? null : WeaponHud.Icon(weapon);
        _accent = weapon is null ? Crimson : WeaponHud.ColorOf(weapon);
        _edge = team != 0 && HudDock.TryTeamRgb(team, out Color colour) ? colour : _accent;
        _dirty = true;
    }

    public override bool NeedsRedraw()
    {
        if (!_dirty) return false;
        _dirty = false;
        return _shown > 0f || _drawn > 0f;
    }

    protected override void DrawPanel()
    {
        _drawn = _shown;
        float alpha = _shown * Math.Clamp(LiveFgAlpha, 0f, 1f);
        if (alpha <= 0.01f || _name.Length == 0 || Size.X < 8f || Size.Y < 8f)
            return;

        float h = Size.Y;
        int captionSize = Math.Max(8, (int)(h * 0.22f));
        int nameSize = Math.Max(10, (int)(h * 0.42f));
        int weaponSize = Math.Max(8, (int)(h * 0.19f));

        int look = _country.Length == 0 ? 0 : (int)MenuState.Cvars.GetFloat("hud_panel_killedby_country");
        string weaponLine = look != 3 ? _weaponLine
            : (_weaponLine.Length > 0 ? _weaponLine + "  ·  " : "") + Localization.Tr(Countries.NameOf(_country));

        BeginBoldFont();
        List<HudText.Run> runs = HudText.Parse(_name, new Color(1f, 1f, 1f, alpha));
        float nameWidth = WidthOf(runs, nameSize);
        float pad = h * 0.16f, icon = _icon is null ? 0f : h * 0.62f, gap = _icon is null ? 0f : h * 0.14f;
        float small = look == 1 ? CountryFlag.Width(nameSize * 0.72f) + nameSize * 0.3f : 0f;
        float large = look == 2 ? CountryFlag.Width(h * 0.56f) + gap + pad : 0f;
        float room = Size.X - pad * 2f - icon - gap - small - large;
        if (nameWidth > room && room > 0f)
        {
            nameSize = Math.Max(8, (int)(nameSize * room / nameWidth));
            nameWidth = WidthOf(runs, nameSize);
        }
        const string caption = "KILLED BY";
        float text = Math.Max(nameWidth + small, MeasureText(caption, captionSize));
        EndBoldFont();
        text = Math.Max(text, MeasureText(weaponLine, weaponSize));
        float width = text + pad * 2f + icon + gap + large;
        float left = (Size.X - width) * 0.5f;

        float stripe = Math.Max(2f, h * 0.035f);
        DrawRect(new Rect2(left, 0f, width, h), new Color(0.03f, 0.03f, 0.05f, 0.62f * alpha));
        DrawRect(new Rect2(left, 0f, stripe, h), new Color(_accent, alpha));
        DrawRect(new Rect2(left, h - stripe, width, stripe), new Color(_edge, 0.85f * alpha));
        if (_icon is not null && _icon.GetWidth() > 0 && _icon.GetHeight() > 0)
        {
            float aspect = (float)_icon.GetWidth() / _icon.GetHeight();
            var size = aspect >= 1f ? new Vector2(icon, icon / aspect) : new Vector2(icon * aspect, icon);
            DrawTextureRect(_icon, new Rect2(new Vector2(left + pad + (icon - size.X) * 0.5f, (h - size.Y) * 0.5f), size),
                false, new Color(1f, 1f, 1f, alpha));
        }

        float x = left + pad + icon + gap;
        float block = captionSize + nameSize + (weaponLine.Length > 0 ? weaponSize : 0);
        if (look == 2) CountryFlag.Draw(this, _country, left + width - pad - CountryFlag.Width(h * 0.56f), (h - stripe) * 0.5f, h * 0.56f, alpha);
        float y = (h - stripe - block) * 0.5f;
        BeginBoldFont();
        DrawText(new Vector2(x, y), caption, new Color(Crimson, alpha), captionSize);
        y += captionSize;
        if (look == 1) CountryFlag.Draw(this, _country, x, y + nameSize * 0.5f, nameSize * 0.72f, alpha);
        float at = x + small;
        foreach (HudText.Run run in runs)
        {
            DrawText(new Vector2(at, y), run.Text, run.Color, nameSize);
            at += MeasureText(run.Text, nameSize);
        }
        EndBoldFont();
        if (weaponLine.Length > 0)
            DrawText(new Vector2(x, y + nameSize), weaponLine, new Color(_accent.Lerp(Colors.White, 0.35f), alpha), weaponSize);
    }

    private static float WidthOf(List<HudText.Run> runs, int size)
    {
        float width = 0f;
        foreach (HudText.Run run in runs) width += MeasureText(run.Text, size);
        return width;
    }
}
