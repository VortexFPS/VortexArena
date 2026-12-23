using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Godot;
using VortexArena.Decor;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // Fixed library, loaded once per application and shared by all rooms and LODs. A theme's worker fills it too.
    private static readonly ConcurrentDictionary<string,ImageTexture?> SurfaceLibrary = new();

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
        foreach (var shader in OwnShaders.Values) shader.Dispose();
        OwnShaders.Clear();
        _airShader?.Dispose();
        _airShader = null;
        _contactShadowShader?.Dispose();
        _contactShadowShader = null;
        _scatterShadowShader?.Dispose();
        _scatterShadowShader = null;
        _shadersWarmed = false;
        EditorDecorShader.ReleaseReviewShaders();
    }
#endif

    private const string Valley = "valley";

    private static ImageTexture? LoadSurface(string id)
    {
        string path = Path.Combine(DataPaths.ContentRoot, "decor", "surfaces", (id == Valley ? "caldera" : id) + ".png");
        string key = id == Valley ? path + "#" + id : path;
        if (SurfaceLibrary.TryGetValue(key, out var tex)) return tex;
        if (!File.Exists(path))
        {
            GD.PushWarning($"Missing decor source {path}. Falling back to the procedural material.");
            return SurfaceLibrary[key] = null;
        }
        using var source = Image.LoadFromFile(path);
        if (source == null || source.IsEmpty()) return SurfaceLibrary[key] = null;
        if (id is "conservatory" or "vespers" or "alluvium" or "caldera" or "boughs" or Valley)
        {
            // The same peaks on a grey day, with neither lava nor its glow.
            if (id == Valley) source.AdjustBcs(1.22f, .94f, .24f);
            if (id == "boughs") source.FixAlphaEdges();
            source.GenerateMipmaps();
            return SurfaceLibrary[key] = ImageTexture.CreateFromImage(source);
        }

        source.Convert(Image.Format.L8);
        int w = source.GetWidth(), h = source.GetHeight();
        byte[] pixels = DecorRelief.Generate(source.GetData(), w, h);
        using var detail = Image.CreateFromData(w, h, false, Image.Format.Rgba8, pixels);
        detail.GenerateMipmaps();
        return SurfaceLibrary[key] = ImageTexture.CreateFromImage(detail);
    }

    private static string DetailOf(DecorFinish finish, bool fitting) => finish.Palette switch
    {
        "dojo" when fitting => "heartwood",
        _ when !fitting && finish.Material == DecorMaterialSet.Cedar && finish.Paving != DecorPaving.None => "heartwood",
        "installation" or "orbital_station" or "brassworks" or "undercity" or "foundry" => "forged",
        "canopy_lab" or "dojo" when finish.Material != DecorMaterialSet.Slate => "limewash",
        _ => "tuff"
    };

    // The picture behind a theme's windows.
    private static string? SceneOf(DecorFinish finish) => finish.Palette switch
    {
        "canopy_lab" or "jungle_ruin" => "conservatory",
        "infernal" => "caldera",
        "stone_keep" or "elder_runic" => Valley,
        "cathedral" => "vespers",
        _ => null
    };

    /// <summary>Load what <see cref="BindDetail"/> and <see cref="BindInterior"/> will ask for.</summary>
    private static void LoadSurfaces(Prepared prepared)
    {
        var ids = new HashSet<string>();
        foreach (var run in prepared.Solution.Surfaces)
            if (run.Finish.Detail > 0) ids.Add(DetailOf(run.Finish, fitting: false));
        foreach (var finish in prepared.Kits.Finishes)
        {
            if (finish.Detail <= 0) continue;
            ids.Add(DetailOf(finish, fitting: true));
            if (SceneOf(finish) is not { } scene) continue;
            ids.Add(scene);
            if (scene == "conservatory") ids.UnionWith(["boughs", "alluvium"]);
        }
        foreach (string id in ids) LoadSurface(id);
    }

    private static void BindDetail(ShaderMaterial mat, DecorFinish finish, bool fitting = false)
    {
        if (LoadSurface(DetailOf(finish, fitting)) is not { } surface) return;
        // Keep the legacy GL texture budget. Full PBR skins already source their
        // specular response from the roughness map and do not need legacy gloss.
        mat.SetShaderParameter(EditorDecorShader.GlossTexParam, surface);
        mat.SetShaderParameter("surface_relief", true);
    }

    private static void BindInterior(ShaderMaterial mat, DecorFinish finish)
    {
        string? key = SceneOf(finish);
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
