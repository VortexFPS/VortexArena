using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Formats.Vfs;

namespace VortexArena.Legacy;

/// <summary>
/// Resolves the game data directory a legacy Xonotic session mounts.
///
/// <para>Priority order:</para>
/// <list type="number">
///   <item>An explicit override (<c>--legacy-data</c> or the <c>legacy_xonotic_data</c> cvar) always wins.</item>
///   <item>An auto-detected full Xonotic <c>data</c> directory in conventional install locations (carrying
///         <c>default.cfg</c>, <c>xonotic-client.cfg</c>, and <c>menu.dat</c> / <paramref name="requiredFile"/>)
///         is preferred when installed because it already carries stock maps and compiled QuakeC programs.</item>
///   <item>Vortex Arena's own bundled <c>data</c> directory (<paramref name="bundledDataDir"/>) is used as the
///         default fallback for joining stock Xonotic servers (where the server supplies <c>csprogs.dat</c>
///         and any missing maps on demand).</item>
/// </list>
/// </summary>
public static class LegacyDataResolver
{
    public static bool TryResolve(
        string? configured,
        IEnumerable<string> installedCandidates,
        string? bundledDataDir,
        string? requiredFile,
        string setupHint,
        out string directory,
        out string problem)
    {
        directory = "";
        problem = "";

        string trimmed = (configured ?? "").Trim();
        if (trimmed.Length > 0)
        {
            string full;
            try
            {
                full = Path.GetFullPath(trimmed);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                problem = $"legacy_xonotic_data \"{trimmed}\" is not a usable path. " + setupHint;
                return false;
            }
            if (!Directory.Exists(full))
            {
                problem = $"The Xonotic data folder \"{full}\" does not exist. " + setupHint;
                return false;
            }
            directory = full;
            return true;
        }

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string installedRequired = string.IsNullOrWhiteSpace(requiredFile) ? "menu.dat" : requiredFile!;

        foreach (string rawCandidate in installedCandidates)
        {
            if (TryNormalizeExisting(rawCandidate, seen, out string candidate)
                && HasRequiredFiles(candidate, installedRequired))
            {
                directory = candidate;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(bundledDataDir)
            && TryNormalizeExisting(bundledDataDir!, seen, out string bundled)
            && HasRequiredFiles(bundled, requiredFile))
        {
            directory = bundled;
            return true;
        }

        problem = string.IsNullOrWhiteSpace(requiredFile)
            ? "No Xonotic or Vortex Arena game data was found. " + setupHint
            : $"No Xonotic game data containing {requiredFile} was found. " + setupHint;
        return false;
    }

    private static bool TryNormalizeExisting(string rawPath, HashSet<string> seen, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;
        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim());
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return seen.Add(fullPath) && Directory.Exists(fullPath);
    }

    private static bool HasRequiredFiles(string candidate, string? requiredFile)
    {
        using var files = new VirtualFileSystem();
        if (!files.MountGameDir(candidate))
            return false;
        if (!files.Exists("default.cfg") || !files.Exists("xonotic-client.cfg"))
            return false;
        return string.IsNullOrWhiteSpace(requiredFile) || files.Exists(requiredFile!);
    }
}
