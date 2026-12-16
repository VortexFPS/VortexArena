namespace VortexArena.Decor;

/// <summary>Record of a single theme pack loaded into a <see cref="DecorThemeCatalog"/>.</summary>
public sealed record DecorThemeEntry(
    DecorThemePack Pack,
    string SourcePath,
    bool IsOverride,
    DecorThemeValidationResult Validation);

/// <summary>Failure recorded while attempting to load or validate one <c>.vtheme</c> file.</summary>
public sealed record DecorThemeLoadError(
    string SourcePath,
    string Reason,
    IReadOnlyList<DecorThemeDiagnostic> Diagnostics);

/// <summary>
/// Deterministic loader and lookup catalog for <c>.vtheme</c> packs across one or more directories
/// (e.g. shipped <c>data/decor/themes/</c> followed by user gamedir <c>decor/themes/</c>).
/// Later directories override earlier packs sharing the same id. Invalid packs are skipped cleanly
/// and reported in <see cref="LoadErrors"/>.
/// </summary>
public sealed class DecorThemeCatalog
{
    public const string FileExtension = ".vtheme";

    private readonly Dictionary<string, DecorThemeEntry> _byId;

    private DecorThemeCatalog(
        IReadOnlyList<DecorThemeEntry> entries,
        IReadOnlyList<DecorThemeLoadError> loadErrors)
    {
        Entries = entries;
        Packs = entries.Select(e => e.Pack).ToArray();
        LoadErrors = loadErrors;
        _byId = new Dictionary<string, DecorThemeEntry>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
            _byId[entries[i].Pack.Id] = entries[i];
    }

    /// <summary>Loaded entries sorted deterministically by <c>DisplayName</c>, then <c>Id</c>.</summary>
    public IReadOnlyList<DecorThemeEntry> Entries { get; }

    /// <summary>Loaded <see cref="DecorThemePack"/> instances in the same deterministic order as <see cref="Entries"/>.</summary>
    public IReadOnlyList<DecorThemePack> Packs { get; }

    /// <summary>Parse, I/O, or validation failures encountered while scanning directories.</summary>
    public IReadOnlyList<DecorThemeLoadError> LoadErrors { get; }

    /// <summary>Empty catalog.</summary>
    public static DecorThemeCatalog Empty { get; } = new(Array.Empty<DecorThemeEntry>(), Array.Empty<DecorThemeLoadError>());

    /// <summary>
    /// Load all valid <c>*.vtheme</c> files from <paramref name="directories"/> in ascending priority order
    /// (earlier = shipped defaults, later = user overrides). Missing directories are ignored cleanly.
    /// </summary>
    public static DecorThemeCatalog LoadFromDirectories(
        IEnumerable<string> directories,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(directories);

        var sources = new List<(string SourcePath, string Text)>();
        var errors = new List<DecorThemeLoadError>();

        foreach (string dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            string[] files = Directory.GetFiles(dir, "*" + FileExtension, SearchOption.TopDirectoryOnly);
            Array.Sort(files, static (a, b) =>
            {
                int c = StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b));
                return c != 0 ? c : StringComparer.Ordinal.Compare(a, b);
            });

            foreach (string file in files)
            {
                try
                {
                    string text = File.ReadAllText(file);
                    sources.Add((file, text));
                }
                catch (IOException ex)
                {
                    errors.Add(new DecorThemeLoadError(file, ex.Message, Array.Empty<DecorThemeDiagnostic>()));
                }
                catch (UnauthorizedAccessException ex)
                {
                    errors.Add(new DecorThemeLoadError(file, ex.Message, Array.Empty<DecorThemeDiagnostic>()));
                }
            }
        }

        return LoadFromSources(sources, errors, availableTextures);
    }

    /// <summary>
    /// Load from explicit <c>(sourcePath, text)</c> pairs in priority order (later entries override earlier
    /// packs with the same id). Useful for unit tests and VFS-backed loading.
    /// </summary>
    public static DecorThemeCatalog LoadFromStrings(
        IEnumerable<(string SourcePath, string Text)> sources,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return LoadFromSources(sources, new List<DecorThemeLoadError>(), availableTextures);
    }

    private static DecorThemeCatalog LoadFromSources(
        IEnumerable<(string SourcePath, string Text)> sources,
        List<DecorThemeLoadError> errors,
        IReadOnlySet<string>? availableTextures)
    {
        var resolved = new Dictionary<string, DecorThemeEntry>(StringComparer.OrdinalIgnoreCase);

        foreach ((string sourcePath, string text) in sources)
        {
            DecorThemePack pack;
            try
            {
                pack = DecorThemeParser.Parse(text);
            }
            catch (DecorThemeParseException ex)
            {
                errors.Add(new DecorThemeLoadError(sourcePath, ex.Message, Array.Empty<DecorThemeDiagnostic>()));
                continue;
            }

            DecorThemeValidationResult validation = DecorThemeValidator.Validate(pack, availableTextures);
            if (!validation.IsValid)
            {
                string firstMsg = validation.Errors.Count > 0 ? validation.Errors[0].Message : "Theme validation failed.";
                errors.Add(new DecorThemeLoadError(sourcePath, firstMsg, validation.Diagnostics));
                continue;
            }

            bool isOverride = resolved.ContainsKey(pack.Id);
            resolved[pack.Id] = new DecorThemeEntry(pack, sourcePath, isOverride, validation);
        }

        DecorThemeEntry[] sorted = resolved.Values
            .OrderBy(e => e.Pack.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Pack.Id, StringComparer.Ordinal)
            .ToArray();

        return new DecorThemeCatalog(sorted, errors);
    }

    /// <summary>Look up a pack by id (case-insensitive).</summary>
    public bool TryGetById(string id, out DecorThemePack pack)
    {
        if (!string.IsNullOrEmpty(id) && _byId.TryGetValue(id, out DecorThemeEntry? entry))
        {
            pack = entry.Pack;
            return true;
        }
        pack = null!;
        return false;
    }

    /// <summary>Look up a full catalog entry (with source path and override metadata) by id.</summary>
    public bool TryGetEntry(string id, out DecorThemeEntry entry)
    {
        if (!string.IsNullOrEmpty(id) && _byId.TryGetValue(id, out DecorThemeEntry? found))
        {
            entry = found;
            return true;
        }
        entry = null!;
        return false;
    }

    /// <summary>
    /// Deterministic plain-word search across <c>Id</c>, <c>DisplayName</c>, <c>Category</c>,
    /// <c>Description</c>, and <c>Tags</c> (for D15 theme gallery search).
    /// </summary>
    public IReadOnlyList<DecorThemePack> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Packs;

        string[] terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = new List<DecorThemePack>(Packs.Count);
        for (int i = 0; i < Packs.Count; i++)
        {
            DecorThemePack p = Packs[i];
            bool allMatch = true;
            for (int t = 0; t < terms.Length; t++)
            {
                string term = terms[t];
                bool hit = p.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || p.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || p.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || p.Category.ToString().Contains(term, StringComparison.OrdinalIgnoreCase)
                    || p.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (!hit)
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
                matches.Add(p);
        }
        return matches;
    }
}
