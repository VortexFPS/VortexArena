using System;
using System.IO;
using VortexArena.Formats.Images;
using VortexArena.Formats.Sprites;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Which sprites are see-through, and which way they turn (model_sprite.c, gl_rmain.c).</summary>
public class SpriteBlendTests
{
    [Theory]
    [InlineData(false, false, false, false, SpriteBlend.Opaque)]
    [InlineData(false, false, false, true, SpriteBlend.Blend)]    // the typing bubble: soft edges in the picture
    [InlineData(false, false, true, false, SpriteBlend.Blend)]    // a fading entity
    [InlineData(true, false, false, false, SpriteBlend.Add)]
    [InlineData(false, true, false, true, SpriteBlend.Add)]       // EF_ADDITIVE beats the picture's alpha
    [InlineData(true, false, true, true, SpriteBlend.Add)]
    public void Blend_is_chosen_as_darkplaces_does(bool spriteAdditive, bool entityAdditive, bool translucent, bool pictureAlpha, SpriteBlend expected)
        => Assert.Equal(expected, SpriteBlendRules.Classify(spriteAdditive, entityAdditive, translucent, pictureAlpha));

    [Theory]
    [InlineData(SpriteType.VpParallel, SpriteFacing.ViewPlane)]
    [InlineData(SpriteType.VpParallelUpright, SpriteFacing.UprightViewPlane)]
    [InlineData(SpriteType.FacingUpright, SpriteFacing.UprightEye)]
    [InlineData(SpriteType.Oriented, SpriteFacing.Entity)]
    [InlineData(SpriteType.VpParallelOriented, SpriteFacing.EntityInView)]
    [InlineData(SpriteType.Overhead, SpriteFacing.Overhead)]
    [InlineData(SpriteType.Label, SpriteFacing.ViewPlane)]
    [InlineData((SpriteType)99, SpriteFacing.ViewPlane)]
    public void Facing_follows_the_sprite_type(SpriteType type, SpriteFacing expected)
        => Assert.Equal(expected, SpriteBlendRules.FacingOf(type));

    /// <summary>The bubble over a typing player's head has half-transparent texels, which an alpha test loses.</summary>
    [Fact]
    public void Typing_bubble_is_blended()
    {
        string folder = Path.Combine(TestPaths.CorePk3Dir, "models", "misc");
        string sprite = Path.Combine(folder, "chatbubble.spr"), picture = sprite + "_0.png";
        if (!File.Exists(sprite) || !File.Exists(picture)) return; // game data not present
        SpriteData data = SpriteReader.Read(File.ReadAllBytes(sprite));
        Assert.False(data.Additive);

        byte[] file = File.ReadAllBytes(picture);
        Assert.True(FastPngDecoder.TryDecode(file, file.Length, n => new byte[n], out int w, out int h, out int channels, out byte[]? pixels));
        Assert.Equal(4, channels);
        int soft = 0;
        for (int i = 3; i < w * h * 4; i += 4)
            if (pixels![i] is > 0 and < 255) soft++;
        Assert.True(soft > 0, "no half-transparent texel");
        Assert.Equal(SpriteBlend.Blend, SpriteBlendRules.Classify(data.Additive, false, false, pictureHasAlpha: soft > 0));
    }
}
