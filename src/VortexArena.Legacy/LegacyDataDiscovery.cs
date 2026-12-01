using System;
using System.Collections.Generic;
using System.IO;

namespace VortexArena.Legacy;

/// <summary>
/// Non-recursive discovery of a stock Xonotic content directory. Only used when the
/// user has not explicitly set legacy_xonotic_data or --legacy-data. Looking for a
/// characteristic data pack (rather than any existing "data" folder) prevents the
/// native game's own asset directory from being misidentified as Xonotic.
/// </summary>
public static class LegacyDataDiscovery
{
    public static string? FindInstalledData() =>
        FindFirstValid(StandardLocations(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.CurrentDirectory,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("XONOTIC_DATA_DIR")));

    /// <summary>Ordered, bounded candidate locations; no filesystem-wide scans.</summary>
    public static IEnumerable<string> StandardLocations(
        string? home, string? workingDirectory, string? executableDirectory,
        string? programFiles, string? programFilesX86, string? environmentOverride)
    {
        if (!string.IsNullOrWhiteSpace(environmentOverride))
            yield return environmentOverride;

        // Linux distribution packages.
        yield return "/usr/share/games/xonotic/data";
        yield return "/usr/share/xonotic/data";
        yield return "/usr/local/share/xonotic/data";
        yield return "/opt/xonotic/data";

        // Portable unpacked installations, common game folders and Steam/Flatpak locations.
        if (!string.IsNullOrWhiteSpace(home))
        {
            foreach (string relative in new[]
            {
                "Xonotic/data",
                "Games/Xonotic/data",
                "Downloads/Xonotic/data",
                ".steam/steam/steamapps/common/Xonotic/data",
                ".steam/root/steamapps/common/Xonotic/data",
                ".local/share/Steam/steamapps/common/Xonotic/data",
                ".var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Xonotic/data",
                "Library/Application Support/Steam/steamapps/common/Xonotic/data",
            })
                yield return Path.Combine(home, relative);
        }

        foreach (string? root in new[] { workingDirectory, executableDirectory })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            yield return Path.Combine(root, "Xonotic", "data");
            yield return Path.Combine(root, "data");
        }

        foreach (string? root in new[] { programFilesX86, programFiles })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            yield return Path.Combine(root, "Xonotic", "data");
            yield return Path.Combine(root, "Steam", "steamapps", "common", "Xonotic", "data");
        }
    }

    /// <summary>
    /// Only accept a recognizably Xonotic installation. A pk3 pack or the checked-out
    /// xonotic-data.pk3dir folder supplies the stock configuration and assets.
    /// </summary>
    public static string? FindFirstValid(IEnumerable<string> candidates)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                string full = Path.GetFullPath(candidate);
                if (!seen.Add(full) || !Directory.Exists(full)) continue;
                if (Directory.Exists(Path.Combine(full, "xonotic-data.pk3dir"))
                    || (File.Exists(Path.Combine(full, "default.cfg"))
                        && File.Exists(Path.Combine(full, "xonotic-client.cfg"))))
                    return full;

                foreach (string pack in Directory.EnumerateFiles(full, "xonotic-*.pk3", SearchOption.TopDirectoryOnly))
                    if (File.Exists(pack)) return full;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Inaccessible candidates must never prevent fallback to the next installation.
            }
        }
        return null;
    }
}
