using System;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// The soft round billboard that stands in for a glowing thing whose model is missing: an energy bolt, a fireball,
/// a nade orb. It is light, so it is ADDED to what is behind it. A <see cref="Sprite3D"/> has no blend setting of
/// its own and mixes by alpha, which greys what it covers; the material here replaces the sprite's own one and
/// keeps reading <see cref="SpriteBase3D.Modulate"/> (colour and opacity), which the sprite puts in its vertices.
/// </summary>
internal static class GlowSprite
{
    private const int TextureSize = 32;
    private static readonly object s_gate = new();
    private static ImageTexture? s_texture;
    private static StandardMaterial3D? s_material;

    /// <summary>Makes the shared picture and material ahead of the first shot.</summary>
    public static void Warm() => _ = Shared().GetRid();

    public static Sprite3D Create(Color colour, float pixelSize)
    {
        StandardMaterial3D material = Shared();
        return new Sprite3D
        {
            Name = "Glow",
            Texture = s_texture,
            Modulate = colour,
            PixelSize = pixelSize,
            // The sprite's own box is worked out from this; the drawing follows the material.
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = material,
        };
    }

    /// <summary>One material for every sprite: colour and opacity are per sprite, in its vertices.</summary>
    private static StandardMaterial3D Shared()
    {
        lock (s_gate)
        {
            s_texture ??= MakeTexture();
            if (s_material is not null)
                return s_material;
            var material = new StandardMaterial3D
            {
                AlbedoTexture = s_texture,
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BlendMode = BaseMaterial3D.BlendModeEnum.Add,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear,
                BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
                BillboardKeepScale = true,
                // As the material a Sprite3D makes for itself.
                VertexColorUseAsAlbedo = true,
                VertexColorIsSrgb = true,
            };
            return s_material = material;
        }
    }

    /// <summary>White, with the opacity falling off from the centre.</summary>
    private static ImageTexture MakeTexture()
    {
        var rgba = new byte[TextureSize * TextureSize * 4];
        const float c = (TextureSize - 1) * 0.5f;
        int o = 0;
        for (int y = 0; y < TextureSize; y++)
        for (int x = 0; x < TextureSize; x++)
        {
            float dx = (x - c) / c, dy = (y - c) / c;
            float a = Math.Clamp(1f - MathF.Sqrt(dx * dx + dy * dy), 0f, 1f);
            a *= a; // sharpen the core
            rgba[o++] = 255;
            rgba[o++] = 255;
            rgba[o++] = 255;
            rgba[o++] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
        }
        return ImageTexture.CreateFromImage(Image.CreateFromData(TextureSize, TextureSize, false, Image.Format.Rgba8, rgba));
    }
}
