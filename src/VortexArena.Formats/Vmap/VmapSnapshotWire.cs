using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Wire codec and chunked stream reassembler for sending a full <see cref="VmapDocument"/> snapshot from an
/// authoritative map-editor host to a joining co-editor peer (<c>NetControl.EditorSnapshot</c>).
///
/// The payload is gzip-compressed UTF-8 <see cref="VmapText"/>, which preserves every authored section of the
/// document (manifest, groups, brushes, patches, entities, blend maps, blocks, and procedural decoration recipe
/// + hand edits) with exact server-assigned IDs.
/// </summary>
public static class VmapSnapshotWire
{
    /// <summary>Compressed bytes per reliable chunk packet (well under the 16-bit chunk length field).</summary>
    public const int ChunkBytes = 16 * 1024;

    /// <summary>Maximum compressed snapshot size accepted on the wire (32 MB).</summary>
    public const int MaxCompressedBytes = 32 * 1024 * 1024;

    /// <summary>Maximum decompressed UTF-8 text size accepted during decode (128 MB, gzip-bomb guard).</summary>
    public const int MaxDecompressedBytes = 128 * 1024 * 1024;

    /// <summary>Chunk flag bit 0: first chunk of a new snapshot (carries the declared 32-bit total byte length).</summary>
    public const byte FlagFirst = 1 << 0;

    /// <summary>Chunk flag bit 1: more chunks follow this one.</summary>
    public const byte FlagMore = 1 << 1;

    /// <summary>Serialize and gzip-compress <paramref name="doc"/> for network transmission.</summary>
    public static byte[] Encode(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string text = VmapText.Write(doc);
        byte[] utf8 = Encoding.UTF8.GetBytes(text);

        using var ms = new MemoryStream(Math.Max(256, utf8.Length / 4));
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(utf8, 0, utf8.Length);
        return ms.ToArray();
    }

    /// <summary>
    /// Decompress and parse a snapshot produced by <see cref="Encode"/>. Rejects oversized or malformed streams
    /// cleanly without throwing so a corrupt payload can never crash or OOM the joining client.
    /// </summary>
    public static VmapDocument? Decode(ReadOnlySpan<byte> compressed, out string? error)
    {
        error = null;
        if (compressed.IsEmpty)
        {
            error = "empty snapshot payload";
            return null;
        }
        if (compressed.Length > MaxCompressedBytes)
        {
            error = $"compressed snapshot exceeds limit ({compressed.Length:N0} > {MaxCompressedBytes:N0} bytes)";
            return null;
        }

        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Min(MaxDecompressedBytes, compressed.Length * 4));
            byte[] scratch = new byte[16 * 1024];
            int total = 0;
            int read;
            while ((read = gz.Read(scratch, 0, scratch.Length)) > 0)
            {
                total += read;
                if (total > MaxDecompressedBytes)
                {
                    error = $"decompressed snapshot exceeds limit ({MaxDecompressedBytes:N0} bytes)";
                    return null;
                }
                output.Write(scratch, 0, read);
            }

            string text = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            return VmapText.Read(text);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Split a compressed snapshot into ordered wire chunks with framing flags.</summary>
    public static IEnumerable<(byte Flags, int TotalBytes, ReadOnlyMemory<byte> Chunk)> SplitChunks(
        byte[] compressed, int chunkBytes = ChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        if (compressed.Length == 0)
            throw new ArgumentException("Snapshot payload cannot be empty.", nameof(compressed));
        if (chunkBytes <= 0 || chunkBytes > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), "Chunk size must be in [1..65535].");

        int total = compressed.Length;
        for (int offset = 0; offset < total; offset += chunkBytes)
        {
            int len = Math.Min(chunkBytes, total - offset);
            byte flags = 0;
            if (offset == 0)
                flags |= FlagFirst;
            if (offset + len < total)
                flags |= FlagMore;
            yield return (flags, total, new ReadOnlyMemory<byte>(compressed, offset, len));
        }
    }

    /// <summary>
    /// Stateful reliable-channel chunk reassembler. Validates framing flags, declared total size, and exact
    /// completion byte count so truncated, orphaned, or oversized streams are rejected cleanly.
    /// </summary>
    public sealed class Reassembler
    {
        private byte[]? _buffer;
        private int _received;

        /// <summary>True while a multi-chunk snapshot transfer is actively in progress.</summary>
        public bool IsReceiving => _buffer is not null;

        /// <summary>Reset any in-progress transfer.</summary>
        public void Reset()
        {
            _buffer = null;
            _received = 0;
        }

        /// <summary>
        /// Feed one received chunk. Returns <c>true</c> if the chunk was valid (setting <paramref name="completed"/>
        /// on the final chunk), or <c>false</c> with <paramref name="error"/> if the stream was malformed (and resets).
        /// </summary>
        public bool Feed(
            byte flags,
            int declaredTotalBytes,
            ReadOnlySpan<byte> chunk,
            out byte[]? completed,
            out string? error)
        {
            completed = null;
            error = null;

            bool isFirst = (flags & FlagFirst) != 0;
            bool hasMore = (flags & FlagMore) != 0;

            if (isFirst)
            {
                Reset();
                if (declaredTotalBytes <= 0 || declaredTotalBytes > MaxCompressedBytes)
                {
                    error = $"invalid snapshot size ({declaredTotalBytes})";
                    return false;
                }
                _buffer = new byte[declaredTotalBytes];
                _received = 0;
            }
            else if (_buffer is null)
            {
                error = "unexpected continuation chunk with no active snapshot";
                return false;
            }

            if (chunk.IsEmpty)
            {
                Reset();
                error = "empty snapshot chunk";
                return false;
            }

            if (_received + chunk.Length > _buffer.Length)
            {
                Reset();
                error = "snapshot chunk exceeded declared total length";
                return false;
            }

            chunk.CopyTo(_buffer.AsSpan(_received, chunk.Length));
            _received += chunk.Length;

            if (hasMore)
            {
                if (_received >= _buffer.Length)
                {
                    Reset();
                    error = "snapshot reached declared length with more-chunks flag still set";
                    return false;
                }
                return true;
            }

            if (_received != _buffer.Length)
            {
                int got = _received;
                int expected = _buffer.Length;
                Reset();
                error = $"snapshot truncated ({got} of {expected} bytes received)";
                return false;
            }

            completed = _buffer;
            Reset();
            return true;
        }
    }
}
