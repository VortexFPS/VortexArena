using System.Globalization;
using System.Security.Cryptography;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Migration;

/// <summary><see cref="Other"/> holds settings no part of the import covers; everything in it is skipped.</summary>
public enum MigrationCategory { Identity, Controls, Audio, HudCrosshair, Video, Favorites, IdentityKeys, Other }

public enum MigrationDisposition
{
    /// <summary>Taken over under the same name.</summary>
    Apply,
    /// <summary>Taken over under another name.</summary>
    Remap,
    /// <summary>Already like this here.</summary>
    AlreadySame,
    Skip,
}

/// <summary>What happens to one setting, and why. A secret value is never in here, only <see cref="XonoticConfigAnalyzer.Hidden"/>.</summary>
public sealed record CvarMigrationEntry(
    string SourceName, string TargetName, string SourceValue, string CurrentValue,
    MigrationCategory Category, MigrationDisposition Disposition, string Reason);

/// <param name="Key">The key as Xonotic names it.</param>
/// <param name="TargetKey">The key as this game's bind table names it.</param>
public sealed record BindMigrationEntry(string Key, string TargetKey, string Command, string CurrentCommand, MigrationDisposition Disposition, string Reason);

public sealed record FavoriteMigrationEntry(string Address, MigrationDisposition Disposition, string Reason);

/// <summary>The player's identity key files: where they are and whether one is here already. Never what is in them.</summary>
public sealed record IdentityKeyMigration(string? SecretKeyPath, string? PublicKeyPath, bool ExistsInTarget, MigrationDisposition Disposition, string Reason)
{
    public bool Found => SecretKeyPath is not null;
    /// <summary>A different key is here already; only an explicit choice replaces it.</summary>
    public bool NeedsOverwrite => Found && ExistsInTarget && Disposition == MigrationDisposition.Skip;
}

public readonly record struct MigrationCounts(int Total, int Apply, int Remapped, int AlreadySame, int Skipped)
{
    public int Migrating => Apply + Remapped;
}

/// <summary>Everything found in one Xonotic folder and what is to be done with it. Making one changes nothing.</summary>
public sealed class XonoticMigrationPlan
{
    public required DetectedXonoticInstall Install { get; init; }
    public required IReadOnlyList<CvarMigrationEntry> Cvars { get; init; }
    public required IReadOnlyList<BindMigrationEntry> Binds { get; init; }
    public required IReadOnlyList<FavoriteMigrationEntry> Favorites { get; init; }
    public required IdentityKeyMigration IdentityKeys { get; init; }
    /// <summary>Things about the files themselves the player should know.</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    /// <summary>Everything in a category counted together: settings and binds for the controls, addresses for the favorites.</summary>
    public MigrationCounts Counts(MigrationCategory category) => Tally(Dispositions(category));
    public MigrationCounts BindCounts => Tally(Binds.Select(b => b.Disposition));
    public MigrationCounts Totals => Tally(Enum.GetValues<MigrationCategory>().SelectMany(Dispositions));

    private IEnumerable<MigrationDisposition> Dispositions(MigrationCategory category)
    {
        IEnumerable<MigrationDisposition> cvars = Cvars.Where(c => c.Category == category).Select(c => c.Disposition);
        return category switch
        {
            MigrationCategory.Controls => cvars.Concat(Binds.Select(b => b.Disposition)),
            MigrationCategory.Favorites => cvars.Concat(Favorites.Select(f => f.Disposition)),
            MigrationCategory.IdentityKeys when IdentityKeys.Found => cvars.Append(IdentityKeys.Disposition),
            _ => cvars,
        };
    }

    private static MigrationCounts Tally(IEnumerable<MigrationDisposition> all)
    {
        int[] n = new int[4];
        foreach (MigrationDisposition d in all) n[(int)d]++;
        return new MigrationCounts(n.Sum(), n[(int)MigrationDisposition.Apply], n[(int)MigrationDisposition.Remap], n[(int)MigrationDisposition.AlreadySame], n[(int)MigrationDisposition.Skip]);
    }
}

/// <summary>What the analyzer cannot know by itself. Each may be left out.</summary>
public sealed class MigrationContext
{
    /// <summary>DarkPlaces key name → the name the bind table uses, or null for a key this game never sees.</summary>
    public Func<string, string?>? ResolveKey { get; init; }
    /// <summary>The command now on a bind-table key.</summary>
    public Func<string, string>? CurrentBind { get; init; }
    /// <summary>Whether a console command or alias exists, beyond the ones every version has.</summary>
    public Func<string, bool>? IsKnownCommand { get; init; }
    /// <summary>The folder this game keeps identity keys in.</summary>
    public string? KeyDirectory { get; init; }
}

/// <summary>Compares a Xonotic folder with this game's settings and plans what to take over.</summary>
public static class XonoticConfigAnalyzer
{
    public const string Hidden = "(hidden)";
    public const string LegacyModelReason = "Preserved for Legacy Xonotic servers while keeping Vortex Arena's procedural playermodel default";

    /// <summary>Settings that live on under another name here.</summary>
    public static readonly IReadOnlyDictionary<string, string> Remaps = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["_cl_playermodel"] = "_cl_legacy_playermodel",
        ["_cl_playerskin"] = "_cl_legacy_playerskin",
    };

    private const int MaxValue = 4096;

    private readonly record struct Rule(string Pattern, MigrationCategory Category, string? Skip = null);

    // First match wins; a pattern is a whole name, or a start with * after it (and an end after that).
    private static readonly Rule[] Rules =
    {
        // ---- never taken over
        new("rcon_*", MigrationCategory.Other, "Remote-control settings and passwords stay with the game they were made for."),
        new("crypto_*", MigrationCategory.Other, "Belongs to DarkPlaces' own encryption. Your identity key is moved as a file instead."),
        new("sv_curl_*", MigrationCategory.Other, "Download settings of a server, not of a player."),
        new("cl_curl_*", MigrationCategory.Other, "Download settings of the DarkPlaces engine."),
        new("sys_*", MigrationCategory.Other, "Tuned for the DarkPlaces program itself."),
        new("fs_*", MigrationCategory.Other, "Describes Xonotic's own files and folders."),
        new("prvm_*", MigrationCategory.Other, "A setting of the QuakeC interpreter, which Vortex Arena does not run its game on."),
        new("net_address*", MigrationCategory.Other, "A network address of this computer that only the old setup used."),
        new("gl_*", MigrationCategory.Video, "An OpenGL setting of the DarkPlaces renderer. Vortex Arena draws with a different one."),
        new("vid_gl*", MigrationCategory.Video, "An OpenGL setting of the DarkPlaces renderer. Vortex Arena draws with a different one."),
        new("r_glsl_*", MigrationCategory.Video, "A shader setting of the DarkPlaces renderer. Vortex Arena draws with a different one."),
        new("r_shadow_*", MigrationCategory.Video, "Lights and shadows work differently here. Choose a quality level in Settings instead."),
        new("r_ambient", MigrationCategory.Video, "Lighting works differently here, and the old value would wash maps out."),
        new("vid_width", MigrationCategory.Video, "The window size is chosen for this screen."),
        new("vid_height", MigrationCategory.Video, "The window size is chosen for this screen."),
        new("vid_bitsperpixel", MigrationCategory.Video, "The color depth is chosen for this screen."),
        new("vid_samples", MigrationCategory.Video, "Edge smoothing works differently here and costs a different amount."),
        new("hud_configure*", MigrationCategory.HudCrosshair, "Belongs to Xonotic's HUD editor, not to how the HUD looks."),
        new("_hud_*", MigrationCategory.HudCrosshair, "Something Xonotic's HUD editor remembered between two starts."),

        // ---- who you are
        new("_cl_name", MigrationCategory.Identity),
        new("_cl_color", MigrationCategory.Identity),
        new("cl_allow_uidtracking", MigrationCategory.Identity),
        new("cl_allow_uid2name", MigrationCategory.Identity),
        new("cl_allow_uidranking", MigrationCategory.Identity),
        new("_cl_playermodel", MigrationCategory.Identity),
        new("_cl_playerskin", MigrationCategory.Identity),

        // ---- controls
        new("sensitivity", MigrationCategory.Controls),
        new("m_pitch", MigrationCategory.Controls),
        new("m_yaw", MigrationCategory.Controls),
        new("m_filter", MigrationCategory.Controls),
        new("m_accelerate*", MigrationCategory.Controls),
        new("fov", MigrationCategory.Controls),
        new("cl_zoomfactor", MigrationCategory.Controls),
        new("cl_zoomspeed", MigrationCategory.Controls),
        new("cl_zoomsensitivity", MigrationCategory.Controls),
        new("cl_autoswitch*", MigrationCategory.Controls),
        new("cl_weaponpriority*", MigrationCategory.Controls),
        new("cl_gunalign", MigrationCategory.Controls),
        new("chase_*", MigrationCategory.Controls),
        new("cl_movement_track_canjump", MigrationCategory.Controls),
        new("cl_autodemo*", MigrationCategory.Controls),
        new("in_pitch_*", MigrationCategory.Controls),
        new("userbind*", MigrationCategory.Controls),   // what the "+userbind 1" on a key does

        // ---- sound
        new("mastervolume", MigrationCategory.Audio),
        new("volume", MigrationCategory.Audio),
        new("bgmvolume", MigrationCategory.Audio),
        new("snd_staticvolume", MigrationCategory.Audio),
        new("snd_channel*volume", MigrationCategory.Audio),
        new("snd_mutewhenidle", MigrationCategory.Audio),
        new("con_chatsound*", MigrationCategory.Audio),
        new("cl_hitsound*", MigrationCategory.Audio),
        new("cl_announcer*", MigrationCategory.Audio),
        new("snd_*", MigrationCategory.Audio, "Tuned for the DarkPlaces sound mixer and your old sound device."),

        // ---- HUD
        new("crosshair*", MigrationCategory.HudCrosshair),
        new("hud_*", MigrationCategory.HudCrosshair),
        new("con_chat*", MigrationCategory.HudCrosshair),
        new("con_notify*", MigrationCategory.HudCrosshair),
        new("notification_*", MigrationCategory.HudCrosshair),
        new("showfps", MigrationCategory.HudCrosshair),
        new("showspeed", MigrationCategory.HudCrosshair),
        new("showtopspeed", MigrationCategory.HudCrosshair),
        new("showtime", MigrationCategory.HudCrosshair),
        new("showdate", MigrationCategory.HudCrosshair),
        new("g_waypointsprite_*", MigrationCategory.HudCrosshair),
        new("cl_shownames*", MigrationCategory.HudCrosshair),

        // ---- picture
        new("vid_vsync", MigrationCategory.Video),
        new("cl_maxfps", MigrationCategory.Video),
        new("cl_maxidlefps", MigrationCategory.Video),
        new("v_brightness", MigrationCategory.Video),
        new("v_contrast", MigrationCategory.Video),
        new("v_gamma", MigrationCategory.Video),
        new("r_drawviewmodel", MigrationCategory.Video),
        new("r_bloom", MigrationCategory.Video),
        new("r_coronas*", MigrationCategory.Video),
        new("r_motionblur", MigrationCategory.Video),
        new("r_damageblur", MigrationCategory.Video),
        new("r_drawdecals*", MigrationCategory.Video),
        new("r_drawparticles*", MigrationCategory.Video),
        new("vid_*", MigrationCategory.Video, "Describes the old screen and window, not this one."),
        new("r_*", MigrationCategory.Video, "A detail of the DarkPlaces renderer. Choose a quality level in Settings instead."),

        // ---- the rest, with a better answer than "not covered"
        new("sv_*", MigrationCategory.Other, "A server setting, not a player's own."),
        new("g_*", MigrationCategory.Other, "A rule of a match, which the server decides."),
        new("menu_*", MigrationCategory.Other, "Something Xonotic's menu remembered."),
        new("_menu_*", MigrationCategory.Other, "Something Xonotic's menu remembered."),
        new("joy*", MigrationCategory.Other, "Gamepads are set up differently here. See Settings, Gamepad."),
    };

    public static XonoticMigrationPlan Analyze(DetectedXonoticInstall install, CvarService cvars, MigrationContext? context = null)
    {
        context ??= new MigrationContext();
        XonoticConfig config = XonoticConfig.Load(install.ConfigPath, install.AutoexecPath);

        var notes = new List<string>();
        foreach (string file in config.Unreadable) notes.Add($"{file} could not be read, so nothing in it is listed.");
        if (config.ExecutedFiles.Count > 0)
            notes.Add($"Your settings also load other files ({string.Join(", ", config.ExecutedFiles.Select(f => Path.GetFileName(f)).Distinct().Take(4))}). Those are not read.");
        if (config.Aliases.Count > 0)
            notes.Add("Your own aliases are not moved, because they can run anything. Copy them by hand if you miss them.");

        return new XonoticMigrationPlan
        {
            Install = install,
            Cvars = config.Cvars.Where(c => c.Key != XonoticFavorites.Cvar)
                .Select(c => Judge(c.Key, c.Value.Value, cvars))
                .OrderBy(e => e.Category).ThenBy(e => e.SourceName, StringComparer.OrdinalIgnoreCase).ToList(),
            Binds = JudgeBinds(config, context),
            Favorites = JudgeFavorites(XonoticFavorites.Read(config, install.FavoritesPath), cvars),
            IdentityKeys = JudgeKeys(install, context.KeyDirectory),
            Notes = notes,
        };
    }

    // ------------------------------------------------------------------------------------------------- settings

    private static CvarMigrationEntry Judge(string name, string raw, CvarService cvars)
    {
        Rule? rule = Array.FindIndex(Rules, r => Matches(r.Pattern, name)) is >= 0 and var at ? Rules[at] : null;
        MigrationCategory category = rule?.Category ?? MigrationCategory.Other;
        bool secret = IsSecret(name) || MentionsSecret(raw) || cvars.IsPrivate(name);
        string target = Remaps.GetValueOrDefault(name, name);
        bool known = cvars.Has(target), remap = target != name;
        string current = !known ? "" : secret || cvars.IsPrivate(target) ? Hidden : cvars.GetString(target);

        CvarMigrationEntry As(MigrationDisposition what, string reason, string? value = null) =>
            new(name, target, secret ? Hidden : value ?? raw, current, category, what, reason);
        CvarMigrationEntry Skip(string reason) => As(MigrationDisposition.Skip, reason);

        if (secret) return Skip(rule?.Skip ?? "Holds a password or another secret, which is never copied or shown.");
        if (rule?.Skip is { } why) return Skip(why);
        if (!known && !remap) return Skip("Vortex Arena has no setting with this name.");
        if (rule is null) return Skip("Not part of the import. It keeps its Vortex Arena value, and you can change it in the console.");
        if (!XonoticConfig.TryLiteral(raw, out string value)) return Skip("Takes its value from another setting, which only running the file could tell.");
        if (value.Length > MaxValue || value.Any(char.IsControl)) return Skip("The value is damaged or far too long.");
        if (name == "_cl_name" && value.Trim().Length == 0) return Skip("No name was set in Xonotic.");
        if (Same(value, current) && known) return As(MigrationDisposition.AlreadySame, "Already the same here.", value);
        return remap ? As(MigrationDisposition.Remap, LegacyModelReason, value) : As(MigrationDisposition.Apply, "Works the same way here.", value);
    }

    private static bool Matches(string pattern, string name)
    {
        int star = pattern.IndexOf('*');
        return star < 0 ? name == pattern
            : name.Length >= pattern.Length - 1 && name.StartsWith(pattern[..star], StringComparison.Ordinal) && name.EndsWith(pattern[(star + 1)..], StringComparison.Ordinal);
    }

    private static bool Same(string a, string b) => a == b
        || double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
        && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) && Math.Abs(x - y) < 1e-6;

    private static bool IsSecret(string name) =>
        MentionsSecret(name) || name.StartsWith("crypto_", StringComparison.Ordinal) || name.StartsWith("rcon_", StringComparison.Ordinal);

    private static bool MentionsSecret(string text) =>
        text.Contains("password", StringComparison.OrdinalIgnoreCase) || text.Contains("passwd", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------------------------------------- binds

    private static List<BindMigrationEntry> JudgeBinds(XonoticConfig config, MigrationContext context)
    {
        var all = new List<BindMigrationEntry>();
        foreach ((string key, XonoticConfig.Setting bad) in config.MalformedBinds)
            all.Add(new BindMigrationEntry(key, "", MentionsSecret(bad.Value) ? Hidden : bad.Value, "", MigrationDisposition.Skip, "The line is incomplete."));

        var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, XonoticConfig.Setting bind) in config.Binds)
        {
            string command = bind.Value;
            string? named = XonoticBinds.Canonical(key), target = named is null ? null : context.ResolveKey is { } resolve ? resolve(named) : named;
            string current = target is null ? "" : context.CurrentBind?.Invoke(target) ?? "";
            string shown = MentionsSecret(command) ? Hidden : command, was = MentionsSecret(current) ? Hidden : current;
            BindMigrationEntry As(MigrationDisposition what, string reason) => new(key, target ?? "", shown, was, what, reason);

            BindMigrationEntry entry =
                XonoticBinds.IsEmpty(command) ? As(MigrationDisposition.Skip, "Nothing is on this key.")
                : target is null ? As(MigrationDisposition.Skip, key.StartsWith("JOY", StringComparison.OrdinalIgnoreCase)
                    ? "Gamepad buttons have names here instead of numbers, so there is no telling which one this was."
                    : "Vortex Arena does not know this key.")
                : shown == Hidden ? As(MigrationDisposition.Skip, "Holds a password, which is never copied or shown.")
                : command.Length > MaxValue || command.Any(char.IsControl) ? As(MigrationDisposition.Skip, "The command is damaged or far too long.")
                : string.Equals(command, current, StringComparison.OrdinalIgnoreCase) ? As(MigrationDisposition.AlreadySame, "Already on this key.")
                : XonoticBinds.UnknownCommand(command, context.IsKnownCommand) is { } unknown ? As(MigrationDisposition.Skip, config.Aliases.Contains(unknown)
                    ? $"Runs your own alias \"{unknown}\", which is not moved."
                    : $"Vortex Arena has no command \"{unknown}\".")
                : As(MigrationDisposition.Apply, current.Length == 0 ? "This key is free here." : "Replaces what is on this key now.");

            // Two of Xonotic's names can be one key here. The later line counts, as it does when a file is run.
            if (entry.Disposition != MigrationDisposition.Skip && taken.TryGetValue(target!, out int earlier))
                all[earlier] = all[earlier] with { Disposition = MigrationDisposition.Skip, Reason = "A later line puts something else on this key." };
            if (entry.Disposition != MigrationDisposition.Skip) taken[target!] = all.Count;
            all.Add(entry);
        }
        return all;
    }

    // ------------------------------------------------------------------------------------------------- the rest

    private static List<FavoriteMigrationEntry> JudgeFavorites(IReadOnlyList<string> addresses, CvarService cvars)
    {
        string now = cvars.Has(XonoticFavorites.Cvar) ? cvars.GetString(XonoticFavorites.Cvar) : "";
        HashSet<string> have = XonoticFavorites.Split(now).Select(XonoticFavorites.Normalize).ToHashSet(StringComparer.Ordinal);
        return addresses.Select(a => have.Contains(XonoticFavorites.Normalize(a))
            ? new FavoriteMigrationEntry(a, MigrationDisposition.AlreadySame, "Already one of your favorites.")
            : new FavoriteMigrationEntry(a, MigrationDisposition.Apply, "Added to your favorites.")).ToList();
    }

    private static IdentityKeyMigration JudgeKeys(DetectedXonoticInstall install, string? directory)
    {
        if (install.SecretKeyPath is not { } secret)
            return new IdentityKeyMigration(null, install.PublicKeyPath, false, MigrationDisposition.Skip, "There is no identity key in this folder.");
        string[] here = directory is null ? [] : XonoticDiscovery.SecretKeyNames.Select(n => Path.Combine(directory, n)).Where(File.Exists).ToArray();
        IdentityKeyMigration As(MigrationDisposition what, string reason) => new(secret, install.PublicKeyPath, here.Length > 0, what, reason);
        if (here.Length == 0) return As(MigrationDisposition.Apply, "Keeps you the same player on servers that know you by this key.");
        return here.Any(h => SameFile(h, secret))
            ? As(MigrationDisposition.AlreadySame, "This key is here already.")
            : As(MigrationDisposition.Skip, "A different identity key is here already. It is kept unless you choose to replace it.");
    }

    private static bool SameFile(string a, string b)
    {
        byte[] x = [], y = [];
        try
        {
            if (new FileInfo(a).Length > XonoticDiscovery.MaxKeyBytes) return false;
            (x, y) = (File.ReadAllBytes(a), File.ReadAllBytes(b));
            return CryptographicOperations.FixedTimeEquals(x, y);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally { CryptographicOperations.ZeroMemory(x); CryptographicOperations.ZeroMemory(y); }
    }
}
