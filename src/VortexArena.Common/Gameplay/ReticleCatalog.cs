using System;
using System.Collections.Generic;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Canonical list of full-screen 2D zoom reticle and screen-overlay art paths that must be preloaded and
/// GPU-uploaded behind the loading screen so the very first Vortex zoom (or generic <c>+zoom</c> / damage
/// flash) never decodes and uploads a 2048x2048 RGBA PNG synchronously on the main frame thread.
/// </summary>
public static class ReticleCatalog
{
    /// <summary>Generic <c>+zoom</c> scope reticle (QC <c>crosshair.qc DrawReticle</c>).</summary>
    public const string GenericReticlePath = "gfx/reticle_normal";

    /// <summary>Weapon scope reticle shared by Vortex, OK Nex, and Vaporizer (<c>w_reticle</c>).</summary>
    public const string WeaponScopeReticlePath = "gfx/reticle_nex";

    /// <summary>Full-screen damage blood splatter overlay (<c>ViewEffects</c>).</summary>
    public const string BloodOverlayPath = "gfx/blood";

    /// <summary>Return the generic zoom reticle, the built-in weapon scope reticle, plus every distinct
    /// <see cref="Weapon.Reticle"/> declared by <see cref="Weapons.All"/>.</summary>
    public static IReadOnlyList<string> CollectReticleTexturePaths()
        => CollectReticleTexturePaths(Weapons.All);

    /// <summary>Testable overload accepting an explicit weapon roster.</summary>
    public static IReadOnlyList<string> CollectReticleTexturePaths(IEnumerable<Weapon> weapons)
    {
        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (seen.Add(GenericReticlePath))
            result.Add(GenericReticlePath);
        if (seen.Add(WeaponScopeReticlePath))
            result.Add(WeaponScopeReticlePath);

        if (weapons is not null)
        {
            foreach (Weapon w in weapons)
            {
                if (w?.Reticle is { Length: > 0 } reticle && seen.Add(reticle))
                    result.Add(reticle);
            }
        }
        return result;
    }

    /// <summary>Return all zoom reticle paths plus screen-overlay art (<c>gfx/blood</c>) to prewarm behind
    /// the loading screen.</summary>
    public static IReadOnlyList<string> CollectOverlayPrewarmPaths()
        => CollectOverlayPrewarmPaths(Weapons.All);

    /// <summary>Testable overload accepting an explicit weapon roster.</summary>
    public static IReadOnlyList<string> CollectOverlayPrewarmPaths(IEnumerable<Weapon> weapons)
    {
        var reticles = CollectReticleTexturePaths(weapons);
        var result = new List<string>(reticles.Count + 1);
        result.AddRange(reticles);
        bool hasBlood = false;
        for (int i = 0; i < result.Count; i++)
        {
            if (string.Equals(result[i], BloodOverlayPath, StringComparison.OrdinalIgnoreCase))
            {
                hasBlood = true;
                break;
            }
        }
        if (!hasBlood)
            result.Add(BloodOverlayPath);
        return result;
    }
}
