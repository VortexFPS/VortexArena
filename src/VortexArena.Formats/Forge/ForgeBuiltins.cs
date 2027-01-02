using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>A character that comes with the game: made from its recipe when it is needed, never stored.</summary>
/// <param name="Slug">Its name in paths, commands and settings.</param>
/// <param name="Name">What players read.</param>
/// <param name="Category">The group it is shown in.</param>
/// <param name="Summary">What it is, in a few words.</param>
/// <param name="IsHighVis">Made to be seen: offered for drawing other players rather than as a character.</param>
/// <param name="Portrait">Path of its picture (WebP) in the game's files, or null.</param>
/// <param name="Design">Its recipe. Copy it before changing anything.</param>
public sealed record ForgeBuiltin(
    string Slug,
    string Name,
    string Category,
    string Summary,
    bool IsHighVis,
    string? Portrait,
    ForgeDesign Design
)
{
    /// <summary>What <c>_cl_playermodel</c> and entities hold for this character.</summary>
    public string ModelPath => ForgeModels.PathOf(Slug);
}

/// <summary>
/// The built-in Player Forge characters. Looks them up by slug or model path, makes their meshes, and as
/// <see cref="IGeneratedFiles"/> offers each as an ordinary player model: the .iqm with two levels of detail,
/// .framegroups, _0.txt, _0.sounds and, given an image decoder, its textures. So every loader of the game finds
/// <c>models/player/forge/meridian.iqm</c> like a file from a pack.
///
/// <para>Making a model takes around 0.2 s, painting it longer. The last few models are kept here; the asset caches of
/// the game keep what they built from them, and the compressed textures are kept on disk like all others. All members
/// may be used from any thread.</para>
/// </summary>
public sealed class ForgeBuiltins : IGeneratedFiles
{
    /// <summary>Part of the texture names. Raise it when the same recipe starts to give other pictures (new kit art, or
    /// other painting), or players keep the compressed copies of the old ones.</summary>
    private const int Art = 3;

    private const int KeptModels = 10,
        KeptSheets = 12;
    private const string PortraitFile = ".iqm_0.png";
    private static readonly string[] Suffixes = ["", "_norm", "_orm", "_glow", "_shirt", "_pants"];
    private static readonly string[] Levels = ["", "_lod1", "_lod2"];

    // 1x1, 24 bit: "there is nothing of this kind on the sheet".
    private static readonly byte[] Black = Tga(1, 3, new byte[3]);

    private sealed record Stock(ForgeCatalog Catalog, IReadOnlyList<ForgeBuiltin> All, Dictionary<string, ForgeBuiltin> BySlug, Dictionary<string, string> Skins);

    /// <summary>One model, each part made once and only when asked for.</summary>
    private sealed record Made(Lazy<IqmData[]> Meshes, Lazy<byte[]>[] Files);

    private readonly VirtualFileSystem _files;
    private readonly Func<byte[], (int Size, byte[] Grey)>? _decode;
    private readonly Func<byte[], byte[]>? _toPng;
    private readonly Lazy<Stock> _stock;
    private readonly Lazy<ForgeMesh> _forge;
    private readonly object _forgeLock = new(),
        _sheetsLock = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _sheetLocks =
        new(StringComparer.Ordinal);

    // Newest last. Both lists are a handful long.
    private readonly List<(string Slug, Made Model)> _models = [];
    private readonly List<(string Name, Dictionary<string, byte[]> Pictures)> _sheets = [];

    /// <param name="files">Where the kits are. The characters are not mounted there: see <see cref="Attach"/>.</param>
    /// <param name="decode">Reads a WebP or JPEG picture as greyscale. Without it the models have no textures.</param>
    /// <param name="toPng">Turns a WebP portrait into a PNG for the lists that look for one.</param>
    public ForgeBuiltins(
        VirtualFileSystem files,
        Func<byte[], (int Size, byte[] Grey)>? decode = null,
        Func<byte[], byte[]>? toPng = null
    )
    {
        _files = files;
        _decode = decode;
        _toPng = toPng;
        _stock = new(Load);
        _forge = new(() => new ForgeMesh(files));
    }

    /// <summary>Makes the characters part of a file system. Null when it has no Forge data. Once is enough.</summary>
    public static ForgeBuiltins? Attach(
        VirtualFileSystem files,
        Func<byte[], (int Size, byte[] Grey)>? decode = null,
        Func<byte[], byte[]>? toPng = null
    )
    {
        if (Of(files) is { } present)
            return present;
        if (!files.Exists("forge/kits.json") || !files.Exists("forge/wardrobe.json") || !files.Exists(ForgeMesh.Donor))
            return null;
        var made = new ForgeBuiltins(files, decode, toPng);
        files.MountGenerated(made);
        return made;
    }

    /// <summary>The characters of a file system, or null when they were not attached to it.</summary>
    public static ForgeBuiltins? Of(VirtualFileSystem? files) => files?.Generated<ForgeBuiltins>();

    /// <summary>The model path of a character: <c>vesper</c> gives <c>models/player/forge/vesper.iqm</c>.</summary>
    public static string PathOf(string slug) => ForgeModels.PathOf(slug);

    /// <summary>The slug in a built-in model path, or null.</summary>
    public static string? SlugOf(string? path) => ForgeModels.SlugOf(path);

    /// <summary>The slug that a preset's name gives: its letters and digits in lower case.</summary>
    public static string Slug(string name) =>
        string.Concat(name.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();

    /// <summary>All characters in the order they are offered; the high-visibility one is the last.</summary>
    public IReadOnlyList<ForgeBuiltin> All => _stock.Value.All;

    /// <summary>The catalog the characters come from. Shared: do not change its presets.</summary>
    public ForgeCatalog Catalog => _stock.Value.Catalog;

    /// <summary>A character by its slug or by its model path, or null.</summary>
    public ForgeBuiltin? Find(string? slugOrPath) =>
        slugOrPath == null ? null : _stock.Value.BySlug.GetValueOrDefault(SlugOf(slugOrPath) ?? slugOrPath);

    /// <summary>The character's meshes, from the most detailed to the coarsest of three.</summary>
    public IqmData[] Meshes(string slugOrPath) => Model(slugOrPath).Meshes.Value;

    /// <summary>The model as the bytes of an .iqm file.</summary>
    public byte[] Iqm(string slugOrPath, int level = 0) => Model(slugOrPath).Files[level].Value;

    /// <summary>The animations by frame range, at the character's own pace.</summary>
    public List<FrameGroup> Groups(string slugOrPath) =>
        FrameGroups.Parse(ForgeExport.Groups(_files, Need(slugOrPath).Design));

    /// <summary>The box around the character as it stands in its bind pose, in model units.</summary>
    public (Vector3 Min, Vector3 Max) Bounds(string slugOrPath)
    {
        Vector3 min = new(float.PositiveInfinity),
            max = new(float.NegativeInfinity);
        foreach (var p in Meshes(slugOrPath)[0].Positions)
            (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
        return (min, max);
    }

    /// <summary>Material name of one of the character's sheets, which its textures are named after.</summary>
    public string Material(string slugOrPath, string sheet) => Start(sheet) + _stock.Value.Skins[Need(slugOrPath).Slug];

    // ---- files --------------------------------------------------------------------------------------------------

    public string Name => "built-in Player Forge characters";

    /// <summary>Models and what belongs to them. The textures are left out: listing them would load the catalog, and
    /// nothing searches for them.</summary>
    public IEnumerable<string> Keys
    {
        get
        {
            foreach (string slug in ForgeModels.Slugs)
            {
                string stem = ForgeModels.BuiltinPrefix + slug;
                foreach (string level in Levels)
                {
                    yield return stem + level + ".iqm";
                    yield return stem + level + ".iqm.framegroups";
                }
                yield return stem + ".iqm_0.txt";
                yield return stem + ".iqm_0.sounds";
                if (_toPng != null && Picture(slug) != null)
                    yield return stem + PortraitFile;
            }
        }
    }

    public bool Contains(string path) =>
        ModelFile(path) is var (slug, rest)
            ? rest == PortraitFile ? _toPng != null && Picture(slug) != null
                : rest is ".iqm_0.txt" or ".iqm_0.sounds" || Level(rest) >= 0
            : _decode != null && Texture(path) != null;

    /// <summary>Where a data pack may hold these files ready made. Building a character takes seconds, more in a
    /// browser, and needs the kits; the finished files are also smaller than those.</summary>
    public const string Ready = "forge/ready/";

    // A pack with ready-made characters may hold only some of them. The others are then drawn as one that is there,
    // always the same one, since there are no kits to build them from.
    private string? ReadyFile(string path)
    {
        if (_files.Exists(Ready + path))
            return Ready + path;
        if (ModelFile(path) is not var (slug, rest) || Level(rest) < 0 || !_files.Exists(Ready + ForgeModels.Default))
            return null;
        var there = ForgeModels.BotSlugs.Where(s => _files.Exists(Ready + PathOf(s))).ToList();
        int pick = 0;
        foreach (char letter in slug)
            pick = (pick * 31 + letter) & 0xffff;
        return Ready + ForgeModels.BuiltinPrefix + there[pick % there.Count] + rest;
    }

    public byte[] Read(string path)
    {
        if (ReadyFile(path) is { } ready)
            return _files.ReadBytes(ready);
        if (ModelFile(path) is var (slug, rest))
        {
            if (Level(rest) is >= 0 and var level)
                return rest.EndsWith(".iqm", StringComparison.Ordinal)
                    ? Iqm(slug, level)
                    : Encoding.UTF8.GetBytes(ForgeExport.Groups(_files, Need(slug).Design));
            return rest switch
            {
                ".iqm_0.txt" => Encoding.UTF8.GetBytes(ForgeExport.Description(_files, Need(slug).Design)),
                ".iqm_0.sounds" => _files.ReadBytes(ForgeMesh.Donor + "_0.sounds"),
                PortraitFile when _toPng != null && Picture(slug) is { } picture => _toPng(_files.ReadBytes(picture)),
                _ => throw new AssetParseException($"No built-in character has \"{path}\"."),
            };
        }
        if (_decode == null || Texture(path) is not var (character, sheet, name, suffix))
            throw new AssetParseException($"No built-in character has \"{path}\".");
        // Three pictures of one sheet are often asked for at once: lock per sheet so sibling channels share one
        // paint while distinct characters and sheets paint in parallel across worker threads.
        object sheetGate = _sheetLocks.GetOrAdd(name, _ => new object());
        lock (sheetGate)
        {
            lock (_sheetsLock)
            {
                int at = _sheets.FindIndex(s => s.Name == name);
                if (at >= 0 && _sheets[at].Pictures.Remove(suffix, out byte[]? cached))
                {
                    if (_sheets[at].Pictures.Count == 0)
                        _sheets.RemoveAt(at);
                    return cached;
                }
            }
            Dictionary<string, byte[]> painted = Paint(character, sheet, _decode);
            // Large and read once: whoever asked keeps the texture; stash the remaining channels for sibling reads.
            painted.Remove(suffix, out byte[]? tga);
            if (painted.Count > 0)
            {
                lock (_sheetsLock)
                {
                    int at = _sheets.FindIndex(s => s.Name == name);
                    if (at >= 0)
                        _sheets.RemoveAt(at);
                    _sheets.Add((name, painted));
                    if (_sheets.Count > KeptSheets)
                        _sheets.RemoveAt(0);
                }
            }
            return tga!;
        }
    }

    private static (string Slug, string Kind)? ModelFile(string path)
    {
        if (!path.StartsWith(ForgeModels.BuiltinPrefix, StringComparison.Ordinal))
            return null;
        int start = ForgeModels.BuiltinPrefix.Length,
            end = path.AsSpan(start).IndexOfAny('.', '_');
        if (end < 0)
            return null;
        string slug = path.Substring(start, end);
        return ForgeModels.IsBuiltin(PathOf(slug)) ? (slug, path[(start + end)..]) : null;
    }

    private static int Level(string rest) =>
        rest switch
        {
            ".iqm" or ".iqm.framegroups" => 0,
            "_lod1.iqm" or "_lod1.iqm.framegroups" => 1,
            "_lod2.iqm" or "_lod2.iqm.framegroups" => 2,
            _ => -1,
        };

    private static string Start(string sheet) =>
        sheet switch
        {
            ForgeMesh.Armor => "models/player/vfa_",
            ForgeMesh.Garment => "models/player/vfs_",
            ForgeMesh.Gear => "models/player/vfg_",
            _ => throw new ArgumentException($"A built-in character cannot wear \"{sheet}\"."),
        };

    // <sheet><slug>_<recipe><suffix>.tga
    private (ForgeBuiltin Character, string Sheet, string Name, string Suffix)? Texture(string path)
    {
        if (!path.StartsWith("models/player/vf", StringComparison.Ordinal) || !path.EndsWith(".tga", StringComparison.Ordinal))
            return null;
        foreach (string sheet in (ReadOnlySpan<string>)[ForgeMesh.Armor, ForgeMesh.Garment, ForgeMesh.Gear])
        {
            string start = Start(sheet);
            if (!path.StartsWith(start, StringComparison.Ordinal))
                continue;
            int end = path.IndexOf('_', start.Length);
            // The slug decides before the catalog has to be loaded: exported packs are named alike.
            if (end < 0 || !ForgeModels.IsBuiltin(PathOf(path[start.Length..end])))
                return null;
            string slug = path[start.Length..end],
                name = start + _stock.Value.Skins.GetValueOrDefault(slug, "?");
            if (!path.StartsWith(name, StringComparison.Ordinal))
                return null;
            string suffix = path[name.Length..^4];
            return Array.IndexOf(Suffixes, suffix) >= 0 && Find(slug) is { } character
                ? (character, sheet, name, suffix)
                : null;
        }
        return null;
    }

    private string? Picture(string slug)
    {
        string path = "forge/portraits/" + slug + ".webp";
        return _files.Exists(path) ? path : null;
    }

    // ---- making ------------------------------------------------------------------------------------------------

    private Stock Load()
    {
        var catalog = new ForgeCatalog(_files);
        var all = new List<ForgeBuiltin>();
        foreach (var (name, (group, role)) in catalog.Roster)
            Add(name, group, role, false);
        Add(ForgeCatalog.HighVis, "Visibility", "Easy to see in any colour", true);
        return new(
            catalog,
            all,
            all.ToDictionary(c => c.Slug),
            all.ToDictionary(
                c => c.Slug,
                c => c.Slug + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Art + c.Design.Encode())))[..8]
            )
        );

        void Add(string name, string category, string summary, bool visible)
        {
            string slug = Slug(name);
            if (catalog.Presets.TryGetValue(name, out var design))
                all.Add(new(slug, name, category, summary, visible, Picture(slug), design.Copy()));
        }
    }

    private ForgeBuiltin Need(string slugOrPath) =>
        Find(slugOrPath) ?? throw new AssetParseException($"There is no built-in character \"{slugOrPath}\".");

    private Made Model(string slugOrPath)
    {
        var character = Need(slugOrPath);
        lock (_models)
        {
            int at = _models.FindIndex(m => m.Slug == character.Slug);
            Made made = at >= 0 ? _models[at].Model : Plan(character);
            if (at >= 0)
                _models.RemoveAt(at);
            _models.Add((character.Slug, made));
            if (_models.Count > KeptModels)
                _models.RemoveAt(0);
            return made;
        }
    }

    private Made Plan(ForgeBuiltin character)
    {
        var meshes = new Lazy<IqmData[]>(() =>
        {
            var d = character.Design;
            lock (_forgeLock) // it keeps the kits and motions it has read
            {
                var layers = _forge.Value.Dress(d);
                return [.. Levels.Select((_, i) => _forge.Value.Assemble(layers, l => Material(character.Slug, l.Texture), d.Pick("Moves"), i))];
            }
        });
        // Writing the file is half of the work and needs nothing that changes.
        return new(meshes, [.. Levels.Select((_, i) => new Lazy<byte[]>(() => ForgeExport.Model(_forge.Value, meshes.Value[i])))]);
    }

    private Dictionary<string, byte[]> Paint(ForgeBuiltin character, string sheet, Func<byte[], (int Size, byte[] Grey)> decode)
    {
        var d = character.Design;
        var kits = Catalog.Kits;
        ForgeOutfit outfit;
        ForgeSheet gear;
        lock (_forgeLock)
            (outfit, gear) = (_forge.Value.Outfit(d), _forge.Value.Extras(d));
        var pictures = Suffixes.ToDictionary(s => s, _ => Black);
        if (sheet == ForgeMesh.Gear && gear.Ids.All(id => id == ""))
            return pictures;
        var (maps, places) =
            sheet == ForgeMesh.Garment ? ForgeLook.Garment(outfit, decode)
            : ForgeLook.Sheet(sheet == ForgeMesh.Gear ? gear : outfit.Plates, decode);
        var inks = ForgeLook.Inks(sheet, outfit, gear, kits, d);
        var stencils =
            sheet == ForgeMesh.Armor
                ? ForgeDecal.Of(outfit.Plates, kits, inks, d, outfit.Frame == "_f", (int)Math.Sqrt(maps.Slot.Length))
                : null;
        var p = ForgeLook.Paint(maps, places, inks, d, stencils: stencils);
        pictures[""] = Tga(p.Size, 3, p.Albedo);
        pictures["_norm"] = Tga(p.Size, 3, p.Normal);
        pictures["_orm"] = Tga(p.Size, 4, p.Orm);
        if (p.Glow is { Length: > 0 })
            pictures["_glow"] = Tga(p.Size, 3, p.Glow);
        if (p.Shirt != null)
            pictures["_shirt"] = Tga(p.Size, 1, p.Shirt);
        if (ForgeLook.PantsAndMarks(p) is { } both)
            pictures["_pants"] = Tga(p.Size, 3, both);
        return pictures;
    }

    /// <summary>A square picture as an uncompressed Targa file, top row first: nothing to compress, nothing to unpack.</summary>
    internal static byte[] Tga(int size, int channels, byte[] pixels)
    {
        var file = new byte[18 + size * size * channels];
        file[2] = (byte)(channels == 1 ? 3 : 2);
        (file[12], file[13], file[14], file[15]) = ((byte)size, (byte)(size >> 8), (byte)size, (byte)(size >> 8));
        file[16] = (byte)(8 * channels);
        file[17] = (byte)(0x20 | (channels == 4 ? 8 : 0));
        pixels.AsSpan(0, size * size * channels).CopyTo(file.AsSpan(18));
        if (channels > 1) // red and blue change places
            for (int i = 18; i < file.Length; i += channels)
                (file[i], file[i + 2]) = (file[i + 2], file[i]);
        return file;
    }
}
