using System;
using System.IO;

namespace VortexArena.Net.Demo;

/// <summary>
/// Resolves writable demo/telemetry roots and relative demo names while honoring <c>VORTEX_USERDIR</c>
/// isolation (perf captures, CI, and sandboxed profiles) without moving existing player demos out of
/// Godot's default <c>user://</c> directory when <c>VORTEX_USERDIR</c> is unset.
/// </summary>
public static class DemoPathResolver
{
    public const string UserDirEnvVar = "VORTEX_USERDIR";

    public static string ResolveUserRoot(string? vortexUserDirOverride, string fallbackUserDataDir)
    {
        if (!string.IsNullOrWhiteSpace(vortexUserDirOverride))
            return Path.GetFullPath(vortexUserDirOverride.Trim());
        return fallbackUserDataDir;
    }

    public static string ResolveDemosDir(string? vortexUserDirOverride, string fallbackUserDataDir)
        => Path.Combine(ResolveUserRoot(vortexUserDirOverride, fallbackUserDataDir), "demos");

    public static string ResolveDemoPath(string name, string? vortexUserDirOverride, string fallbackUserDataDir)
    {
        name = name.Trim().Replace('\\', '/');
        if (name.StartsWith("demos/", StringComparison.OrdinalIgnoreCase))
            name = name["demos/".Length..];
        if (!name.EndsWith(".xgd", StringComparison.OrdinalIgnoreCase))
            name += ".xgd";
        if (Path.IsPathRooted(name))
            return name;
        return Path.Combine(ResolveDemosDir(vortexUserDirOverride, fallbackUserDataDir), name);
    }
}
