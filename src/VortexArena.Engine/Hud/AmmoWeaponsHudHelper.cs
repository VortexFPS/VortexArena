using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Hud;

/// <summary>Offhand equipment category displayed alongside primary weapons in <c>WeaponsPanel</c>.</summary>
public enum OffhandKind
{
    Hook = 0,
    Nade = 1,
}

/// <summary>One offhand equipment indicator badge resolved for <c>WeaponsPanel</c>.</summary>
public readonly record struct OffhandBadge(
    OffhandKind Kind,
    string IconName,
    string ShortLabel,
    int Count,
    float ChargeFraction,
    bool Ready,
    int NadeTypeId);

/// <summary>
/// Pure Godot-free selection helpers for <c>AmmoPanel</c> (Fuel visibility, <c>hud_panel_ammo_onlycurrent</c>,
/// <c>hud_panel_ammo_hide_unavailable</c>) and <c>WeaponsPanel</c> (<c>hud_panel_weapons_offhand</c> hook/nade
/// equipment badges). Kept in <c>VortexArena.Engine</c> for headless unit testing.
/// </summary>
public static class AmmoWeaponsHudHelper
{
    /// <summary>Maximum number of ammo pools <see cref="SelectAmmoPools"/> can write (Shells, Bullets, Rockets, Cells, Fuel).</summary>
    public const int MaxAmmoPools = 5;

    /// <summary>
    /// Resolve the ordered list of ammo pools to render in the ammo HUD panel.
    /// <list type="bullet">
    ///   <item>When <paramref name="onlyCurrent"/> is true, writes only <paramref name="currentAmmo"/> (1 entry).</item>
    ///   <item>Otherwise evaluates Shells, Bullets, Rockets, Cells, and includes <see cref="ResourceType.Fuel"/>
    ///         whenever <paramref name="fuel"/> &gt; 0, <paramref name="hasJetpackOrFuelRegen"/> is true, or
    ///         <paramref name="currentAmmo"/> is <see cref="ResourceType.Fuel"/>.</item>
    ///   <item>When <paramref name="hideUnavailable"/> is true (and <paramref name="unlimitedAmmo"/> is false),
    ///         pools with 0 ammo are omitted unless they are the active weapon's pool (or Fuel with Jetpack/FuelRegen).</item>
    /// </list>
    /// </summary>
    public static int SelectAmmoPools(
        int shells,
        int bullets,
        int rockets,
        int cells,
        int fuel,
        ResourceType currentAmmo,
        bool hasJetpackOrFuelRegen,
        bool unlimitedAmmo,
        bool onlyCurrent,
        bool hideUnavailable,
        Span<ResourceType> dest)
    {
        if (dest.Length == 0)
            return 0;

        if (onlyCurrent)
        {
            dest[0] = currentAmmo;
            return 1;
        }

        int n = 0;

        static void TryAdd(
            Span<ResourceType> target,
            ref int count,
            ResourceType res,
            int amount,
            ResourceType cur,
            bool hideUnavail,
            bool unlimited,
            bool forceKeep = false)
        {
            if (count >= target.Length)
                return;
            if (hideUnavail && !unlimited && amount <= 0 && res != cur && !forceKeep)
                return;
            target[count++] = res;
        }

        TryAdd(dest, ref n, ResourceType.Shells, shells, currentAmmo, hideUnavailable, unlimitedAmmo);
        TryAdd(dest, ref n, ResourceType.Bullets, bullets, currentAmmo, hideUnavailable, unlimitedAmmo);
        TryAdd(dest, ref n, ResourceType.Rockets, rockets, currentAmmo, hideUnavailable, unlimitedAmmo);
        TryAdd(dest, ref n, ResourceType.Cells, cells, currentAmmo, hideUnavailable, unlimitedAmmo);

        bool showFuel = fuel > 0 || hasJetpackOrFuelRegen || currentAmmo == ResourceType.Fuel;
        if (showFuel)
            TryAdd(dest, ref n, ResourceType.Fuel, fuel, currentAmmo, hideUnavailable, unlimitedAmmo, forceKeep: hasJetpackOrFuelRegen);

        return n;
    }

    /// <summary>
    /// Resolve the offhand equipment indicators (grappling hook / offhand nades) for the weapons panel.
    /// Populates <paramref name="dest"/> with active offhand badges when <paramref name="offhandEnabled"/> is true.
    /// </summary>
    public static void ResolveOffhandBadges(
        bool offhandEnabled,
        bool offhandHookAvailable,
        bool offhandNadeAvailable,
        int nadeCount,
        float nadeChargeFrac,
        int nadeTypeId,
        List<OffhandBadge> dest)
    {
        dest.Clear();
        if (!offhandEnabled)
            return;

        if (offhandHookAvailable)
        {
            dest.Add(new OffhandBadge(
                OffhandKind.Hook,
                IconName: "weaponhook",
                ShortLabel: "HK",
                Count: 0,
                ChargeFraction: 1f,
                Ready: true,
                NadeTypeId: 0));
        }

        int clampedCount = Math.Max(0, nadeCount);
        float clampedCharge = float.IsFinite(nadeChargeFrac) ? Math.Clamp(nadeChargeFrac, 0f, 1f) : 0f;
        if (offhandNadeAvailable || clampedCount > 0 || clampedCharge > 0f)
        {
            bool ready = clampedCount > 0 || offhandNadeAvailable;
            dest.Add(new OffhandBadge(
                OffhandKind.Nade,
                IconName: "nade_normal",
                ShortLabel: "ND",
                Count: clampedCount,
                ChargeFraction: clampedCharge,
                Ready: ready,
                NadeTypeId: Math.Max(0, nadeTypeId)));
        }
    }
}
