using System;
using System.Numerics;

namespace VortexArena.Formats.Materials;

/// <summary>Which of the renderer's ways of tinting one mesh of an item carries a <c>colormod</c>.</summary>
public enum ItemTintChannel
{
    /// <summary>Every surface keeps its own material: shaders take the colour as their <c>colormod</c> uniform,
    /// plain materials get a multiplied copy.</summary>
    PerSurface = 0,
    /// <summary>One plain fill over the whole mesh. The last resort for a dark tint, where a surface's shader
    /// cannot be told the colour.</summary>
    Fill,
}

/// <summary>
/// How an item's tint (client/items/items.qc ItemDraw: <c>colormod = glowmod = cl_ghost_items_color</c> for a taken
/// item, <c>cl_weapon_stay_color</c> for a staying weapon) reaches the renderer. No Godot types.
/// </summary>
public static class ItemTintRules
{
    /// <summary>At or under this in every channel a tint reads as a silhouette, and a plain fill can stand in for a
    /// surface that cannot be tinted. Above it a fill would lose the picture on the surface.</summary>
    public const float SilhouetteMax = 0.5f;

    /// <summary>The factor DarkPlaces ends up drawing with: a negative colour comes out black.</summary>
    public static Vector3 Factor(Vector3 colormod) => Vector3.Max(colormod, Vector3.Zero);

    /// <summary>
    /// The colours a model shader gets for a tint. The fx tints are both the colormod and the glowmod. A buff
    /// relic's colour is its glowmod alone (sv_buffs.qc), so it colours the glow picture and
    /// leaves the relic's body its own colours.
    /// </summary>
    public static (Vector3 Colormod, Vector3 Glowmod) Uniforms(Vector3 colour, bool glowOnly) =>
        (glowOnly ? Vector3.One : Factor(colour), Factor(colour));

    public static bool IsSilhouette(Vector3 colormod)
    {
        Vector3 c = Factor(colormod);
        return MathF.Max(c.X, MathF.Max(c.Y, c.Z)) <= SilhouetteMax;
    }

    /// <summary>
    /// A fill is one opaque-black material for ALL of a mesh's surfaces, so it also paints over the ones that
    /// DarkPlaces never tints. The 25-health item is the plain case: its red glass is "blendfunc filter", which
    /// multiplies what is behind it and ignores both colormod and alpha (<see cref="DpMaterialRules.AllowsColormod"/>).
    /// Filled, the glass became a second black shell over the black body and showed as dark patches. So a mesh
    /// is tinted surface by surface whenever all of them can be.
    /// </summary>
    public static ItemTintChannel ChannelFor(Vector3 colormod, bool everySurfaceTakesColormod) =>
        !everySurfaceTakesColormod && IsSilhouette(colormod) ? ItemTintChannel.Fill : ItemTintChannel.PerSurface;
}
