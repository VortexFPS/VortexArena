using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VortexArena.Formats.Vfs;

/// <summary>
/// What a mod's asset packs may contain, checked before any of them is used. The defaults are the
/// client's ceiling for a pack a stranger's server sent; nothing in a manifest can raise them.
/// </summary>
public sealed record ModPackLimits
{
    /// <summary>Most zip records (files and directory markers) in one pack.</summary>
    public int MaxEntriesPerPack { get; init; } = 16_384;
    /// <summary>Most zip records in all packs of one mod together.</summary>
    public int MaxTotalEntries { get; init; } = 65_536;
    /// <summary>Largest single file once decompressed. Enforced on the decompressed stream, not only on the header.</summary>
    public long MaxSingleFileUncompressedBytes { get; init; } = 64L << 20;
    /// <summary>Most decompressed bytes in all packs of one mod together.</summary>
    public long MaxTotalUncompressedBytes { get; init; } = 512L << 20;
    /// <summary>Highest decompressed-to-compressed ratio for a file larger than <see cref="CompressionRatioFloorBytes"/>.</summary>
    public double MaxCompressionRatio { get; init; } = 100.0;
    /// <summary>
    /// Files up to this size are exempt from the ratio check. 1 MiB because real packs need it: a mostly
    /// black 360 KB glow texture in the Quake asset packs compresses 652:1. Such a file is harmless at any
    /// ratio, and the entry and total-size caps still bound how much a pack full of them expands to.
    /// </summary>
    public long CompressionRatioFloorBytes { get; init; } = 1L << 20;
    /// <summary>Longest path of one entry, in characters.</summary>
    public int MaxEntryPathLength { get; init; } = 256;

    public static ModPackLimits Default { get; } = new();
}

/// <summary>
/// A mod's asset pack was refused, or one of its files is not what the pack's own directory says it is.
/// The message never contains a local path: the mod session reports it to the server.
/// </summary>
public sealed class ModPackException : Exception
{
    public ModPackException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>The pack at fault, as the caller named it, or null when no single pack is. For local use only.</summary>
    public string? PackPath { get; init; }
}

/// <summary>
/// One mod asset pack, read-only: a <c>.pk3</c> (zip) from a stranger's server, or a loose directory while
/// developing. Everything the pack declares is checked against <see cref="ModPackLimits"/> when it is
/// opened, and what it declared is enforced again on every read.
///
/// <para>It has its own zip-directory reader rather than using <see cref="ZipArchive"/> for two reasons.
/// <see cref="ZipArchive"/> builds an object for every record before a caller can count them, and it cuts a
/// file silently at the size its header claims, so a forged header would go unnoticed. The reader accepts
/// only the plain subset a pack needs: stored or deflated, unencrypted, single-disk, no Zip64, no symbolic links.</para>
///
/// <para>Keys are what <see cref="AssetPaths.Normalize"/> returns. All reads are safe from several threads at once.</para>
/// </summary>
public sealed class ModPackArchive : IDisposable
{
    private const uint EndSignature = 0x06054b50, RecordSignature = 0x02014b50, LocalSignature = 0x04034b50;
    private const int EndLength = 22, RecordLength = 46, LocalLength = 30;

    /// <summary>One file. For a loose directory <see cref="DiskPath"/> is set and the zip fields are unused.</summary>
    private readonly record struct Entry(long Size, long CompressedSize, long LocalOffset, bool Deflated, string? DiskPath);

    private readonly Dictionary<string, Entry> _files = new(StringComparer.Ordinal);
    private readonly ModPackLimits _limits;
    private readonly SafeFileHandle? _handle;
    private long _dataEnd; // where the zip's file data stops and its directory begins

    /// <summary>The path this pack was opened from, exactly as given.</summary>
    public string SourcePath { get; }
    /// <summary>Records counted against the limits: every file, and for a zip its directory markers too.</summary>
    public int RecordCount { get; private set; }
    public int FileCount { get; private set; }
    /// <summary>Decompressed size of every file, as declared by the pack.</summary>
    public long UncompressedBytes { get; private set; }

    /// <summary>The normalized path of every file, in no particular order.</summary>
    public IEnumerable<string> Keys => _files.Keys;
    public bool Contains(string key) => _files.ContainsKey(key);

    /// <summary>
    /// Opens a mod's packs in order, checking each one and the totals over all of them. Either every pack
    /// opens or none stays open.
    /// </summary>
    /// <exception cref="ModPackException">A pack is missing, unreadable, malformed or over a limit.</exception>
    public static IReadOnlyList<ModPackArchive> OpenAll(IReadOnlyList<string> paths, ModPackLimits? limits = null,
        Func<int, Stream, bool>? verifyArchive = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        limits ??= ModPackLimits.Default;
        var opened = new List<ModPackArchive>(paths.Count);
        try
        {
            long records = 0, bytes = 0;
            foreach (string path in paths)
            {
                ModPackArchive pack = Open(path, limits, limits.MaxTotalEntries - records, limits.MaxTotalUncompressedBytes - bytes,
                    opened.Count, verifyArchive);
                opened.Add(pack);
                records += pack.RecordCount;
                bytes += pack.UncompressedBytes;
            }
            return opened;
        }
        catch
        {
            foreach (ModPackArchive pack in opened) pack.Dispose();
            throw;
        }
    }

    private static ModPackArchive Open(string path, ModPackLimits limits, long recordsLeft, long bytesLeft,
        int index, Func<int, Stream, bool>? verifyArchive)
    {
        SafeFileHandle? handle = null;
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new ModPackException("the pack is a link");
            if (Directory.Exists(path))
            {
                if (verifyArchive is not null) throw new ModPackException("expected a cached archive");
                var loose = new ModPackArchive(path, limits, null);
                loose.IndexDirectory(recordsLeft, bytesLeft);
                return loose;
            }
            // Delete-sharing, like the VFS: a mounted pack must not make its cache file undeletable on Windows.
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
            // Verify the same open file that will supply the index and all later reads. Cache entries can
            // be replaced by name even while the previous file is still in use.
            if (verifyArchive is not null)
            {
                using var stream = new Slice(handle, 0, RandomAccess.GetLength(handle));
                if (!verifyArchive(index, stream)) throw new ModPackException("the cached archive failed verification");
            }
            var pack = new ModPackArchive(path, limits, handle);
            pack.IndexZip(recordsLeft, bytesLeft);
            return pack;
        }
        catch (ModPackException e)
        {
            handle?.Dispose();
            throw new ModPackException(e.Message, e) { PackPath = path };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            handle?.Dispose();
            // Not e.Message: it quotes the local path.
            throw new ModPackException("the pack could not be read", e) { PackPath = path };
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    private ModPackArchive(string path, ModPackLimits limits, SafeFileHandle? handle)
    {
        SourcePath = path;
        _limits = limits;
        _handle = handle;
    }

    // ---- indexing ---------------------------------------------------------------------------------------

    private static IEnumerable<FileInfo> EnumeratePackFiles(string root)
    {
        var options = new EnumerationOptions
        {
            // A link could lead out of the directory.
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            foreach (FileSystemInfo item in directory.EnumerateFileSystemInfos("*", options))
            {
                // Windows does not mark dot names as hidden. Skip them before descending into e.g. .git.
                if (item.Name.StartsWith('.')) continue;
                if (item is DirectoryInfo child) pending.Push(child);
                else if (item is FileInfo file) yield return file;
            }
        }
    }

    private void IndexDirectory(long recordsLeft, long bytesLeft)
    {
        string root = Path.GetFullPath(SourcePath);
        foreach (FileInfo file in EnumeratePackFiles(root))
        {
            Count(1, recordsLeft);
            string full = file.FullName;
            long size = file.Length;
            string name = Path.GetRelativePath(root, full);
            string key = CheckPath(name);
            AddBytes(name, size, bytesLeft);
            // Two names that differ only in case: the ordinally first one, so the choice does not depend on the disk.
            if (!_files.TryGetValue(key, out Entry other) || string.CompareOrdinal(full, other.DiskPath) < 0)
                _files[key] = new Entry(size, size, 0, false, full);
            FileCount++;
        }
    }

    private void IndexZip(long recordsLeft, long bytesLeft)
    {
        long length = RandomAccess.GetLength(_handle!);
        if (length < EndLength) throw Corrupt("it is too short");

        // The end record is the last thing in the file, after which only a comment of up to 64 KiB may follow.
        byte[] tail = new byte[(int)Math.Min(length, EndLength + ushort.MaxValue)];
        ReadAt(tail, length - tail.Length);
        int end = tail.Length - EndLength;
        while (end >= 0 && U32(tail, end) != EndSignature) end--;
        if (end < 0) throw Corrupt("it has no directory");
        if (end + EndLength + U16(tail, end + 20) != tail.Length) throw Corrupt("its end record is malformed");

        int count = U16(tail, end + 10);
        uint directorySize = U32(tail, end + 12), directoryOffset = U32(tail, end + 16);
        if (count == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue)
            throw new ModPackException("the pack uses the Zip64 format, which mod packs may not");
        if (U16(tail, end + 4) != 0 || U16(tail, end + 6) != 0 || U16(tail, end + 8) != count) throw Corrupt("it spans several disks");
        if ((long)directoryOffset + directorySize != length - tail.Length + end) throw Corrupt("its directory is not where it says");

        // Before the directory is read into memory: is it a size that a directory of this many records can have?
        Count(count, recordsLeft);
        if (directorySize > count * (RecordLength + 4L * _limits.MaxEntryPathLength + 4096) || directorySize > Array.MaxLength)
            throw Corrupt("its directory is implausibly large");
        byte[] directory = new byte[(int)directorySize];
        ReadAt(directory, directoryOffset);
        _dataEnd = directoryOffset;

        int at = 0;
        for (int i = 0; i < count; i++)
        {
            if (directory.Length - at < RecordLength || U32(directory, at) != RecordSignature) throw Corrupt("its directory is malformed");
            int nameLength = U16(directory, at + 28);
            int next = at + RecordLength + nameLength + U16(directory, at + 30) + U16(directory, at + 32);
            if (next > directory.Length) throw Corrupt("its directory is malformed");
            AddRecord(directory, at, Encoding.UTF8.GetString(directory, at + RecordLength, nameLength), bytesLeft);
            at = next;
        }
        if (at != directory.Length) throw Corrupt("its directory holds more records than it declares");
    }

    private void AddRecord(byte[] directory, int at, string name, long bytesLeft)
    {
        int flags = U16(directory, at + 8), method = U16(directory, at + 10);
        uint compressed = U32(directory, at + 20), size = U32(directory, at + 24), offset = U32(directory, at + 42);
        uint unixMode = U32(directory, at + 38) >> 16;

        string key = CheckPath(name);
        if (compressed == uint.MaxValue || size == uint.MaxValue || offset == uint.MaxValue)
            throw new ModPackException($"'{Show(name)}' uses the Zip64 format, which mod packs may not");
        if ((flags & 1) != 0) throw new ModPackException($"'{Show(name)}' is encrypted");
        if (method is not (0 or 8)) throw new ModPackException($"'{Show(name)}' uses a compression method other than deflate");
        if ((U32(directory, at + 38) & (uint)FileAttributes.ReparsePoint) != 0) throw new ModPackException($"'{Show(name)}' is a reparse point");
        if ((unixMode & 0xF000) == 0xA000) throw new ModPackException($"'{Show(name)}' is a symbolic link");
        if (method == 0 && compressed != size) throw Corrupt($"'{Show(name)}' is stored but declares two sizes");
        if ((long)offset + LocalLength + compressed > _dataEnd) throw Corrupt($"'{Show(name)}' lies outside the file");

        AddBytes(name, size, bytesLeft);
        if (size > _limits.CompressionRatioFloorBytes && size > compressed * _limits.MaxCompressionRatio)
            throw new ModPackException($"'{Show(name)}' expands {size / Math.Max(1.0, compressed):0}:1; the limit is {_limits.MaxCompressionRatio:0}:1");

        if (name[^1] is '/' or '\\') return; // a directory marker
        _files[key] = new Entry(size, compressed, offset, method == 8, null); // a repeated name: the last one, as unzip does
        FileCount++;
    }

    private void Count(int records, long left)
    {
        RecordCount += records;
        if (RecordCount > _limits.MaxEntriesPerPack)
            throw new ModPackException($"the pack has {RecordCount} or more entries; the limit is {_limits.MaxEntriesPerPack}");
        if (RecordCount > left)
            throw new ModPackException($"the mod's packs have more than {_limits.MaxTotalEntries} entries in total");
    }

    private void AddBytes(string name, long size, long left)
    {
        if (size > _limits.MaxSingleFileUncompressedBytes)
            throw new ModPackException($"'{Show(name)}' is {size} bytes uncompressed; the limit is {_limits.MaxSingleFileUncompressedBytes}");
        UncompressedBytes += size;
        if (UncompressedBytes > left)
            throw new ModPackException($"the mod's packs expand to more than {_limits.MaxTotalUncompressedBytes} bytes in total");
    }

    /// <summary>The normalized key of a pack entry, refusing a name that is not a plain relative path under either kind of slash.</summary>
    private string CheckPath(string name)
    {
        if (name.Length > _limits.MaxEntryPathLength)
            throw new ModPackException($"'{Show(name)}' is a path of {name.Length} characters; the limit is {_limits.MaxEntryPathLength}");
        if (!AssetPaths.IsSafePath(name.Replace('\\', '/')))
            throw new ModPackException($"'{Show(name)}' is not a safe relative path");
        return AssetPaths.Normalize(name);
    }

    // ---- reading ----------------------------------------------------------------------------------------

    /// <summary>The file's decompressed size as the pack declares it (for a loose file, its size now).</summary>
    public bool TryGetSize(string key, out long size)
    {
        size = 0;
        if (!_files.TryGetValue(key, out Entry entry)) return false;
        size = entry.Size;
        if (entry.DiskPath is not null)
        {
            var file = new FileInfo(entry.DiskPath);
            if (!file.Exists || !IsRegularEntry(file)) return false;
            size = file.Length;
            if (size > _limits.MaxSingleFileUncompressedBytes) return false;
        }
        return true;
    }

    /// <summary>
    /// Reads the start of a file, as much as fits in <paramref name="destination"/>, and returns the number
    /// of bytes written. When the destination has room for the whole file, the data must also END where the
    /// declared size says: one byte more is an error, found without decompressing any further.
    /// </summary>
    /// <exception cref="ModPackException">The data is corrupt, or is not the size the pack declares.</exception>
    /// <exception cref="ObjectDisposedException">The pack was closed.</exception>
    public int Read(string key, Span<byte> destination)
    {
        if (!TryGetSize(key, out long size)) throw new ModPackException($"'{Show(key)}' is not in the pack");
        if (size > _limits.MaxSingleFileUncompressedBytes)
            throw new ModPackException($"'{Show(key)}' is {size} bytes; the limit is {_limits.MaxSingleFileUncompressedBytes}");
        int wanted = (int)Math.Min(size, destination.Length);
        try
        {
            using Stream data = OpenData(key, _files[key]);
            if (data.ReadAtLeast(destination[..wanted], wanted, throwOnEndOfStream: false) != wanted)
                throw new ModPackException($"'{Show(key)}' is shorter than the {size} bytes it declares");
            if (wanted == size && data.ReadByte() >= 0)
                throw new ModPackException($"'{Show(key)}' is larger than the {size} bytes it declares");
            return wanted;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new ModPackException($"'{Show(key)}' could not be read from the pack", e) { PackPath = SourcePath };
        }
    }

    // Loose development packs can change after indexing, including a parent becoming a link.
    private bool IsRegularEntry(FileInfo file)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SourcePath));
        for (FileSystemInfo? item = file; item is not null; item = item is FileInfo f ? f.Directory : ((DirectoryInfo)item).Parent)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (item.FullName == root) return true;
        }
        return false;
    }

    private Stream OpenData(string key, Entry entry)
    {
        if (entry.DiskPath is not null)
        {
            if (!IsRegularEntry(new FileInfo(entry.DiskPath))) throw new ModPackException("loose entry is a link");
            return new FileStream(entry.DiskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        byte[] local = new byte[LocalLength];
        ReadAt(local, entry.LocalOffset);
        long start = entry.LocalOffset + LocalLength + U16(local, 26) + U16(local, 28);
        if (U32(local, 0) != LocalSignature || start + entry.CompressedSize > _dataEnd) throw Corrupt($"'{Show(key)}' has a malformed header");
        var raw = new Slice(_handle!, start, entry.CompressedSize);
        return entry.Deflated ? new DeflateStream(raw, CompressionMode.Decompress) : raw;
    }

    private void ReadAt(Span<byte> destination, long offset)
    {
        while (destination.Length > 0)
        {
            int read = RandomAccess.Read(_handle!, destination, offset);
            if (read == 0) throw Corrupt("it ends early");
            destination = destination[read..];
            offset += read;
        }
    }

    /// <summary>Closes the file. A read in progress on another thread fails with <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose() => _handle?.Dispose();

    // ---- helpers ----------------------------------------------------------------------------------------

    private static ushort U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at, 2));
    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at, 4));

    private static ModPackException Corrupt(string how) => new($"the pack is not a usable zip file: {how}");

    /// <summary>A name from a pack, made fit for a one-line message.</summary>
    private static string Show(string name)
    {
        var text = new StringBuilder();
        foreach (char c in name.Length > 80 ? name[..80] + "..." : name) text.Append(char.IsControl(c) ? '?' : c);
        return text.ToString();
    }

    /// <summary>A read-only window onto the pack file. Holds its own position, so concurrent readers never meet.</summary>
    private sealed class Slice(SafeFileHandle file, long start, long length) : Stream
    {
        private long _position;

        public override int Read(Span<byte> buffer)
        {
            int wanted = (int)Math.Min(buffer.Length, length - _position);
            if (wanted == 0) return 0;
            int read = RandomAccess.Read(file, buffer[..wanted], start + _position);
            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
