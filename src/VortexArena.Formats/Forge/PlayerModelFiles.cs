using VortexArena.Common.Gameplay;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>A player model somebody can choose.</summary>
/// <param name="Model">What <c>_cl_playermodel</c> (or <c>_cl_legacy_playermodel</c>) becomes.</param>
/// <param name="Skin">What goes with it into the skin setting.</param>
/// <param name="Name">What players read.</param>
/// <param name="Info">The rest of its description file.</param>
/// <param name="Builtin">The character it is, when it comes with the game as a Player Forge recipe.</param>
public sealed record PlayerModelFile(string Model, int Skin, string Name, ModelInfo Info, ForgeBuiltin? Builtin = null)
{
    /// <summary>A Player Forge model, whether it came with the game or a player exported it.</summary>
    public bool IsForge => SpawnSystem.IsForgeModel(Model);

    /// <summary>A Player Forge model that a player exported.</summary>
    public bool IsCustom => ForgeModels.IsPack(Model);
}

/// <summary>
/// The player models of a file system, by their description files (<c>models/player/&lt;model&gt;_&lt;skin&gt;.txt</c>).
/// Hidden ones are left out. Player Forge characters and Xonotic's own models are separate lists, since a server that
/// runs the original Xonotic has only the second kind.
/// </summary>
public static class PlayerModelFiles
{
    private const string Players = "models/player/";

    /// <summary>The built-in characters in the order of the catalog, High-Vis last, then the exported ones by name.</summary>
    public static List<PlayerModelFile> Forge(VirtualFileSystem files)
    {
        var all = new List<PlayerModelFile>();
        if (ForgeBuiltins.Of(files) is { } builtins)
            foreach (var c in builtins.All)
                all.Add(new(c.ModelPath, 0, c.Name, new ModelInfo { Name = c.Name, Species = "human" }, c));
        all.AddRange(
            Read(files, Players).Where(m => m.IsCustom).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Model, StringComparer.Ordinal)
        );
        return all;
    }

    /// <summary>Xonotic's models: everything in <c>models/player</c> that is not from the Player Forge.</summary>
    public static List<PlayerModelFile> Legacy(VirtualFileSystem files) => Read(files, Players).Where(m => !m.IsForge).ToList();

    /// <summary>The models of the Overkill mode, which hands them out by itself.</summary>
    public static List<PlayerModelFile> Overkill(VirtualFileSystem files) => Read(files, "models/ok_player/").ToList();

    private static IEnumerable<PlayerModelFile> Read(VirtualFileSystem files, string folder)
    {
        // Built-in characters are listed from the catalog: their files would have to be made to be read here.
        foreach (string file in files.Find(folder, "txt").Where(f => !f.StartsWith(ForgeModels.BuiltinPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            int at = file.LastIndexOf('_');
            if (at < 0 || !int.TryParse(file.AsSpan(at + 1, file.Length - at - 5), out int skin))
                continue;
            string model = file[..at];
            if (!model.EndsWith(".iqm", StringComparison.Ordinal) && !model.EndsWith(".dpm", StringComparison.Ordinal) && !model.EndsWith(".md3", StringComparison.Ordinal))
                continue;
            var info = ModelInfoParser.Parse(files.ReadText(file));
            if (!info.Hidden && info.Name.Length > 0)
                yield return new(model, skin, info.Name, info);
        }
    }
}
