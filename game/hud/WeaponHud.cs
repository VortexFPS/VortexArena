using System.Reflection;
using Godot;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Hud;

/// <summary>
/// Presentation-side helpers that bridge a sim-side <see cref="Weapon"/> descriptor to the HUD's art and
/// per-weapon attributes — the modernized stand-in for the bits of QuakeC's weapon HUD code that read
/// <c>it.model2</c> (the weapon icon), <c>wep.ammo_type</c> and the per-weapon crosshair cvars
/// (Base/.../qcsrc/client/hud/panel/weapons.qc + crosshair.qc).
///
/// Two impedance mismatches are resolved here, both because the panels live in <c>game/hud</c> and may
/// only consult the sim through its public surface:
///   * The base <see cref="Weapon"/> exposes no <c>ammo_type</c> / <c>charge</c> field — those live on the
///     concrete subclasses (e.g. <c>Vortex.AmmoType</c>, <c>Vortex.Cvars.Charge</c>). We read them
///     reflectively (they're plain public fields) and cache nothing mutable, so the panels stay sim-agnostic.
///   * The QC weapon "icon" (<c>model2</c>, the <c>g_*.md3</c> pickup model) has no PNG yet in this port,
///     so <see cref="IconPath"/> derives the conventional Xonotic HUD icon path from the weapon NetName and
///     <see cref="TextureCache"/> resolves it (returning null until the art lands → colored-box fallback).
/// </summary>
public static class WeaponHud
{
    /// <summary>The HUD skin whose art is preferred (QC <c>hud_skin</c>). The default-skin art is the fallback.</summary>
    public static string HudSkin { get; set; } = "luma";

    /// <summary>
    /// Candidate texture paths for a weapon's HUD icon (QC <c>model2</c> = <c>gfx/hud/&lt;skin&gt;/weapon&lt;icon&gt;</c>),
    /// best-first. The bare (extension-agnostic) names resolve from the mounted game data via
    /// <see cref="TextureCache"/>'s VFS resolver — the REAL Xonotic weapon icons; a <c>res://</c> project
    /// override and the colored-box fallback follow. The icon suffix is the weapon's Xonotic art name, which
    /// differs from the NetName for several weapons (see <see cref="IconName"/>).
    /// </summary>
    public static string[] IconPaths(string netName)
    {
        if (string.IsNullOrEmpty(netName)) return System.Array.Empty<string>();
        string icon = IconName(netName);
        return new[]
        {
            $"gfx/hud/{HudSkin}/weapon{icon}",   // VFS: preferred skin
            $"gfx/hud/default/weapon{icon}",     // VFS: default-skin fallback
            $"res://art/hud/weapons/{netName}.png", // project art override
        };
    }

    /// <summary>
    /// Map a weapon NetName to its Xonotic HUD-art icon name (<c>weapon&lt;icon&gt;.tga</c>). Most match the
    /// NetName; the legacy-named ones don't (the art predates several weapon renames) — mortar's icon is
    /// "grenadelauncher", vortex's is "nex", vaporizer's "minstanex", machinegun's "uzi", blaster's "laser",
    /// devastator's "rocketlauncher".
    /// </summary>
    public static string IconName(string netName) => netName switch
    {
        "mortar" => "grenadelauncher",
        "devastator" => "rocketlauncher",
        "vortex" => "nex",
        "vaporizer" => "minstanex",
        "machinegun" => "uzi",
        "blaster" => "laser",
        _ => netName,
    };

    private static string? s_iconCacheSkin;
    private static int s_iconCacheTexGen = -1;
    private static readonly System.Collections.Generic.Dictionary<string, Texture2D?> s_iconCache = new(System.StringComparer.Ordinal);
    private static readonly System.Collections.Generic.Dictionary<System.Type, ResourceType> s_ammoTypeCache = new();
    private static readonly System.Collections.Generic.Dictionary<System.Type, System.Func<Weapon, bool>> s_chargeAccessorCache = new();

    public static void ClearCache()
    {
        s_iconCache.Clear();
        s_iconCacheTexGen = -1;
    }

    /// <summary>Resolve the weapon's HUD icon texture, or null if no art is present yet (QC model2 pic).</summary>
    public static Texture2D? Icon(Weapon w)
    {
        if (w is null || string.IsNullOrEmpty(w.NetName)) return null;
        string skin = !string.IsNullOrEmpty(HudSkin) && HudSkin != "luma"
            ? HudSkin
            : global::VortexArena.Game.Hud.HudSkin.SkinName;
        int gen = TextureCache.Generation;
        if (s_iconCacheTexGen != gen || !string.Equals(s_iconCacheSkin, skin, System.StringComparison.Ordinal))
        {
            s_iconCacheTexGen = gen;
            s_iconCacheSkin = skin;
            s_iconCache.Clear();
        }
        if (s_iconCache.TryGetValue(w.NetName, out Texture2D? cached) && (cached is null || GodotObject.IsInstanceValid(cached)))
            return cached;
        string icon = IconName(w.NetName);
        Texture2D? tex = TextureCache.GetFirst(
            $"gfx/hud/{skin}/weapon{icon}",
            $"gfx/hud/default/weapon{icon}",
            $"res://art/hud/weapons/{w.NetName}.png");
        s_iconCache[w.NetName] = tex;
        return tex;
    }

    /// <summary>
    /// The ammo <see cref="ResourceType"/> a weapon consumes. Reads the concrete weapon's public
    /// <c>AmmoType</c> field (QC <c>wep.ammo_type</c>) once per concrete weapon type and caches the result.
    /// </summary>
    public static ResourceType AmmoType(Weapon w)
    {
        if (w is null) return ResourceType.None;
        System.Type t = w.GetType();
        if (s_ammoTypeCache.TryGetValue(t, out ResourceType cached))
            return cached;
        ResourceType result = ResourceType.None;
        FieldInfo? f = t.GetField("AmmoType", BindingFlags.Public | BindingFlags.Instance);
        if (f is not null && f.FieldType == typeof(ResourceType) && f.GetValue(w) is ResourceType rt)
            result = rt;
        s_ammoTypeCache[t] = result;
        return result;
    }

    /// <summary>
    /// Whether a weapon supports a charge mechanic (QC <c>g_balance_&lt;wep&gt;_charge</c>) — true for the
    /// Vortex/Vaporizer rail family. Caches the field accessor per concrete type and reads the live value so
    /// runtime <c>ConfigureAll()</c> cvar changes take effect immediately.
    /// </summary>
    public static bool IsChargeWeapon(Weapon w)
    {
        if (w is null) return false;
        System.Type t = w.GetType();
        if (!s_chargeAccessorCache.TryGetValue(t, out System.Func<Weapon, bool>? getter))
        {
            getter = BuildChargeAccessor(t);
            s_chargeAccessorCache[t] = getter;
        }
        return getter(w);
    }

    private static System.Func<Weapon, bool> BuildChargeAccessor(System.Type t)
    {
        FieldInfo? direct = t.GetField("Charge", BindingFlags.Public | BindingFlags.Instance);
        if (direct is not null && direct.FieldType == typeof(bool))
            return weapon => direct.GetValue(weapon) is bool b && b;

        var nested = new System.Collections.Generic.List<(FieldInfo Block, FieldInfo Charge)>(2);
        foreach (string blockName in new[] { "Cvars", "Primary", "Secondary" })
        {
            FieldInfo? block = t.GetField(blockName, BindingFlags.Public | BindingFlags.Instance);
            if (block is null) continue;
            FieldInfo? charge = block.FieldType.GetField("Charge", BindingFlags.Public | BindingFlags.Instance);
            if (charge is not null && charge.FieldType == typeof(bool))
                nested.Add((block, charge));
        }
        if (nested.Count == 0)
            return static _ => false;
        if (nested.Count == 1)
        {
            (FieldInfo bField, FieldInfo cField) = nested[0];
            return weapon => bField.GetValue(weapon) is { } bv && cField.GetValue(bv) is bool cb && cb;
        }
        (FieldInfo Block, FieldInfo Charge)[] arr = nested.ToArray();
        return weapon =>
        {
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].Block.GetValue(weapon) is { } bv && arr[i].Charge.GetValue(bv) is bool cb && cb)
                    return true;
            return false;
        };
    }

    /// <summary>Convert a weapon's sim-side <see cref="System.Numerics.Vector3"/> color to a Godot color.</summary>
    public static Color ColorOf(Weapon w, float alpha = 1f) =>
        w is null ? new Color(1f, 1f, 1f, alpha) : new Color(w.Color.X, w.Color.Y, w.Color.Z, alpha);
}
