using System.Numerics;

namespace VortexArena.Formats.Sprites;

/// <summary>How a sprite's picture is combined with what is behind it.</summary>
public enum SpriteBlend
{
    /// <summary>Every texel is solid: drawn like a wall, writing depth.</summary>
    Opaque,
    /// <summary>GL_SRC_ALPHA GL_ONE_MINUS_SRC_ALPHA, no depth write.</summary>
    Blend,
    /// <summary>GL_SRC_ALPHA GL_ONE, no depth write.</summary>
    Add,
}

/// <summary>
/// DarkPlaces' choice of a sprite's blending (<c>model_sprite.c</c> Mod_Sprite_SharedSetup and
/// Mod_BuildAliasSkinFromSkinFrame, <c>gl_rmain.c</c> R_GetCurrentTexture). There is no alpha test: a picture
/// with ANY texel that is not fully solid is blended by its whole alpha channel, soft edges included.
/// </summary>
public static class SpriteBlendRules
{
    /// <param name="spriteAdditive">The file says so (a Half-Life "additive" sprite).</param>
    /// <param name="entityAdditive">EF_ADDITIVE or RF_ADDITIVE.</param>
    /// <param name="entityTranslucent">The entity's own alpha is below 1.</param>
    /// <param name="pictureHasAlpha">Some texel's alpha is below 255 (<c>skinframe->hasalpha</c>).</param>
    public static SpriteBlend Classify(bool spriteAdditive, bool entityAdditive, bool entityTranslucent, bool pictureHasAlpha) =>
        spriteAdditive || entityAdditive ? SpriteBlend.Add
        : entityTranslucent || pictureHasAlpha ? SpriteBlend.Blend
        : SpriteBlend.Opaque;

    /// <summary>
    /// The entity's colour and opacity for a sprite's texels. A <c>colormod</c> of zero means "none given", and a
    /// negative channel (the taken-item colour is '-1 -1 -1') is black.
    /// </summary>
    public static Vector4 EntityTint(Vector3 colormod, float alpha)
    {
        Vector3 c = colormod == Vector3.Zero ? Vector3.One : Vector3.Clamp(colormod, Vector3.Zero, new Vector3(8f));
        return new Vector4(c, Math.Clamp(alpha, 0f, 1f));
    }

    /// <summary>
    /// How a sprite turns when the engine's vertex stage does the turning. The label types draw as plain
    /// view-plane sprites, as does a type this game does not know.
    /// </summary>
    public static SpriteFacing FacingOf(SpriteType type) => type switch
    {
        SpriteType.VpParallelUpright => SpriteFacing.UprightViewPlane,
        SpriteType.FacingUpright => SpriteFacing.UprightEye,
        SpriteType.Oriented => SpriteFacing.Entity,
        SpriteType.VpParallelOriented => SpriteFacing.EntityInView,
        SpriteType.Overhead => SpriteFacing.Overhead,
        _ => SpriteFacing.ViewPlane,
    };
}

/// <summary>The orientations of <see cref="SpriteOrientation.Axes"/>, as shader variants.</summary>
public enum SpriteFacing
{
    ViewPlane,
    UprightViewPlane,
    UprightEye,
    Entity,
    EntityInView,
    Overhead,
}
