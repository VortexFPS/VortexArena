using Godot;
using VortexArena.Decor;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    private static ImageTexture? _weatherAtlas;

    private static ImageTexture WeatherAtlas()
    {
        if (_weatherAtlas is { } atlas) return atlas;
        using var field = Image.CreateFromData(DecorWeather.Size, DecorWeather.Size, false,
            Image.Format.Rgba8, DecorWeather.Generate());
        field.GenerateMipmaps();
        return _weatherAtlas = ImageTexture.CreateFromImage(field);
    }

    // Linear reflectance. Deck and apron stay distinct under the theme's key light.
    // The edge colour belongs to the small return beside a landing, never a full wall.
    private static void BindPalette(ShaderMaterial mat, DecorFinish finish)
    {
        if (finish.Material == DecorMaterialSet.None) return;
        // A district brings its own paint and shares everything else with the theme.
        static Vector3 Own(System.Numerics.Vector3 district, Vector3 theme) =>
            district == default ? theme : new(district.X, district.Y, district.Z);
        (Vector3 Deck, Vector3 Apron, Vector3 Edge) colors = finish.Palette switch
        {
            "dojo" => (new(.091f,.112f,.14f), new(.51f,.029f,.012f), new(.97f,.56f,.13f)),
            "canopy_lab" => (new(.09f,.114f,.121f), new(.56f,.218f,.091f), new(.97f,.76f,.45f)),
            "jungle_ruin" => (new(.13f,.16f,.095f), new(.023f,.23f,.18f), new(.83f,.51f,.14f)),
            "brassworks" or "deco_tower" => (new(.071f,.089f,.122f), new(.025f,.153f,.182f), new(.95f,.49f,.11f)),
            "foundry" or "undercity" => (new(.105f,.125f,.15f), new(.08f,.122f,.17f), new(1,.23f,.029f)),
            "installation" => (new(.06f,.076f,.097f), new(.61f,.025f,.023f), new(.83f,.93f,1)),
            "orbital_station" => (new(.19f,.25f,.32f), new(.013f,.072f,.32f), new(1,.36f,.03f)),
            "tideglass" or "salt_palace" => (new(.29f,.32f,.34f), new(.016f,.245f,.31f), new(.88f,.58f,.31f)),
            "elder_runic" or "stone_keep" => (new(.121f,.14f,.17f), new(.10f,.045f,.048f), new(.53f,.31f,.12f)),
            "cathedral" => (new(.213f,.115f,.064f), new(.21f,.02f,.06f), new(.72f,.4f,.13f)),
            "hive" => (new(.117f,.093f,.15f), new(.23f,.051f,.079f), new(.89f,.31f,.13f)),
            "frozen_keep" => (new(.25f,.39f,.49f), new(.054f,.098f,.21f), new(.49f,.79f,.97f)),
            "sun_temple" => (new(.258f,.208f,.165f), new(.027f,.124f,.139f), new(.768f,.412f,.099f)),
            "infernal" => (new(.095f,.082f,.084f), new(.34f,.053f,.014f), new(.97f,.33f,.049f)),
            _ => (new(.075f,.092f,.145f), new(.084f,.042f,.206f), new(.27f,.87f,.97f)),
        };
        // Each recipe selects a substrate, paint treatment and exposure to water.
        // The first three values are the weights of fracture, oxidation and pooling.
        (Vector3 Wall, Vector3 Weather, int Style) mix = finish.Palette switch
        {
            "dojo" => (new(.84f,.60f,.41f), new(.42f,.04f,.28f),1),
            "canopy_lab" or "jungle_ruin" => (new(.75f,.584f,.39f), new(.63f,.28f,1),2),
            "cathedral" => (new(.22f,.172f,.245f), new(.97f,.22f,.34f),3),
            "foundry" or "brassworks" or "undercity" => (new(.47f,.51f,.49f), new(.06f,1,.89f),4),
            "hive" => (new(.213f,.087f,.129f), new(.82f,.18f,.74f),5),
            "installation" or "orbital_station" => (new(.69f,.71f,.73f), new(.013f,.13f,.07f),6),
            "stone_keep" or "infernal" or "elder_runic" => (new(.38f,.211f,.13f), new(1,.53f,.09f),7),
            "sun_temple" or "deco_tower" => (new(.74f,.56f,.345f), new(.73f,.14f,.09f),8),
            _ => (new(0,0,0),new(.25f,.18f,.25f),0)
        };
        mat.SetShaderParameter("weather_atlas", WeatherAtlas());
        mat.SetShaderParameter("weather_amount", mix.Weather * finish.Wear);
        mat.SetShaderParameter("wall_pigment", Own(finish.Wall, mix.Wall));
        mat.SetShaderParameter("order_rail", finish.Rail);
        mat.SetShaderParameter("paint_style", mix.Style);
        var z = finish.Levels;
        mat.SetShaderParameter("landing_z", new Vector3(z.X,z.Y,z.Z));
        mat.SetShaderParameter("deck_pigment", Own(finish.Floor, colors.Deck));
        mat.SetShaderParameter("tile_pigment", Own(finish.Tile, Vector3.Zero));
        mat.SetShaderParameter("inlay_pigment", Own(finish.Inlay, colors.Apron));
        mat.SetShaderParameter("paving", (int)finish.Paving);
        mat.SetShaderParameter("apron_pigment", Own(finish.Apron, colors.Apron));
        mat.SetShaderParameter("edge_pigment", Own(finish.Edge, colors.Edge));
    }
}
