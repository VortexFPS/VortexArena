using System.Collections.Generic;
using static VortexArena.Common.Atmosphere.AtmoDef;

namespace VortexArena.Common.Atmosphere;

/// <summary>Every tunable value of a procedural sky. Each becomes the shader constant P_KEY (upper case).</summary>
public static class SkySchema
{
    public const string Light = "Sun and moon";
    public const string Air = "Air and exposure";
    public const string Clouds = "Clouds";
    public const string Land = "Landscape";
    public const string Surface = "Ground colours";
    public const string Features = "Landmarks";
    public const string Space = "Stars and space";
    public const string Bodies = "Planets and rings";

    public static readonly string[] PlanetTypes = ["none", "rocky", "earthlike", "gas", "ice", "lava", "moon"];

    public static AtmoSchema Schema { get; } = new(Build());

    private static List<AtmoParam> Build()
    {
        var p = new List<AtmoParam>
        {
            E("sun_kind", "Light source", Light, 0, "Draw the main light as a sun or as a moon.", "sun", "moon"),
            N("sun_az", "Direction", Light, 0, 360, 40, "°", "Compass direction of the light, as a map yaw angle."),
            N("sun_el", "Height", Light, -12, 90, 35, "°", "Height above the horizon. Below zero is after sunset."),
            N("sun_power", "Strength", Light, 0, 4, 1, "×", "Brightness of the light. Zero removes it."),
            N("sun_size", "Disc size", Light, 0.1f, 12, 0.6f, "°", "Apparent width of the disc. The real Sun is about 0.5°."),
            C("sun_color", "Colour", Light, "fff4e6", "Colour of the light before the air changes it."),
            N("sun2_power", "Second sun strength", Light, 0, 2, 0, "×", "Zero removes the second sun."),
            N("sun2_az", "Second sun direction", Light, 0, 360, 60, "°", "Compass direction of the second sun."),
            N("sun2_el", "Second sun height", Light, -5, 90, 20, "°", "Height of the second sun above the horizon."),
            N("sun2_size", "Second sun size", Light, 0.1f, 12, 0.5f, "°", "Apparent width of the second sun."),
            C("sun2_color", "Second sun colour", Light, "ff8a50", "Colour of the second sun."),

            N("air", "Air density", Air, 0, 4, 1, "×", "How much the air scatters light. Zero is open space."),
            C("air_tint", "Sky colour", Air, "73aaff", "Colour the air scatters. The default is Earth's blue."),
            N("haze", "Haze", Air, 0, 8, 1, "×", "Dust and moisture that whitens the horizon."),
            C("haze_tint", "Haze colour", Air, "ffffff", "Colour of the haze."),
            N("glow", "Night glow", Air, 0, 1, 0, "", "Faint light in the sky that does not come from the sun."),
            C("glow_tint", "Night glow colour", Air, "26406e", "Colour of the night glow."),
            N("exposure", "Exposure", Air, 0.05f, 8, 1, "×", "Overall brightness."),
            N("contrast", "Contrast", Air, 0.6f, 1.6f, 1, "×", "Contrast of the finished picture."),
            N("saturation", "Saturation", Air, 0, 2, 1, "×", "Colour strength of the finished picture."),

            N("cloud_cover", "Cover", Clouds, 0, 1, 0.35f, "", "Share of the sky under cloud."),
            N("cloud_density", "Thickness", Clouds, 0.05f, 3, 1, "×", "How solid the clouds are."),
            N("cloud_base", "Base height", Clouds, -3, 9, 1.5f, "km", "Height of the cloud base. Below zero gives a sea of clouds under the map."),
            N("cloud_depth", "Layer depth", Clouds, 0.2f, 7, 1.6f, "km", "How tall the clouds can grow."),
            N("cloud_scale", "Cloud size", Clouds, 0.3f, 4, 1, "×", "Size of single clouds."),
            N("cloud_wisp", "Raggedness", Clouds, 0, 1, 0.4f, "", "Torn edges rather than smooth ones."),
            N("cloud_dark", "Storm darkness", Clouds, 0, 1, 0, "", "Darkens the cloud bases."),
            C("cloud_tint", "Cloud colour", Clouds, "ffffff", "Colour of the clouds before lighting."),
            C("cloud_glow", "Glow colour", Clouds, "000000", "Light from below, such as lava or city light. Black turns it off."),
            N("cirrus", "High ice clouds", Clouds, 0, 1, 0.2f, "", "Thin streaks far above the main layer."),
            N("wind", "Wind speed", Clouds, 0, 80, 9, "m/s", "How fast the clouds drift."),
            N("wind_az", "Wind direction", Clouds, 0, 360, 20, "°", "Direction the clouds move toward."),

            E("land", "Landscape", Land, 0, "What surrounds the map.", "none", "terrain", "city", "sky-islands"),
            N("seed", "Variation", Land, 0, 999, 1, "", "Another arrangement of the same kind of world."),
            N("eye", "Map height", Land, 2, 3000, 60, "m", "Height of the map above the ground or sea around it."),
            N("relief", "Mountain height", Land, 0, 6000, 1200, "m", "Height of the highest peaks."),
            N("range_near", "Mountain distance", Land, 0.1f, 30, 4, "km", "Where the high ground begins."),
            N("land_scale", "Landform size", Land, 0.2f, 4, 1, "×", "Width of single mountains and valleys."),
            N("ridges", "Sharp ridges", Land, 0, 1, 0.7f, "", "Rounded hills at zero, knife-edged ridges at one."),
            N("erosion", "Erosion", Land, 0, 1, 0.6f, "", "Gullies cut by running water."),
            N("gap", "Openings", Land, 0, 1, 0.3f, "", "Breaks in the mountain ring that show the horizon."),
            N("terraces", "Mesas", Land, 0, 1, 0, "", "Flat tops and stepped cliffs."),
            N("dunes", "Sand dunes", Land, 0, 1, 0, "", "Wind-blown dunes on the low ground."),
            N("craters", "Craters", Land, 0, 1, 0, "", "Impact craters."),
            N("spires", "Rock spires", Land, 0, 1, 0, "", "Tall stone needles."),
            N("island", "Island size", Land, 0, 12, 0, "km", "Radius of the island the map is on. Zero means the land does not end."),
            N("islets", "Other islands", Land, 0, 1, 0, "", "More islands in the distance."),
            N("sea", "Sea level", Land, -500, 1500, -500, "m", "Height of the water. The minimum means no water."),
            N("waves", "Waves", Land, 0, 1, 0.35f, "", "Roughness of the water."),
            N("mist", "Valley mist", Land, 0, 1, 0.1f, "", "Fog that lies in the low ground."),

            C("rock", "Rock", Surface, "6b625a", "Colour of steep ground."),
            C("rock2", "Rock layers", Surface, "85786a", "Second rock colour, seen in bands."),
            C("soil", "Soil and sand", Surface, "8c7a5a", "Colour of flat bare ground and beaches."),
            C("plants", "Plants", Surface, "47602c", "Colour of grass and trees."),
            N("green", "Plant cover", Surface, 0, 1, 0.6f, "", "How much of the ground plants cover."),
            N("trees", "Forest", Surface, 0, 1, 0.3f, "", "How much of the plant cover is trees."),
            N("snowline", "Snow line", Surface, -500, 6000, 6000, "m", "Height above which snow lies."),
            C("snow", "Snow", Surface, "f2f6ff", "Colour of snow and ice."),
            C("water", "Water", Surface, "0b3a4a", "Colour of deep water."),
            N("lava", "Lava", Surface, 0, 1, 0, "", "Glowing cracks and rivers."),
            C("lava_tint", "Lava colour", Surface, "ff5a14", "Colour of the glow. Any colour works, such as green acid."),

            N("volcano", "Volcano", Features, 0, 1, 0, "", "A volcano with a glowing crater and a smoke column."),
            N("volcano_az", "Volcano direction", Features, 0, 360, 20, "°", "Compass direction of the volcano."),
            N("volcano_km", "Volcano distance", Features, 2, 20, 7, "km", "Distance to the volcano."),
            N("city", "Lit windows", Features, 0, 1, 0.5f, "", "Share of windows with light, in the city landscape."),
            C("city_tint", "Window colour", Features, "ffc98a", "Main colour of the windows."),
            C("neon", "Sign colour", Features, "28c8ff", "Colour of signs and roof lights."),
            N("tower", "Tower height", Features, 50, 1500, 420, "m", "Height of the tallest buildings."),
            N("crystals", "Crystals", Features, 0, 1, 0, "", "Glowing crystals that grow from the ground."),
            C("crystal_tint", "Crystal colour", Features, "7a5cff", "Colour of the crystals."),
            N("halo", "Ring world", Features, 0, 1, 0, "", "The map stands inside a giant ring that rises from the horizon and crosses the sky."),
            N("halo_az", "Ring direction", Features, 0, 360, 0, "°", "Where the ring meets the horizon."),
            N("halo_width", "Ring width", Features, 0.02f, 0.6f, 0.12f, "", "Width of the ring compared with its radius."),
            N("halo_lean", "Ring lean", Features, -40, 40, 8, "°", "Tilts the ring so that it passes beside the map."),

            N("stars", "Stars", Space, 0, 2, 0.6f, "×", "Number and brightness of stars. Daylight hides them."),
            N("milkyway", "Milky Way", Space, 0, 2, 0, "×", "Brightness of the galaxy's band."),
            N("milkyway_az", "Milky Way direction", Space, 0, 360, 70, "°", "Turns the band."),
            N("milkyway_tilt", "Milky Way tilt", Space, 0, 90, 60, "°", "Leans the band from the horizon."),
            N("nebula", "Nebula", Space, 0, 2, 0, "×", "Glowing gas clouds."),
            C("nebula_a", "Nebula colour 1", Space, "c03a6a", "First gas colour."),
            C("nebula_b", "Nebula colour 2", Space, "2a6ad0", "Second gas colour."),
            N("nebula_scale", "Nebula size", Space, 0.3f, 4, 1, "×", "Size of the gas clouds."),
            N("nebula_dust", "Dark dust", Space, 0, 1, 0.5f, "", "Dark lanes in front of the gas."),
            N("aurora", "Aurora", Space, 0, 2, 0, "×", "Polar light."),
            C("aurora_a", "Aurora colour, low", Space, "2cff9a", "Colour at the lower edge."),
            C("aurora_b", "Aurora colour, high", Space, "8a3cff", "Colour at the top."),
            N("galaxy", "Spiral galaxy", Space, 0, 90, 0, "°", "Size of a spiral galaxy in the sky. Zero removes it."),
            N("galaxy_az", "Galaxy direction", Space, 0, 360, 30, "°", "Compass direction of the galaxy."),
            N("galaxy_el", "Galaxy height", Space, -60, 90, 35, "°", "Height of the galaxy."),
            N("hole", "Black hole", Space, 0, 40, 0, "°", "Size of a black hole with a glowing disc. Zero removes it."),
            N("hole_az", "Black hole direction", Space, 0, 360, 30, "°", "Compass direction of the black hole."),
            N("hole_el", "Black hole height", Space, -60, 90, 25, "°", "Height of the black hole."),
            C("hole_tint", "Disc colour", Space, "ffb066", "Colour of the hot disc around the black hole."),
            N("asteroids", "Asteroids", Space, 0, 1, 0, "", "A belt of tumbling rock."),
            N("asteroids_tilt", "Asteroid belt tilt", Space, -60, 60, 14, "°", "Leans the belt."),
        };
        string[] names = ["First", "Second", "Third"];
        float[] az = [20, 80, 330], el = [30, 45, 18];
        for (int i = 1; i <= 3; i++)
        {
            string n = names[i - 1], k = $"p{i}_";
            p.Add(E(k + "type", $"{n} planet", Bodies, 0, "Kind of planet or moon.", PlanetTypes));
            p.Add(N(k + "size", $"{n} planet size", Bodies, 0.3f, 120, 10, "°", "Apparent width."));
            p.Add(N(k + "az", $"{n} planet direction", Bodies, 0, 360, az[i - 1], "°", "Compass direction."));
            p.Add(N(k + "el", $"{n} planet height", Bodies, -80, 90, el[i - 1], "°", "Height above the horizon."));
            p.Add(C(k + "a", $"{n} planet colour 1", Bodies, "b08a64", "Main surface colour."));
            p.Add(C(k + "b", $"{n} planet colour 2", Bodies, "5a4636", "Second surface colour."));
            p.Add(N(k + "ring", $"{n} planet rings", Bodies, 0, 1, 0, "", "Strength of the rings."));
            p.Add(N(k + "tilt", $"{n} planet tilt", Bodies, -90, 90, 20, "°", "Leans the planet and its rings."));
        }
        return p;
    }
}
