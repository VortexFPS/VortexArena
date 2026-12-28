using System;
using System.IO;
using System.Numerics;
using System.Text;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Binary read/write for a baked <see cref="NavField"/>, plus the geometry hash that decides whether a
/// cached field still matches the map it was baked from.
///
/// <para>The file sits next to the BSP, the same arrangement as <c>.waypoints.cache</c>. That precedent is
/// worth following exactly: parity finding D1 records what happened when the map packer classified
/// <c>.cache</c> as build residue and dropped it, and the fix was a one-line extension-list correction
/// rather than a new mechanism.</para>
///
/// <para><b>Staleness is a hash, not a timestamp.</b> A field baked against different geometry does not
/// fail loudly; it quietly tells the policy there is a floor where there is now a pit. The hash makes that
/// a load-time rejection instead of a gameplay mystery.</para>
/// </summary>
public static class NavFieldIo
{
    /// <summary>File magic: "VXNF" little-endian.</summary>
    private const uint Magic = 0x464E5856;

    /// <summary>Bump when the on-disk layout or semantics change; an older file is rejected and re-baked.</summary>
    public const int Version = 4;

    /// <summary>
    /// Canonical Wave 18 W18-A1 deterministic baker fingerprint salt (<c>"W18A1_V1"</c> in ASCII).
    /// Mixed deterministically into <see cref="GeometryHash"/> so pre-W18-A1 cached <c>.navfield</c>
    /// files are rejected and canonically re-baked while keeping <see cref="Version"/> == 4 unchanged.
    /// </summary>
    public const ulong CanonicalBakeAlgorithmSalt = 0x5731_3841_315F_5631UL;

    /// <summary>The conventional filename for a map's field.</summary>
    public static string FileNameFor(string mapName) => $"maps/{mapName}.navfield";

    public static void Write(Stream stream, NavField field)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Version);
        w.Write(field.MapName);
        w.Write(field.GeometryHash);
        w.Write(field.Origin.X);
        w.Write(field.Origin.Y);
        w.Write(field.Width);
        w.Write(field.Height);
        w.Write(NavField.CellSize);

        int cells = field.Width * field.Height;
        w.Write(field.SpanCount);

        // Counts first, then the spans in column order. The reader rebuilds the offsets rather than storing
        // them: they are a prefix sum of the counts, so writing both would let the two disagree.
        for (int y = 0; y < field.Height; y++)
            for (int x = 0; x < field.Width; x++)
                w.Write((byte)field.Column(x, y).Length);

        for (int y = 0; y < field.Height; y++)
        {
            for (int x = 0; x < field.Width; x++)
            {
                ReadOnlySpan<FloorSpan> col = field.Column(x, y);
                for (int i = 0; i < col.Length; i++)
                {
                    w.Write(col[i].FloorZ);
                    w.Write(col[i].CeilZ);
                    w.Write(col[i].SlopeDot);
                    w.Write(col[i].Content);
                    w.Write(col[i].JumpReachMask);
                }
            }
        }
        _ = cells;
    }

    /// <summary>
    /// Read a field. Returns null when the stream is not a field file, is a version this build does not
    /// understand, or is truncated. Null always means "bake it", never "crash".
    /// </summary>
    public static NavField? Read(Stream stream)
    {
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic) return null;
            if (r.ReadInt32() != Version) return null;

            string mapName = r.ReadString();
            ulong hash = r.ReadUInt64();
            float ox = r.ReadSingle(), oy = r.ReadSingle();
            int width = r.ReadInt32(), height = r.ReadInt32();
            int cellSize = r.ReadInt32();
            if (cellSize != NavField.CellSize) return null;
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return null;

            int spanCount = r.ReadInt32();
            if (spanCount < 0 || spanCount > width * height * NavField.MaxSpansPerColumn) return null;

            int cells = width * height;
            var counts = new byte[cells];
            for (int i = 0; i < cells; i++) counts[i] = r.ReadByte();

            var starts = new int[cells];
            int running = 0;
            for (int i = 0; i < cells; i++) { starts[i] = running; running += counts[i]; }
            if (running != spanCount) return null;

            var spans = new FloorSpan[spanCount];
            for (int i = 0; i < spanCount; i++)
            {
                spans[i] = new FloorSpan
                {
                    FloorZ = r.ReadInt16(),
                    CeilZ = r.ReadInt16(),
                    SlopeDot = r.ReadByte(),
                    Content = r.ReadByte(),
                    JumpReachMask = r.ReadByte(),
                };
            }

            return new NavField(mapName, hash, new Vector3(ox, oy, 0f), width, height, starts, counts, spans);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// A cheap, order-stable fingerprint of the collision geometry plus the canonical baker algorithm salt
    /// (<see cref="CanonicalBakeAlgorithmSalt"/>): mixes <see cref="CollisionWorld.GetGeometryHash"/> with
    /// <see cref="CanonicalBakeAlgorithmSalt"/> via SplitMix64 avalanche so pre-W18-A1 cached
    /// <c>.navfield</c> files are automatically invalidated and canonically re-baked while keeping
    /// <see cref="Version"/> == 4 unchanged.
    /// </summary>
    public static ulong GeometryHash(CollisionWorld world)
    {
        ulong raw = world.GetGeometryHash();
        ulong h = raw ^ CanonicalBakeAlgorithmSalt;
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return h != raw ? h : (h ^ CanonicalBakeAlgorithmSalt);
    }
}
