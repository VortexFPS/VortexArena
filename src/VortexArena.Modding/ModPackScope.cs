using VortexArena.Formats.Vfs;

namespace VortexArena.Modding;

/// <summary>
/// The files of one mod's own asset packs, and nothing else: a read-only file system that cannot see the
/// base game and that the base game does not see. Packs are given in manifest order; a file in a later pack
/// replaces the same path in an earlier one.
///
/// Every pack is checked against <see cref="ModPackLimits"/> before the scope exists (see
/// <see cref="ModPackArchive"/>). Paths use forward slashes and ignore case. All members may be called from
/// any thread. After <see cref="Dispose"/> the scope is empty: nothing exists in it and nothing can be read.
///
/// Use <see cref="MountOverlay"/> to make the same files available to the game's asset loaders.
/// </summary>
public sealed class ModPackScope : IDisposable
{
    private readonly IReadOnlyList<ModPackArchive> _packs;
    private readonly ModPackLimits _limits;
    private volatile IReadOnlyDictionary<string, ModPackArchive> _files;
    private volatile string[] _sortedPaths;

    private ModPackScope(IReadOnlyList<ModPackArchive> packs, ModPackLimits limits)
    {
        _packs = packs;
        _limits = limits;
        Dictionary<string, ModPackArchive> files = new(StringComparer.Ordinal);
        foreach (ModPackArchive pack in packs)
        {
            foreach (string key in pack.Keys) files[key] = pack;
            EntryCount += pack.FileCount;
            TotalUncompressedBytes += pack.UncompressedBytes;
        }
        _files = files;
        _sortedPaths = files.Keys.ToArray();
        Array.Sort(_sortedPaths, StringComparer.Ordinal);
    }

    /// <summary>
    /// Opens packs in mount order. Each path is a <c>.pk3</c> file (whatever it is called on disk: the mod
    /// cache names files by hash) or, for local development, a directory.
    /// </summary>
    /// <exception cref="ModPackException">A pack is missing, malformed, unsafe or over a limit. No file stays open.</exception>
    public static ModPackScope Open(IReadOnlyList<string> packPaths, ModPackLimits? limits = null) =>
        Open(packPaths, limits ?? ModPackLimits.Default, null);

    internal static ModPackScope Open(IReadOnlyList<string> packPaths, ModPackLimits limits, Func<int, Stream, bool>? verifyArchive)
        => new(ModPackArchive.OpenAll(packPaths, limits, verifyArchive), limits);

    /// <summary>Share the prepared files with the game. The owner must unmount before disposing this scope.</summary>
    public void MountOverlay(VirtualFileSystem vfs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        vfs.MountModPackView(_packs);
    }

    public int MountedPackCount => _packs.Count;
    /// <summary>Files in all packs, counting one that a later pack replaces.</summary>
    public int EntryCount { get; }
    /// <summary>Decompressed size of those files, as the packs declare it.</summary>
    public long TotalUncompressedBytes { get; }

    public bool Exists(string path) => TryFind(path, out _, out _);

    /// <summary>
    /// Reads a whole file. False when the mod has no such file, or when it is larger than
    /// <paramref name="maxBytes"/> or the per-file limit; nothing is decompressed then.
    /// </summary>
    /// <exception cref="ModPackException">The file is corrupt, or does not decompress to exactly the size its pack declares.</exception>
    public bool TryReadBytes(string path, int maxBytes, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (!TryFind(path, out string key, out ModPackArchive? pack) || !pack.TryGetSize(key, out long size)) return false;
        if (size > Math.Min(Math.Min(maxBytes, Array.MaxLength), _limits.MaxSingleFileUncompressedBytes)) return false;
        byte[] buffer = new byte[(int)size];
        if (!TryRead(pack, key, buffer)) return false;
        data = buffer;
        return true;
    }

    /// <summary>
    /// Reads as much of a file as fits in <paramref name="destination"/>. <paramref name="totalBytes"/> is the
    /// size of the whole file, so a caller whose buffer was too small sees <c>totalBytes &gt; destination.Length</c>
    /// and an empty destination just asks for the size. False when the mod has no such file or it is over the
    /// per-file limit.
    /// </summary>
    /// <exception cref="ModPackException">The file is corrupt, or does not decompress to exactly the size its pack declares.</exception>
    public bool TryReadInto(string path, Span<byte> destination, out int totalBytes)
    {
        totalBytes = 0;
        if (!TryFind(path, out string key, out ModPackArchive? pack) || !pack.TryGetSize(key, out long size)) return false;
        if (size > Math.Min(int.MaxValue, _limits.MaxSingleFileUncompressedBytes)) return false;
        if (destination.Length > 0 && !TryRead(pack, key, destination)) return false;
        totalBytes = (int)size;
        return true;
    }

    /// <summary>
    /// The paths that start with <paramref name="prefix"/> and, when given, end with
    /// <paramref name="extension"/> (with or without its dot), sorted ordinally: for example
    /// <c>ListFiles("data/p8/", ".p8")</c>. End the prefix with a slash to mean a directory.
    /// </summary>
    public IReadOnlyList<string> ListFiles(string prefix, string? extension = null)
    {
        string start = AssetPaths.Normalize(prefix);
        if (start.Length > 0 && prefix[^1] is '/' or '\\') start += "/";
        string end = string.IsNullOrEmpty(extension) ? "" : "." + extension.TrimStart('.').ToLowerInvariant();

        // The index is immutable. Seek to the prefix once instead of scanning and sorting a whole pack
        // on the render thread for both the size query and the subsequent read.
        string[] paths = _sortedPaths;
        int first = Array.BinarySearch(paths, start, StringComparer.Ordinal);
        if (first < 0) first = ~first;
        List<string> found = new();
        for (int i = first; i < paths.Length && paths[i].StartsWith(start, StringComparison.Ordinal); i++)
            if (paths[i].EndsWith(end, StringComparison.Ordinal)) found.Add(paths[i]);
        return found;
    }

    /// <summary>Copy a byte prefix of the UTF-8 listing, returning its full size even on a short read.</summary>
    public static int CopyListing(IEnumerable<string> paths, Span<byte> destination)
    {
        int total = 0;
        foreach (string path in paths)
        {
            if (total > 0)
            {
                if (total < destination.Length) destination[total] = (byte)'\n';
                total++;
            }
            int count = System.Text.Encoding.UTF8.GetByteCount(path);
            int remaining = destination.Length - total;
            if (remaining >= count) System.Text.Encoding.UTF8.GetBytes(path, destination[total..]);
            else if (remaining > 0) System.Text.Encoding.UTF8.GetBytes(path).AsSpan(0, remaining).CopyTo(destination[total..]);
            total = checked(total + count);
        }
        return total;
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _sortedPaths = [];
        _files = new Dictionary<string, ModPackArchive>();
        foreach (ModPackArchive pack in _packs) pack.Dispose();
    }

    private bool TryFind(string? path, out string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModPackArchive? pack)
    {
        pack = null;
        key = "";
        // A guest supplies these names. Refuse an unsafe one instead of normalizing it into something else.
        if (string.IsNullOrEmpty(path) || !AssetPaths.IsSafePath(path.Replace('\\', '/'))) return false;
        key = AssetPaths.Normalize(path);
        return _files.TryGetValue(key, out pack);
    }

    private static bool TryRead(ModPackArchive pack, string key, Span<byte> destination)
    {
        try { pack.Read(key, destination); return true; }
        catch (ObjectDisposedException) { return false; }   // unmounted by another thread in the meantime
    }
}
