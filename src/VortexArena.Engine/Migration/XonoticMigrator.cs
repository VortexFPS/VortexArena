using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Migration;

/// <summary>What the player ticked.</summary>
public sealed class MigrationSelection
{
    public HashSet<MigrationCategory> Categories { get; init; } = new();
    /// <summary>Replace an identity key that is here already. The old one is kept beside it under another name.</summary>
    public bool OverwriteIdentityKeys { get; init; }

    public bool Has(MigrationCategory category) => Categories.Contains(category);

    public static MigrationSelection Everything => new() { Categories = Enum.GetValues<MigrationCategory>().ToHashSet() };
}

public sealed record MigrationResult
{
    /// <summary>Settings taken over under their own name.</summary>
    public int AppliedCvars { get; init; }
    public int RemappedCvars { get; init; }
    public int BindsApplied { get; init; }
    public int FavoritesAdded { get; init; }
    /// <summary>Key files copied, by name.</summary>
    public IReadOnlyList<string> KeysCopied { get; init; } = Array.Empty<string>();
    /// <summary>Entries of the chosen categories that were left out, for the reasons in the plan.</summary>
    public int Skipped { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>Carries out a <see cref="XonoticMigrationPlan"/>. The Xonotic folder is only ever read.</summary>
public static class XonoticMigrator
{
    /// <param name="bind">Puts a command on a key, both as the plan's <see cref="BindMigrationEntry"/> names them.</param>
    /// <param name="keyDirectory">Where identity keys go; null when there is no place for them.</param>
    public static MigrationResult Apply(XonoticMigrationPlan plan, MigrationSelection selection, CvarService targetCvars,
        Action<string, string>? bind = null, string? keyDirectory = null)
    {
        int applied = 0, remapped = 0, binds = 0, favorites = 0;
        var warnings = new List<string>();

        void Save(string name, string value)
        {
            targetCvars.Set(name, value);
            targetCvars.MarkArchived(name);
        }

        foreach (CvarMigrationEntry entry in plan.Cvars)
        {
            if (!selection.Has(entry.Category) || entry.Disposition is not (MigrationDisposition.Apply or MigrationDisposition.Remap)) continue;
            Save(entry.TargetName, entry.SourceValue);
            if (targetCvars.GetString(entry.TargetName) != entry.SourceValue) warnings.Add($"{entry.TargetName} cannot be changed and kept its value.");
            else if (entry.Disposition == MigrationDisposition.Remap) remapped++;
            else applied++;
        }

        if (selection.Has(MigrationCategory.Controls))
        {
            BindMigrationEntry[] wanted = plan.Binds.Where(b => b.Disposition == MigrationDisposition.Apply).ToArray();
            if (bind is null && wanted.Length > 0) warnings.Add("The keys could not be set.");
            else foreach (BindMigrationEntry entry in wanted) { bind!(entry.TargetKey, entry.Command); binds++; }
        }

        if (selection.Has(MigrationCategory.Favorites))
        {
            // Read again: the list may have grown since the plan was made.
            var list = XonoticFavorites.Split(targetCvars.Has(XonoticFavorites.Cvar) ? targetCvars.GetString(XonoticFavorites.Cvar) : "").ToList();
            HashSet<string> have = list.Select(XonoticFavorites.Normalize).ToHashSet(StringComparer.Ordinal);
            foreach (FavoriteMigrationEntry entry in plan.Favorites)
            {
                string address = XonoticFavorites.Normalize(entry.Address);
                if (entry.Disposition != MigrationDisposition.Apply || !have.Add(address)) continue;
                list.Add(address);
                favorites++;
            }
            if (favorites > 0) Save(XonoticFavorites.Cvar, string.Join(' ', list));
        }

        IReadOnlyList<string> keys = selection.Has(MigrationCategory.IdentityKeys)
            ? CopyKeys(plan.IdentityKeys, keyDirectory, selection.OverwriteIdentityKeys, warnings) : Array.Empty<string>();

        return new MigrationResult
        {
            AppliedCvars = applied,
            RemappedCvars = remapped,
            BindsApplied = binds,
            FavoritesAdded = favorites,
            KeysCopied = keys,
            Skipped = selection.Categories.Sum(c => plan.Counts(c).Skipped) - (plan.IdentityKeys.NeedsOverwrite && keys.Count > 0 ? 1 : 0),
            Warnings = warnings,
        };
    }

    // ------------------------------------------------------------------------------------------------- key files

    // Warnings name files and never say what is in them. An exception's text is not passed on: it can hold a full path.
    private static IReadOnlyList<string> CopyKeys(IdentityKeyMigration keys, string? directory, bool overwrite, List<string> warnings)
    {
        if (keys.SecretKeyPath is not { } secret || keys.Disposition == MigrationDisposition.AlreadySame) return Array.Empty<string>();
        if (directory is null) { warnings.Add("The identity key was not copied: there is no folder for it."); return Array.Empty<string>(); }

        string secretName = Path.GetFileName(secret);
        var staged = new List<(string Temp, string Final)>();
        var aside = new List<(string Backup, string Final)>();
        var placed = new List<string>();
        try
        {
            string[] here = XonoticDiscovery.SecretKeyNames.Select(n => Path.Combine(directory, n)).Where(File.Exists).ToArray();
            if (here.Length > 0 && !overwrite)
            {
                warnings.Add("The identity key was not copied: a different one is here already, and it was kept.");
                return Array.Empty<string>();
            }
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            staged.Add((Stage(secret, directory), Path.Combine(directory, secretName)));
            var replaced = new List<string>(here);
            string publicTarget = Path.Combine(directory, XonoticDiscovery.PublicKeyName);
            if (keys.PublicKeyPath is { } pub && (overwrite || !File.Exists(publicTarget)))
            {
                staged.Add((Stage(pub, directory), publicTarget));
                if (File.Exists(publicTarget)) replaced.Add(publicTarget);
            }

            // Everything is on disk beside its place by now, so what follows is only renaming.
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            foreach (string old in replaced)
            {
                string backup = $"{old}.before-import-{stamp}";
                for (int n = 2; File.Exists(backup); n++) backup = $"{old}.before-import-{stamp}-{n}";
                File.Move(old, backup);
                aside.Add((backup, old));
            }
            foreach ((string temp, string final) in staged) { File.Move(temp, final, overwrite: false); placed.Add(final); }

            if (aside.Count > 0) warnings.Add($"Your previous identity key was kept as {string.Join(" and ", aside.Select(a => Path.GetFileName(a.Backup)))}.");
            return placed.Select(p => Path.GetFileName(p)).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or System.Security.SecurityException or PlatformNotSupportedException)
        {
            // Back to how it was: a player with half a key pair is nobody.
            foreach (string p in placed) Try(() => File.Delete(p));
            foreach ((string backup, string final) in aside) Try(() => File.Move(backup, final, overwrite: false));
            warnings.Add($"The identity key {secretName} could not be copied ({e.GetType().Name}). Nothing was changed.");
            return Array.Empty<string>();
        }
        finally
        {
            foreach ((string temp, _) in staged) Try(() => File.Delete(temp));
        }
    }

    /// <summary>Copy a file to a new one beside its final place that only this user can open, from its first byte on.</summary>
    private static string Stage(string source, string directory)
    {
        using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (from.Length is 0 or > XonoticDiscovery.MaxKeyBytes) throw new InvalidOperationException();
        string temp = Path.Combine(directory, $".{Path.GetFileName(source)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using FileStream to = CreatePrivate(temp);
            from.CopyTo(to);
            to.Flush(flushToDisk: true);
        }
        catch
        {
            Try(() => File.Delete(temp));
            throw;
        }
        return temp;
    }

    private static FileStream CreatePrivate(string path) => OperatingSystem.IsWindows()
        ? CreatePrivateWindows(path)
        : new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivateWindows(string path)
    {
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var rights = new FileSecurity();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);   // nothing from the folder above
        foreach (SecurityIdentifier who in new[] { me.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            rights.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, rights);
    }

    private static void Try(Action what)
    {
        try { what(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
