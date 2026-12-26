using System.Numerics;
using VortexArena.Common.Menu;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Vmap;

/// <summary>Which concrete map format a map name or path resolved to.</summary>
public enum ResolvedMapKind
{
    None = 0,
    Bsp = 1,
    Vmap = 2,
}

/// <summary>
/// Result of resolving a map name or path against the mounted <see cref="VirtualFileSystem"/> and optional
/// user-saved <c>.vmap</c> directory.
/// </summary>
/// <param name="Kind">Whether a <c>.bsp</c>, a <c>.vmap</c>, or nothing was found.</param>
/// <param name="Stem">Bare map name without directory prefix or extension (e.g. <c>"stormkeep"</c>).</param>
/// <param name="Path">Resolved VFS virtual path or OS filesystem path (see <paramref name="IsFileSystemPath"/>).</param>
/// <param name="IsFileSystemPath">True when <paramref name="Path"/> is an OS disk path rather than a VFS vpath.</param>
public readonly record struct ResolvedMap(
    ResolvedMapKind Kind,
    string Stem,
    string Path,
    bool IsFileSystemPath);

/// <summary>
/// Godot-free map discovery, resolution, and loading helper for <c>.vmap</c> maps alongside <c>.bsp</c> maps
/// (backlog P5).
///
/// <para><b>Precedence rules:</b>
/// <list type="bullet">
///   <item>An explicit <c>.vmap</c> path (disk file/dir, VFS path, or user package) resolves to <c>.vmap</c>
///     and never falls back to <c>.bsp</c>.</item>
///   <item>An explicit <c>.bsp</c> path resolves to <c>.bsp</c> and never falls back to <c>.vmap</c>.</item>
///   <item>A bare map name prefers <c>maps/&lt;name&gt;.bsp</c> when present (keeping shipped BSP loading 100%
///     untouched), and falls back to <c>maps/&lt;name&gt;.vmap</c> (VFS or user package) when no <c>.bsp</c>
///     exists.</item>
/// </list></para>
/// </summary>
public static class VmapMapSource
{
    /// <summary>
    /// Resolve <paramref name="mapNameOrPath"/> against <paramref name="vfs"/> and an optional user-package
    /// lookup (e.g. <c>VmapService.FindPackage</c>).
    /// </summary>
    public static ResolvedMap Resolve(
        string? mapNameOrPath,
        VirtualFileSystem? vfs,
        Func<string, string?>? userVmapLookup = null)
    {
        if (string.IsNullOrWhiteSpace(mapNameOrPath))
            return default;

        string raw = mapNameOrPath.Trim();
        string norm = raw.Replace('\\', '/');

        // 1. Explicit .vmap request: direct disk path -> VFS -> user package. Never falls back to .bsp.
        if (norm.EndsWith(VmapPackage.Extension, StringComparison.OrdinalIgnoreCase))
        {
            string stem = ExtractLeafStem(norm, VmapPackage.Extension);
            if (File.Exists(raw) || Directory.Exists(raw))
                return new ResolvedMap(ResolvedMapKind.Vmap, stem, System.IO.Path.GetFullPath(raw), IsFileSystemPath: true);

            if (vfs is not null)
            {
                foreach (string candidate in VfsCandidates(norm, VmapPackage.Extension))
                {
                    if (vfs.Exists(candidate))
                        return new ResolvedMap(ResolvedMapKind.Vmap, stem, candidate, IsFileSystemPath: false);
                }
            }

            if (TryLookupUserVmap(stem, userVmapLookup) is { } userPath)
                return new ResolvedMap(ResolvedMapKind.Vmap, stem, userPath, IsFileSystemPath: true);

            return default;
        }

        // 2. Explicit .bsp request: VFS only. Never falls back to .vmap.
        if (norm.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase))
        {
            string stem = ExtractLeafStem(norm, ".bsp");
            if (vfs is not null)
            {
                foreach (string candidate in VfsCandidates(norm, ".bsp"))
                {
                    if (vfs.Exists(candidate))
                        return new ResolvedMap(ResolvedMapKind.Bsp, stem, candidate, IsFileSystemPath: false);
                }
            }
            return default;
        }

        // 3. Bare map name: prefer .bsp when present, then fall back to .vmap (VFS, then user package).
        string bareStem = InstalledMaps.Stem(norm);
        if (vfs is not null)
        {
            foreach (string candidate in VfsCandidates(norm, ".bsp"))
            {
                if (vfs.Exists(candidate))
                    return new ResolvedMap(ResolvedMapKind.Bsp, bareStem, candidate, IsFileSystemPath: false);
            }
            foreach (string candidate in VfsCandidates(norm, VmapPackage.Extension))
            {
                if (vfs.Exists(candidate))
                    return new ResolvedMap(ResolvedMapKind.Vmap, bareStem, candidate, IsFileSystemPath: false);
            }
        }

        if (TryLookupUserVmap(bareStem, userVmapLookup) is { } savedPath)
            return new ResolvedMap(ResolvedMapKind.Vmap, bareStem, savedPath, IsFileSystemPath: true);

        return default;
    }

    /// <summary>True when <paramref name="mapNameOrPath"/> resolves to either a <c>.bsp</c> or a <c>.vmap</c>.</summary>
    public static bool MapExists(
        string? mapNameOrPath,
        VirtualFileSystem? vfs,
        Func<string, string?>? userVmapLookup = null)
        => Resolve(mapNameOrPath, vfs, userVmapLookup).Kind != ResolvedMapKind.None;

    /// <summary>
    /// Enumerate all playable map stems installed directly under <c>maps/</c> across both <c>.bsp</c> and
    /// <c>.vmap</c> files in <paramref name="vfs"/>, sorted and de-duplicated case-insensitively.
    /// </summary>
    public static IReadOnlyList<string> DiscoverInstalledMaps(VirtualFileSystem? vfs)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (vfs is not null)
        {
            foreach (string vpath in vfs.Find("maps/", "bsp"))
            {
                if (InstalledMaps.BspName(vpath) is { } name)
                    found.Add(name);
            }
            foreach (string vpath in vfs.Find("maps/", "vmap"))
            {
                if (InstalledMaps.VmapName(vpath) is { } name)
                    found.Add(name);
            }
        }
        return new List<string>(found);
    }

    /// <summary>
    /// Load a resolved <c>.vmap</c> document via <see cref="VmapPackage.Read"/> (disk path or VFS bytes).
    /// </summary>
    public static VmapDocument Read(ResolvedMap resolved, VirtualFileSystem? vfs)
    {
        if (resolved.Kind != ResolvedMapKind.Vmap || string.IsNullOrEmpty(resolved.Path))
            throw new AssetParseException($"vmap: '{resolved.Stem}' did not resolve to a .vmap source");

        if (resolved.IsFileSystemPath)
            return VmapPackage.Read(resolved.Path);

        if (vfs is null)
            throw new AssetParseException($"vmap: VFS unavailable to read '{resolved.Path}'");

        return VmapPackage.Read(vfs, resolved.Path);
    }

    /// <summary>
    /// Resolve the local sidecar cache directory for a resolved <c>.vmap</c>:
    /// <list type="bullet">
    ///   <item>On-disk <c>.vmap</c> (direct file or loose VFS directory mount): <c>&lt;diskPath&gt;.cache</c>.</item>
    ///   <item>Packed inside a <c>.pk3</c>: <c>&lt;fallbackCacheRoot&gt;/&lt;stem&gt;.vmap.cache</c> when provided.</item>
    /// </list>
    /// </summary>
    public static string? ResolveCacheDir(
        ResolvedMap resolved,
        VirtualFileSystem? vfs,
        string? fallbackCacheRoot = null)
    {
        if (resolved.Kind != ResolvedMapKind.Vmap || string.IsNullOrEmpty(resolved.Path))
            return null;

        if (resolved.IsFileSystemPath)
            return VmapBuildCache.CacheDirFor(resolved.Path);

        if (vfs?.TryResolveDiskPath(resolved.Path) is { Length: > 0 } diskPath)
            return VmapBuildCache.CacheDirFor(diskPath);

        if (!string.IsNullOrWhiteSpace(fallbackCacheRoot) && IsSafeStem(resolved.Stem))
            return System.IO.Path.Combine(fallbackCacheRoot, resolved.Stem + VmapPackage.Extension + ".cache");

        return null;
    }

    /// <summary>
    /// Compute the Quake-space axis-aligned bounds of <paramref name="doc"/> across its brushes and patches
    /// (falling back to entity origins when a document contains no solids yet). Used for camera far-clip,
    /// radar extents, and waypoint distance scaling on <c>.vmap</c> maps.
    /// </summary>
    public static bool TryComputeBounds(VmapDocument doc, out Vector3 mins, out Vector3 maxs)
    {
        ArgumentNullException.ThrowIfNull(doc);
        mins = new Vector3(float.MaxValue);
        maxs = new Vector3(float.MinValue);
        bool any = false;

        foreach (VmapBrush brush in doc.Brushes)
        {
            if (VmapWinding.TryGetBounds(brush, out Vector3 lo, out Vector3 hi))
            {
                mins = Vector3.Min(mins, lo);
                maxs = Vector3.Max(maxs, hi);
                any = true;
            }
        }

        foreach (VmapPatch patch in doc.Patches)
        {
            foreach (Vector3 c in patch.Controls)
            {
                if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
                    continue;
                mins = Vector3.Min(mins, c);
                maxs = Vector3.Max(maxs, c);
                any = true;
            }
        }

        foreach (VmapMesh mesh in doc.Meshes)
        {
            if (mesh.TryGetBounds(out Vector3 lo, out Vector3 hi))
            {
                mins = Vector3.Min(mins, lo);
                maxs = Vector3.Max(maxs, hi);
                any = true;
            }
        }

        if (doc.Blocks.TryGetWorldBounds(out Vector3 bMins, out Vector3 bMaxs))
        {
            mins = Vector3.Min(mins, bMins);
            maxs = Vector3.Max(maxs, bMaxs);
            any = true;
        }

        if (!any)
        {
            foreach (VmapEntity entity in doc.Entities)
            {
                if (entity.Fields.TryGetValue("origin", out string? rawOrigin)
                    && VmapEntity.TryParseVector(rawOrigin, out Vector3 origin)
                    && float.IsFinite(origin.X) && float.IsFinite(origin.Y) && float.IsFinite(origin.Z))
                {
                    mins = Vector3.Min(mins, origin);
                    maxs = Vector3.Max(maxs, origin);
                    any = true;
                }
            }
        }

        if (!any)
        {
            mins = Vector3.Zero;
            maxs = Vector3.Zero;
            return false;
        }
        return true;
    }

    private static IEnumerable<string> VfsCandidates(string normalized, string extension)
    {
        bool hasExt = normalized.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        bool underMaps = normalized.StartsWith("maps/", StringComparison.OrdinalIgnoreCase);

        if (hasExt)
        {
            yield return normalized;
            if (!underMaps)
                yield return "maps/" + normalized;
        }
        else
        {
            yield return normalized + extension;
            if (!underMaps)
                yield return "maps/" + normalized + extension;
        }
    }

    private static string ExtractLeafStem(string normalizedPath, string extension)
    {
        int slash = normalizedPath.LastIndexOf('/');
        string file = slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
        return file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? file[..^extension.Length]
            : file;
    }

    private static bool IsSafeStem(string stem)
        => !string.IsNullOrWhiteSpace(stem)
           && stem.IndexOf('/') < 0
           && stem.IndexOf('\\') < 0
           && !stem.Contains("..", StringComparison.Ordinal);

    private static string? TryLookupUserVmap(string stem, Func<string, string?>? lookup)
    {
        if (lookup is null || !IsSafeStem(stem))
            return null;
        string? candidate = lookup(stem);
        return !string.IsNullOrEmpty(candidate) && (File.Exists(candidate) || Directory.Exists(candidate))
            ? candidate
            : null;
    }
}
