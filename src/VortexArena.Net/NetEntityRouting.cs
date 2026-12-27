using System;

namespace VortexArena.Net;

/// <summary>
/// Pure, Godot-free entity classification and identity resolution shared between
/// <c>ClientEntityView</c> and <c>ClientWorld</c>. Keeps projectile routing strictly bound to
/// <see cref="NetEntityKind.Projectile"/> / verified projectile classnames so map props or generic
/// models whose filenames happen to contain substrings like <c>"arch"</c>, <c>"mine"</c>,
/// <c>"spike"</c>, or <c>"hook"</c> are never hijacked by <c>ProjectileRenderer</c>.
/// </summary>
public static class NetEntityRouting
{
    /// <summary>
    /// Default render classname for each networked <see cref="NetEntityKind"/>.
    /// Every renderable kind receives an explicit non-empty classname so stale identities cannot leak
    /// across slot reuse and generic props cannot fall through to ambiguous substring checks.
    /// </summary>
    public static string DefaultClassNameForKind(NetEntityKind kind) => kind switch
    {
        NetEntityKind.Projectile => "projectile",
        NetEntityKind.Player => "player",
        NetEntityKind.Body => "body",
        NetEntityKind.Item => "item",
        NetEntityKind.Gib => "gib",
        NetEntityKind.Generic => "generic",
        NetEntityKind.ViewModel => "weaponentity",
        NetEntityKind.Nameplate => "nameplate",
        NetEntityKind.NadeOrb => "nade_orb",
        _ => "",
    };

    /// <summary>
    /// True only when <paramref name="className"/> is a verified projectile classname (never inspects
    /// model paths, so map props / crates / arches / pickups are never misrouted into ProjectileRenderer).
    /// </summary>
    public static bool IsProjectileClass(string? className)
    {
        if (string.IsNullOrEmpty(className))
            return false;

        // Explicit non-projectile classes always return false.
        if (className.Equals("generic", StringComparison.OrdinalIgnoreCase)
            || className.Equals("item", StringComparison.OrdinalIgnoreCase)
            || className.Equals("player", StringComparison.OrdinalIgnoreCase)
            || className.Equals("body", StringComparison.OrdinalIgnoreCase)
            || className.Equals("gib", StringComparison.OrdinalIgnoreCase)
            || className.Equals("weaponentity", StringComparison.OrdinalIgnoreCase)
            || className.Equals("nameplate", StringComparison.OrdinalIgnoreCase)
            || className.Equals("nade_orb", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("item_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("misc_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("func_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("prop_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("info_", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase))
            return false;

        if (className.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase))
            return className.StartsWith("weapon_proj", StringComparison.OrdinalIgnoreCase);

        if (className.Equals("projectile", StringComparison.OrdinalIgnoreCase)
            || className.Equals("rocket", StringComparison.OrdinalIgnoreCase)
            || className.Equals("spike", StringComparison.OrdinalIgnoreCase)
            || className.Equals("blasterbolt", StringComparison.OrdinalIgnoreCase)
            || className.Equals("grenade", StringComparison.OrdinalIgnoreCase)
            || className.Equals("electro_bolt", StringComparison.OrdinalIgnoreCase)
            || className.Equals("electro_orb", StringComparison.OrdinalIgnoreCase)
            || className.Equals("electro_orb_chain", StringComparison.OrdinalIgnoreCase)
            || className.Equals("plasma_prim", StringComparison.OrdinalIgnoreCase)
            || className.Equals("missile", StringComparison.OrdinalIgnoreCase)
            || className.Equals("seeker_missile", StringComparison.OrdinalIgnoreCase)
            || className.Equals("seeker_tag", StringComparison.OrdinalIgnoreCase)
            || className.Equals("hlacbolt", StringComparison.OrdinalIgnoreCase)
            || className.Equals("mine", StringComparison.OrdinalIgnoreCase)
            || className.Equals("grapplinghook", StringComparison.OrdinalIgnoreCase)
            || className.Equals("hookbomb", StringComparison.OrdinalIgnoreCase)
            || className.Equals("porto", StringComparison.OrdinalIgnoreCase)
            || className.Equals("okrpc_missile", StringComparison.OrdinalIgnoreCase)
            || className.Equals("ballstealer", StringComparison.OrdinalIgnoreCase)
            || className.Equals("tuba_note", StringComparison.OrdinalIgnoreCase)
            || className.Equals("fireball", StringComparison.OrdinalIgnoreCase)
            || className.Equals("firemine", StringComparison.OrdinalIgnoreCase)
            || className.Equals("nade", StringComparison.OrdinalIgnoreCase)
            || className.Equals("flac", StringComparison.OrdinalIgnoreCase)
            || className.Equals("hagar", StringComparison.OrdinalIgnoreCase)
            || className.Equals("crylink", StringComparison.OrdinalIgnoreCase)
            || className.Equals("arc_bolt", StringComparison.OrdinalIgnoreCase)
            || className.Equals("vaporizer_bolt", StringComparison.OrdinalIgnoreCase)
            || className.Equals("rocketminsta_laser", StringComparison.OrdinalIgnoreCase))
            return true;

        return className.StartsWith("projectile_", StringComparison.OrdinalIgnoreCase)
            || className.EndsWith("_projectile", StringComparison.OrdinalIgnoreCase)
            || className.EndsWith("_bolt", StringComparison.OrdinalIgnoreCase)
            || className.EndsWith("_missile", StringComparison.OrdinalIgnoreCase)
            || className.EndsWith("_rocket", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolve a proxy entity's classname and model path from its snapshot state without retaining stale
    /// strings from a previous tenant of the slot.
    /// </summary>
    public static void ResolveIdentity(
        NetEntityKind kind,
        string? stateModel,
        int modelIndex,
        Func<int, (string ClassName, string Model)>? resolveModelIndex,
        out string className,
        out string model)
    {
        // Always start clean from this snapshot's fields so an empty stateModel clears any prior tenant's string.
        model = stateModel ?? "";
        className = kind == NetEntityKind.Body ? "body" : "";

        if (resolveModelIndex is not null && modelIndex > 0)
        {
            (string resolvedClass, string resolvedModel) = resolveModelIndex(modelIndex);
            if (string.IsNullOrEmpty(model) && !string.IsNullOrEmpty(resolvedModel))
                model = resolvedModel;
            if (kind != NetEntityKind.Body && !string.IsNullOrEmpty(resolvedClass))
            {
                // Never allow a resolved classname to flip an entity across the projectile boundary.
                bool resolvedIsProj = IsProjectileClass(resolvedClass);
                if ((kind == NetEntityKind.Projectile && resolvedIsProj)
                    || (kind != NetEntityKind.Projectile && !resolvedIsProj))
                {
                    className = resolvedClass;
                }
            }
        }

        if (string.IsNullOrEmpty(className))
            className = DefaultClassNameForKind(kind);
    }
}
