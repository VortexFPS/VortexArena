using System.Collections.Generic;
using System.IO;
using Godot;
using VortexArena.Decor;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // Fixed library, loaded once per application and shared by all rooms and LODs.
    private static readonly Dictionary<string,ImageTexture?> SurfaceLibrary = new();

#if DEBUG
    // Only the isolated review process may drain these shared caches. Normal
    // map switches can have two live worlds sharing a library during handoff.
    internal static void ReleaseReviewLibrary()
    {
        foreach (var image in SurfaceLibrary.Values) image?.Dispose();
        SurfaceLibrary.Clear();
        foreach (var pair in MaterialMaps.Values)
        {
            pair.Color.Dispose();
            pair.Relief.Dispose();
        }
        MaterialMaps.Clear();
        _weatherAtlas?.Dispose();
        _weatherAtlas = null;
        _airShader?.Dispose();
        _airShader = null;
        EditorDecorShader.ReleaseReviewShaders();
    }
#endif

    private static ImageTexture? LoadSurface(string id)
    {
        string path = Path.Combine(DataPaths.ContentRoot, "decor", "surfaces", id + ".png");
        if (SurfaceLibrary.TryGetValue(path, out var tex)) return tex;
        if (!File.Exists(path))
        {
            GD.PushWarning($"Missing decor source {path}. Falling back to the procedural material.");
            return SurfaceLibrary[path] = null;
        }
        using var source = Image.LoadFromFile(path);
        if (source == null || source.IsEmpty()) return SurfaceLibrary[path] = null;
        if (id is "conservatory" or "vespers" or "alluvium" or "caldera" or "boughs")
        {
            if (id == "boughs") source.FixAlphaEdges();
            source.GenerateMipmaps();
            return SurfaceLibrary[path] = ImageTexture.CreateFromImage(source);
        }

        source.Convert(Image.Format.L8);
        int w = source.GetWidth(), h = source.GetHeight();
        byte[] pixels = DecorRelief.Generate(source.GetData(), w, h);
        using var detail = Image.CreateFromData(w, h, false, Image.Format.Rgba8, pixels);
        detail.GenerateMipmaps();
        return SurfaceLibrary[path] = ImageTexture.CreateFromImage(detail);
    }

    private static void BindDetail(ShaderMaterial mat, DecorFinish finish, bool fitting = false)
    {
        string detail = finish.Palette switch
        {
            "dojo" when fitting => "heartwood",
            "installation" or "orbital_station" or "brassworks" or "undercity" or "foundry" => "forged",
            "canopy_lab" or "dojo" when finish.Material != DecorMaterialSet.Slate => "limewash",
            _ => "tuff"
        };
        if (LoadSurface(detail) is not { } surface) return;
        // Keep the legacy GL texture budget. Full PBR skins already source their
        // specular response from the roughness map and do not need legacy gloss.
        mat.SetShaderParameter(EditorDecorShader.GlossTexParam, surface);
        mat.SetShaderParameter("surface_relief", true);
    }

    private static void BindInterior(ShaderMaterial mat, DecorFinish finish)
    {
        string? key = finish.Palette switch
        {
            "canopy_lab" or "jungle_ruin" => "conservatory",
            "stone_keep" or "infernal" or "elder_runic" => "caldera",
            "cathedral" => "vespers",
            _ => null
        };
        if (key == null || LoadSurface(key) is not { } scene) return;
        // Rigid kits don't sample a secondary surface finish.
        mat.SetShaderParameter(EditorDecorShader.FinishTexParam, scene);
        mat.SetShaderParameter("glazed", true);
        // The rigid kit role has no overlay layers. Reuse the dormant sampler,
        // keeping the compatibility renderer within its texture unit budget.
        if (key == "conservatory" && LoadSurface("boughs") is { } foliage)
        {
            mat.SetShaderParameter("layer2_tex", foliage);
            mat.SetShaderParameter("boughs", true);
        }
        if (key == "conservatory" && LoadSurface("alluvium") is { } bank)
        {
            // Reflection strips belong to surface skins. Window batches have
            // this sampler free for the cooler level below the canopy.
            mat.SetShaderParameter("surroundings", bank);
            mat.SetShaderParameter("ravine", true);
        }
    }
}
