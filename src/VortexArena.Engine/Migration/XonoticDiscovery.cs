namespace VortexArena.Engine.Migration;

public enum XonoticPlatform { Windows, Linux, MacOS }

/// <summary>
/// Where to look: the platform, the home folder and the environment variables. Handed in, so that a test can describe
/// any machine and no path of a real one is ever written down here.
/// </summary>
public sealed record XonoticEnvironment(XonoticPlatform Platform, string Home, Func<string, string?> Variable)
{
    /// <summary>The computer this is running on.</summary>
    public static XonoticEnvironment Current() => new(
        OperatingSystem.IsWindows() ? XonoticPlatform.Windows : OperatingSystem.IsMacOS() ? XonoticPlatform.MacOS : XonoticPlatform.Linux,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable);
}

/// <summary>One Xonotic player folder and what is in it. Key files are named here, never read.</summary>
public sealed record DetectedXonoticInstall
{
    /// <summary>The folder that holds <c>config.cfg</c> (usually <c>…/xonotic/data</c>).</summary>
    public required string RootPath { get; init; }
    public string? ConfigPath { get; init; }
    public string? AutoexecPath { get; init; }
    public string? FavoritesPath { get; init; }
    /// <summary><c>_cl_name</c> as written, color codes included; empty when there is none.</summary>
    public string PlayerName { get; init; } = "";
    /// <summary>The player's private identity key: <c>key_0.d0si</c> as Xonotic writes it, or <c>key_0.d0sk</c>.</summary>
    public string? SecretKeyPath { get; init; }
    public string? PublicKeyPath { get; init; }
    public int CvarCount { get; init; }
    public int BindCount { get; init; }
    public int FavoriteCount { get; init; }
    public int PackageCount { get; init; }
    public int DemoCount { get; init; }
    public DateTime? LastModifiedUtc { get; init; }

    public bool HasConfig => ConfigPath is not null;
    public bool HasAutoexec => AutoexecPath is not null;
    public bool HasFavoritesFile => FavoritesPath is not null;
    public bool HasSecretKey => SecretKeyPath is not null;
    public bool HasPublicKey => PublicKeyPath is not null;

    /// <summary>False for a folder Xonotic left behind with nothing of the player's in it.</summary>
    public bool HasAnythingToImport => CvarCount > 0 || BindCount > 0 || FavoriteCount > 0 || HasSecretKey;
}

/// <summary>Finds the folders Xonotic keeps a player's settings in.</summary>
public static class XonoticDiscovery
{
    // Xonotic itself writes .d0si. A .d0sk next to it belongs to a server, so the player's own file goes first.
    internal static readonly string[] SecretKeyNames = { "key_0.d0si", "key_0.d0sk" };
    internal const string PublicKeyName = "key_0.d0pk";
    internal const long MaxKeyBytes = 64 * 1024;

    /// <summary>
    /// Every folder worth looking in on this platform, likeliest first, whether it exists or not. Each place is listed
    /// as its <c>data</c> folder and then as the folder above.
    /// </summary>
    public static IReadOnlyList<string> DiscoverCandidateDirs(XonoticEnvironment? environment = null)
    {
        XonoticEnvironment env = environment ?? XonoticEnvironment.Current();
        var roots = new List<string>();
        void Add(string? start, params string[] rest)
        {
            if (!string.IsNullOrWhiteSpace(start)) roots.Add(Path.Combine([start.Trim(), .. rest]));
        }
        string? Or(string variable, params string[] rest) =>
            env.Variable(variable) is { } v && !string.IsNullOrWhiteSpace(v) ? v
            : string.IsNullOrWhiteSpace(env.Home) ? null : Path.Combine([env.Home, .. rest]);

        switch (env.Platform)
        {
            case XonoticPlatform.Windows:
                string? profile = Or("USERPROFILE");
                Add(profile, "Saved Games", "xonotic");
                Add(Or("APPDATA", "AppData", "Roaming"), "xonotic");
                Add(profile, "Documents", "My Games", "xonotic");
                Add(Or("LOCALAPPDATA", "AppData", "Local"), "xonotic");
                break;
            case XonoticPlatform.MacOS:
                Add(env.Home, "Library", "Application Support", "xonotic");
                break;
            default:
                Add(Or("XDG_DATA_HOME", ".local", "share"), "xonotic");
                Add(env.Home, ".xonotic");
                Add(Or("XDG_CONFIG_HOME", ".config"), "xonotic");
                Add(env.Home, ".var", "app", "org.xonotic.Xonotic", "data", "xonotic");
                break;
        }

        var dirs = new List<string>();
        foreach (string root in roots)
            foreach (string dir in new[] { Path.Combine(root, "data"), root })
                if (!dirs.Contains(dir, PathComparer)) dirs.Add(dir);
        return dirs;
    }

    /// <summary>The installations found that hold something to import, likeliest first, each once.</summary>
    public static IReadOnlyList<DetectedXonoticInstall> DiscoverInstalls(XonoticEnvironment? environment = null)
    {
        var found = new List<DetectedXonoticInstall>();
        foreach (string dir in DiscoverCandidateDirs(environment))
            if (InspectDirectory(dir) is { HasAnythingToImport: true } install
                && !found.Exists(x => PathComparer.Equals(x.RootPath, install.RootPath)))
                found.Add(install);
        return found;
    }

    /// <summary>
    /// Look at a folder the player named: the <c>data</c> folder, the one above it, or a file in either. Null when it is
    /// not a Xonotic player folder or cannot be read.
    /// </summary>
    public static DetectedXonoticInstall? InspectDirectory(string path)
    {
        try
        {
            string dir = path.Trim().Trim('"');
            if (dir.Length == 0) return null;
            if (dir == "~" || dir.StartsWith("~/", StringComparison.Ordinal) || dir.StartsWith("~\\", StringComparison.Ordinal))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), dir[1..].TrimStart('/', '\\'));
            dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (File.Exists(dir)) dir = Path.GetDirectoryName(dir)!;
            if (!Directory.Exists(dir)) return null;

            string data = Path.Combine(dir, "data");
            string? root = HasSettings(dir) ? dir : HasSettings(data) ? data : HasKey(dir) ? dir : HasKey(data) ? data : null;
            return root is null ? null : Inspect(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static StringComparer PathComparer { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static bool HasSettings(string dir) =>
        File.Exists(Path.Combine(dir, "config.cfg")) || File.Exists(Path.Combine(dir, "autoexec.cfg")) || File.Exists(Path.Combine(dir, "favorites.cfg"));

    private static bool HasKey(string dir) => FirstKey(new[] { dir }, SecretKeyNames) is not null;

    private static DetectedXonoticInstall Inspect(string root)
    {
        string? Existing(string name) => Path.Combine(root, name) is var p && File.Exists(p) ? p : null;
        string? config = Existing("config.cfg"), autoexec = Existing("autoexec.cfg"), favorites = Existing("favorites.cfg");
        XonoticConfig parsed = XonoticConfig.Load(config, autoexec);

        // DarkPlaces keeps the keys in the player folder itself and the settings in its data/ folder.
        var places = new List<string> { root };
        if (Path.GetFileName(root).Equals("data", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(root) is { } above) places.Add(above);
        else places.Add(Path.Combine(root, "data"));
        string? secret = FirstKey(places, SecretKeyNames);
        if (secret is not null) places.Insert(0, Path.GetDirectoryName(secret)!);

        DateTime? changed = null;
        foreach (string? file in new[] { config, autoexec, favorites })
            if (file is not null && File.GetLastWriteTimeUtc(file) is var t && (changed is null || t > changed)) changed = t;

        return new DetectedXonoticInstall
        {
            RootPath = root,
            ConfigPath = config,
            AutoexecPath = autoexec,
            FavoritesPath = favorites,
            PlayerName = parsed.Value("_cl_name").Trim(),
            SecretKeyPath = secret,
            PublicKeyPath = FirstKey(places, PublicKeyName),
            CvarCount = parsed.Cvars.Count,
            BindCount = parsed.Binds.Count,
            FavoriteCount = XonoticFavorites.Read(parsed, favorites).Count,
            PackageCount = Count(root, "*.pk3", deep: false) + Count(Path.Combine(root, "dlcache"), "*.pk3", deep: false),
            DemoCount = Count(root, "*.dem", deep: false) + Count(Path.Combine(root, "demos"), "*.dem", deep: true),
            LastModifiedUtc = changed,
        };
    }

    private static string? FirstKey(IEnumerable<string> places, params string[] names)
    {
        string[] dirs = places.ToArray();
        foreach (string name in names)
            foreach (string dir in dirs)
                if (new FileInfo(Path.Combine(dir, name)) is { Exists: true, Length: > 0 and <= MaxKeyBytes } file) return file.FullName;
        return null;
    }

    private static int Count(string dir, string pattern, bool deep)
    {
        if (!Directory.Exists(dir)) return 0;
        var how = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = deep, MaxRecursionDepth = 4, MatchCasing = MatchCasing.CaseInsensitive };
        return Directory.EnumerateFiles(dir, pattern, how).Count();
    }
}
