using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net.Demo;

namespace VortexArena.Game.Net;

/// <summary>
/// Where recorded matches (<c>.xgd</c>) live. What the player records or keeps is in <c>demos/</c> and is never
/// touched; matches recorded on their own go to <c>demos/auto/</c>, where only the newest few stay.
/// </summary>
public static class DemoFiles
{
    public const string AutoCvar = "cl_autodemo", KeepCvar = "cl_autodemo_keep", Extension = ".xgd";

    public static string UserRoot => DemoPathResolver.ResolveUserRoot(
        System.Environment.GetEnvironmentVariable(UserPaths.OverrideEnvVar),
        OS.GetUserDataDir());
    public static string Dir => Path.Combine(UserRoot, "demos");
    public static string AutoDir => Path.Combine(Dir, "auto");
    public static string ScriptsDir => Path.Combine(Dir, "scripts");
    public static string TelemetryDir => Path.Combine(UserRoot, "telemetry");

    public static void RegisterDefaults(CvarService c)
    {
        c.Register(AutoCvar, "1", CvarFlags.Save, "record every match played on this computer, to watch again under Media, Demos");
        c.Register(KeepCvar, "20", CvarFlags.Save, "how many automatic recordings to keep before the oldest is deleted");
    }

    // The date first, the way Xonotic names its recordings: it sorts, and no two matches start in the same second.
    public static string ServerName(string map, DateTime now) => $"demos/{now:yyyy-MM-dd_HH-mm-ss}_{Safe(map)}";
    public static string AutoName(string map, DateTime now) => $"demos/auto/{now:yyyy-MM-dd_HH-mm-ss}_{Safe(map)}";

    private static string Safe(string map)
    {
        string file = Path.GetFileNameWithoutExtension(map.Replace('\\', '/'));
        return string.Concat(file.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
    }

    public static bool IsAuto(string path) => string.Equals(Path.GetFullPath(Path.GetDirectoryName(path) ?? ""), Path.GetFullPath(AutoDir), StringComparison.OrdinalIgnoreCase);

    public static IEnumerable<string> All()
    {
        try { return Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*" + Extension, SearchOption.AllDirectories) : Array.Empty<string>(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>Deletes the oldest automatic recordings until <paramref name="keep"/> are left.</summary>
    public static void Prune(int keep)
    {
        if (!Directory.Exists(AutoDir)) return;
        foreach (string old in Oldest(Directory.GetFiles(AutoDir, "*" + Extension), keep))
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { GD.Print($"[Demo] could not delete {old}: {e.Message}"); }
    }

    /// <summary>The files over the limit. Their names start with the date, so the order of names is the order of age.</summary>
    public static IEnumerable<string> Oldest(IEnumerable<string> files, int keep) =>
        files.OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(Math.Max(0, keep));

    /// <summary>Moves an automatic recording to where nothing deletes it. Returns its new path, or null.</summary>
    public static string? Keep(string path)
    {
        try
        {
            string to = Path.Combine(Dir, Path.GetFileName(path));
            File.Move(path, to);
            return to;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { GD.PrintErr($"[Demo] could not keep {path}: {e.Message}"); return null; }
    }
}
