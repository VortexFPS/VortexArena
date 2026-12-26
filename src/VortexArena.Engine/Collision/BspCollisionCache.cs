using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Formats.Bsp;

namespace VortexArena.Engine.Collision;

/// <summary>
/// Binary disk cache for <see cref="BspCollisionBuilder.Build"/> outputs (world brushes, prebuilt
/// <see cref="CollisionBih"/>, inline submodels, and DarkPlaces world bounds). Stores only derived geometry
/// (brush corner points, patch triangles, and BIH arrays) while reconstructing brush half-space planes from
/// the already-parsed <see cref="BspData"/> in parallel on load — keeping files compact (~14 MB on dense
/// 75k-brush maps, &lt;1 MB on typical maps) and restoring bit-for-bit identical collision in ~10-20 ms.
/// </summary>
public static class BspCollisionCache
{
    private const uint Magic = 0x4C434156u; // "VACL"
    private const int FormatVersion = 3;
    private const long MaxCacheBytes = 200L * 1024 * 1024; // 200 MB disk cap
    private const int MaxCacheFiles = 24;

    /// <summary>Speculatively loaded collision world prior to BSP parsing; validated via
    /// <see cref="VerifyPreloaded"/> once the parsed <see cref="BspData"/> is ready.</summary>
    public sealed record PreloadedCollision(byte[] KeyHash, BspCollisionBuilder.Result Result);

    [StructLayout(LayoutKind.Sequential)]
    private struct BrushRecord
    {
        public int SourceBspBrushIndex;
        public int SideStart;
        public int SideCount;
        public int PointStart;
        public int PointCount;
        public int EdgeStart;
        public int EdgeCount;
        public int Contents;
        public int SurfaceFlags;
        public int TextureId;
        public Vector3 Mins;
        public Vector3 Maxs;
        public int Flags; // bit 0: IsAabb, bit 1: HasAabbPlanes, bit 2: IsTriangle
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlaneEntry
    {
        public Vector3 Normal;
        public float Dist;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlaneMatEntry
    {
        public int SurfaceFlags;
        public int Contents;
        public int TextureId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompactSideRecord
    {
        public int PlaneIdx;
        public int MatIdx;
    }

    private readonly struct PlaneBitsKey : IEquatable<PlaneBitsKey>
    {
        private readonly int _x, _y, _z, _d;
        public PlaneBitsKey(Vector3 n, float d)
        {
            _x = BitConverter.SingleToInt32Bits(n.X);
            _y = BitConverter.SingleToInt32Bits(n.Y);
            _z = BitConverter.SingleToInt32Bits(n.Z);
            _d = BitConverter.SingleToInt32Bits(d);
        }
        public bool Equals(PlaneBitsKey other) => _x == other._x && _y == other._y && _z == other._z && _d == other._d;
        public override bool Equals(object? obj) => obj is PlaneBitsKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_x, _y, _z, _d);
    }

    private readonly record struct PlaneMatKey(int SurfaceFlags, int Contents, int TextureId);

    /// <summary>
    /// Load cached collision for <paramref name="bsp"/> when available in <paramref name="cacheDir"/>;
    /// otherwise build via <see cref="BspCollisionBuilder.Build"/> and persist the cache (asynchronously by
    /// default so cold loads pay zero write cost).
    /// </summary>
    public static BspCollisionBuilder.Result BuildOrLoad(
        BspData bsp,
        string? cacheDir,
        IReadOnlySet<int>? droppedSubmodels = null,
        BspCollisionOptions? options = null,
        bool writeAsync = true,
        ulong bspFingerprint = 0,
        string? gametype = null)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        options ??= BspCollisionOptions.Default;

        if (!BitConverter.IsLittleEndian || string.IsNullOrWhiteSpace(cacheDir))
            return BspCollisionBuilder.Build(bsp, droppedSubmodels, options);

        byte[] keyHash = ComputeKey(bsp, droppedSubmodels, options);
        string path = CachePath(cacheDir, keyHash);
        if (TryLoadFromFile(path, keyHash, options, out _, out BspCollisionBuilder.Result? cached) && cached is not null)
        {
            if (bspFingerprint != 0 && !string.IsNullOrEmpty(gametype))
                SaveFingerprintIndex(cacheDir, bspFingerprint, gametype, keyHash, writeAsync);
            return cached;
        }

        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp, droppedSubmodels, options);
        if (writeAsync)
        {
            // Snapshot is immutable once built (BuildBroadphase already ran inside BspCollisionBuilder.Build).
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                TrySaveToFile(path, cacheDir, keyHash, built);
                if (bspFingerprint != 0 && !string.IsNullOrEmpty(gametype))
                    TryWriteFingerprintIndex(cacheDir, bspFingerprint, gametype, keyHash);
            });
        }
        else
        {
            TrySaveToFile(path, cacheDir, keyHash, built);
            if (bspFingerprint != 0 && !string.IsNullOrEmpty(gametype))
                TryWriteFingerprintIndex(cacheDir, bspFingerprint, gametype, keyHash);
        }
        return built;
    }

    /// <summary>
    /// Speculatively load a self-contained cached collision world using only the BSP file's fast VFS
    /// fingerprint and gametype (no <see cref="BspData"/> required — runs concurrently with <c>bsp.parse</c>).
    /// Callers MUST verify the returned entry with <see cref="VerifyPreloaded"/> once the BSP is parsed.
    /// </summary>
    /// <summary>Fast check whether a fingerprint index file exists on disk (no I/O beyond stat).</summary>
    public static bool HasFingerprintIndex(string? cacheDir, ulong bspFingerprint, string? gametype)
        => !string.IsNullOrWhiteSpace(cacheDir) && bspFingerprint != 0 && !string.IsNullOrEmpty(gametype)
           && File.Exists(FingerprintIndexPath(cacheDir, bspFingerprint, gametype));

    public static PreloadedCollision? TryPreloadByFingerprint(
        string? cacheDir,
        ulong bspFingerprint,
        string? gametype,
        BspCollisionOptions? options = null)
    {
        if (!BitConverter.IsLittleEndian || string.IsNullOrWhiteSpace(cacheDir)
            || bspFingerprint == 0 || string.IsNullOrEmpty(gametype))
            return null;
        options ??= BspCollisionOptions.Default;
        try
        {
            string idxPath = FingerprintIndexPath(cacheDir, bspFingerprint, gametype);
            if (!File.Exists(idxPath))
                return null;
            byte[] keyHash = File.ReadAllBytes(idxPath);
            if (keyHash.Length != 32)
                return null;
            string binPath = CachePath(cacheDir, keyHash);
            if (TryLoadFromFile(binPath, keyHash, options, out byte[]? loadedKey, out BspCollisionBuilder.Result? res, preloadMaxDop: 1)
                && loadedKey is not null && res is not null)
            {
                return new PreloadedCollision(loadedKey, res);
            }
        }
        catch { }
        return null;
    }

    /// <summary>Verify that a speculatively loaded collision world matches <paramref name="bsp"/>,
    /// <paramref name="droppedSubmodels"/>, and <paramref name="options"/> bit-for-bit.</summary>
    public static BspCollisionBuilder.Result? VerifyPreloaded(
        BspData bsp,
        PreloadedCollision? preloaded,
        IReadOnlySet<int>? droppedSubmodels = null,
        BspCollisionOptions? options = null)
    {
        if (bsp is null || preloaded is null)
            return null;
        options ??= BspCollisionOptions.Default;
        byte[] expectedKey = ComputeKey(bsp, droppedSubmodels, options);
        return preloaded.KeyHash.AsSpan().SequenceEqual(expectedKey) ? preloaded.Result : null;
    }

    private static string FingerprintIndexPath(string cacheDir, ulong fingerprint, string gametype)
    {
        Span<char> gt = stackalloc char[Math.Min(gametype.Length, 32)];
        int n = 0;
        for (int i = 0; i < gametype.Length && n < gt.Length; i++)
        {
            char c = char.ToLowerInvariant(gametype[i]);
            gt[n++] = (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-') ? c : '_';
        }
        return Path.Combine(cacheDir, $"idx_v{FormatVersion}_{fingerprint:x16}_{new string(gt[..n])}.key");
    }

    private static void SaveFingerprintIndex(string cacheDir, ulong fingerprint, string gametype, byte[] keyHash, bool writeAsync)
    {
        string idxPath = FingerprintIndexPath(cacheDir, fingerprint, gametype);
        if (File.Exists(idxPath))
            return;
        if (writeAsync)
            _ = System.Threading.Tasks.Task.Run(() => TryWriteFingerprintIndex(cacheDir, fingerprint, gametype, keyHash));
        else
            TryWriteFingerprintIndex(cacheDir, fingerprint, gametype, keyHash);
    }

    private static void TryWriteFingerprintIndex(string cacheDir, ulong fingerprint, string gametype, byte[] keyHash)
    {
        string idxPath = FingerprintIndexPath(cacheDir, fingerprint, gametype);
        string tmp = $"{idxPath}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllBytes(tmp, keyHash);
            File.Move(tmp, idxPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>Compute the 32-byte SHA-256 key covering every BSP input, option, and dropped submodel.</summary>
    public static byte[] ComputeKey(BspData bsp, IReadOnlySet<int>? droppedSubmodels, BspCollisionOptions options)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Span<int> header = stackalloc int[12];
        header[0] = FormatVersion;
        header[1] = (int)options.PatchCollision;
        header[2] = (int)options.Broadphase;
        header[3] = (options.CompiledBrushesHaveAabbPlanes ? 1 : 0)
                  | (options.DarkPlacesBrushPoints ? 2 : 0)
                  | (options.DarkPlacesArithmetic ? 4 : 0);
        header[4] = bsp.Version;
        header[5] = bsp.Textures.Length;
        header[6] = bsp.Planes.Length;
        header[7] = bsp.Brushes.Length;
        header[8] = bsp.BrushSides.Length;
        header[9] = bsp.Models.Length;
        header[10] = bsp.Faces.Length;
        header[11] = bsp.Vertices.Length;
        hasher.AppendData(MemoryMarshal.AsBytes(header));

        if (droppedSubmodels is { Count: > 0 })
        {
            int[] sorted = new int[droppedSubmodels.Count];
            int idx = 0;
            foreach (int m in droppedSubmodels) sorted[idx++] = m;
            Array.Sort(sorted);
            hasher.AppendData(MemoryMarshal.AsBytes<int>(sorted));
        }

        if (bsp.RawLumps is { Length: > 0 })
            hasher.AppendData(MemoryMarshal.AsBytes<RawLump>(bsp.RawLumps));

        // Buffer small pieces before feeding IncrementalHash so we make ~10 native digest calls instead of
        // hundreds of thousands of per-face / per-vertex P/Invokes into libcrypto.
        byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        int bufPos = 0;
        void FlushBuf()
        {
            if (bufPos > 0)
            {
                hasher.AppendData(buf, 0, bufPos);
                bufPos = 0;
            }
        }
        void WriteSpan(ReadOnlySpan<byte> s)
        {
            if (bufPos + s.Length > buf.Length)
            {
                FlushBuf();
                if (s.Length >= buf.Length)
                {
                    hasher.AppendData(s);
                    return;
                }
            }
            s.CopyTo(buf.AsSpan(bufPos));
            bufPos += s.Length;
        }

        try
        {
            Span<int> texInts = stackalloc int[2];
            foreach (BspTexture tex in bsp.Textures)
            {
                texInts[0] = tex.SurfaceFlags;
                texInts[1] = tex.ContentFlags;
                WriteSpan(MemoryMarshal.AsBytes(texInts));
                if (!string.IsNullOrEmpty(tex.ShaderName))
                {
                    int maxBytes = Encoding.UTF8.GetMaxByteCount(tex.ShaderName.Length);
                    if (bufPos + maxBytes > buf.Length) FlushBuf();
                    if (maxBytes <= buf.Length)
                        bufPos += Encoding.UTF8.GetBytes(tex.ShaderName, buf.AsSpan(bufPos));
                    else
                        hasher.AppendData(Encoding.UTF8.GetBytes(tex.ShaderName));
                }
            }
            FlushBuf();

            hasher.AppendData(MemoryMarshal.AsBytes<BspModel>(bsp.Models));
            hasher.AppendData(MemoryMarshal.AsBytes<BspBrush>(bsp.Brushes));

            // Fast 256-bit 4-lane digest over large BSP arrays (~2-3 ms vs ~80 ms SHA-256 on 30+ MB lumps),
            // then folded into the SHA-256 key so every byte is covered deterministically.
            Span<ulong> lumpDigest = stackalloc ulong[16];
            FastHash256(MemoryMarshal.AsBytes<BspPlane>(bsp.Planes), lumpDigest.Slice(0, 4));
            FastHash256(MemoryMarshal.AsBytes<BspBrushSide>(bsp.BrushSides), lumpDigest.Slice(4, 4));
            FastHash256(MemoryMarshal.AsBytes<BspFace>(bsp.Faces), lumpDigest.Slice(8, 4));
            FastHash256(MemoryMarshal.AsBytes<BspVertex>(bsp.Vertices), lumpDigest.Slice(12, 4));
            hasher.AppendData(MemoryMarshal.AsBytes(lumpDigest));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }

        return hasher.GetHashAndReset();
    }

    private static void FastHash256(ReadOnlySpan<byte> data, Span<ulong> out4)
    {
        const ulong K0 = 0x9E3779B185EBCA87UL;
        const ulong K1 = 0xC2B2AE3D27D4EB4FUL;
        const ulong K2 = 0x165667B19E3779F9UL;
        const ulong K3 = 0x85EBCA77C2B2AE63UL;

        ulong h0 = K0 ^ (ulong)data.Length;
        ulong h1 = K1 ^ ((ulong)data.Length * K2);
        ulong h2 = K2;
        ulong h3 = K3;

        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
        int i = 0;
        int lim = words.Length - 3;
        for (; i < lim; i += 4)
        {
            h0 = System.Numerics.BitOperations.RotateLeft(h0 ^ (words[i] * K0), 31) * K1;
            h1 = System.Numerics.BitOperations.RotateLeft(h1 ^ (words[i + 1] * K1), 29) * K2;
            h2 = System.Numerics.BitOperations.RotateLeft(h2 ^ (words[i + 2] * K2), 27) * K3;
            h3 = System.Numerics.BitOperations.RotateLeft(h3 ^ (words[i + 3] * K3), 33) * K0;
        }
        for (; i < words.Length; i++)
            h0 = System.Numerics.BitOperations.RotateLeft(h0 ^ (words[i] * K0), 31) * K1;

        int tail = words.Length * 8;
        ulong rem = 0;
        for (int b = tail; b < data.Length; b++)
            rem = (rem << 8) | data[b];
        if (tail < data.Length)
            h1 = System.Numerics.BitOperations.RotateLeft(h1 ^ (rem * K2), 29) * K3;

        // Final avalanche across all 4 lanes.
        h0 ^= h2; h1 ^= h3; h2 ^= h0; h3 ^= h1;
        out4[0] = Mix64(h0);
        out4[1] = Mix64(h1);
        out4[2] = Mix64(h2);
        out4[3] = Mix64(h3);
    }

    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static string CachePath(string cacheDir, byte[] keyHash)
        => Path.Combine(cacheDir, $"bspcol_v{FormatVersion}_{Convert.ToHexString(keyHash, 0, 16).ToLowerInvariant()}.bin");

    private static bool TryLoadFromFile(
        string path,
        byte[]? expectedKeyHash,
        BspCollisionOptions options,
        out byte[]? loadedKeyHash,
        out BspCollisionBuilder.Result? result,
        int preloadMaxDop = 4)
    {
        loadedKeyHash = null;
        result = null;
        if (!File.Exists(path))
            return false;

        byte[]? rented = null;
        try
        {
            int fileLen;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                long lenLong = fs.Length;
                if (lenLong <= 0 || lenLong > int.MaxValue) return false;
                fileLen = (int)lenLong;
                rented = System.Buffers.ArrayPool<byte>.Shared.Rent(fileLen);
                int read = 0;
                while (read < fileLen)
                {
                    int n = fs.Read(rented, read, fileLen - read);
                    if (n == 0) return false;
                    read += n;
                }
            }
            var reader = new SpanReader(rented, fileLen);

            if (reader.ReadUInt32() != Magic) return false;
            if (reader.ReadInt32() != FormatVersion) return false;
            ReadOnlySpan<byte> fileKey = reader.ReadBytes(32);
            if (expectedKeyHash is not null && !fileKey.SequenceEqual(expectedKeyHash)) return false;
            byte[] keyCopy = fileKey.ToArray();

            var patchMode = (PatchCollisionMode)reader.ReadInt32();
            int patchTriangles = reader.ReadInt32();
            byte worldFlags = reader.ReadByte();
            bool dpArith = (worldFlags & 1) != 0;
            bool useBih = (worldFlags & 2) != 0;
            bool hasDpBounds = (worldFlags & 4) != 0;
            bool hasBih = (worldFlags & 8) != 0;

            if (patchMode != options.PatchCollision || dpArith != options.DarkPlacesArithmetic
                || useBih != (options.Broadphase == CollisionBroadphase.Bih))
                return false;

            Vector3 worldMins = reader.ReadVec3();
            Vector3 worldMaxs = reader.ReadVec3();
            (Vector3 Mins, Vector3 Maxs)? dpWorldBounds = hasDpBounds
                ? (reader.ReadVec3(), reader.ReadVec3())
                : null;

            int stringCount = reader.ReadInt32();
            if (stringCount < 0 || stringCount > 1_000_000) return false;
            var strings = new string[stringCount];
            for (int i = 0; i < stringCount; i++)
            {
                int byteLen = reader.ReadInt32();
                if (byteLen < 0) return false;
                strings[i] = byteLen == 0 ? string.Empty : Encoding.UTF8.GetString(reader.ReadBytes(byteLen));
            }

            int planeTableCount = reader.ReadInt32();
            int matTableCount = reader.ReadInt32();
            if (planeTableCount < 0 || planeTableCount > 4_000_000 || matTableCount < 0 || matTableCount > 1_000_000)
                return false;
            (int planeTableOff, int planeTableBytes) = reader.ReserveTypedSlice<PlaneEntry>(planeTableCount);
            (int matTableOff, int matTableBytes) = reader.ReserveTypedSlice<PlaneMatEntry>(matTableCount);

            Brush[]? worldBrushes = ReadBrushGroup(ref reader, strings,
                planeTableOff, planeTableBytes, matTableOff, matTableBytes, parallel: true, maxDop: preloadMaxDop);
            if (worldBrushes is null) return false;

            CollisionBih? bih = null;
            if (hasBih)
            {
                int nodeCount = reader.ReadInt32();
                int childCount = reader.ReadInt32();
                int leafCount = reader.ReadInt32();
                if (nodeCount < 0 || childCount < 0 || leafCount != worldBrushes.Length) return false;
                var nodes = reader.ReadArray<CollisionBih.Node>(nodeCount);
                var children = reader.ReadArray<int>(childCount);
                var leafMins = reader.ReadArray<Vector3>(leafCount);
                var leafMaxs = reader.ReadArray<Vector3>(leafCount);
                bih = CollisionBih.FromRaw(nodes, children, leafMins, leafMaxs);
            }

            int submodelCount = reader.ReadInt32();
            if (submodelCount < 0 || submodelCount > 65536) return false;
            var submodels = new List<BspCollisionBuilder.Submodel>(submodelCount);
            for (int i = 0; i < submodelCount; i++)
            {
                int nameLen = reader.ReadInt32();
                string name = nameLen == 0 ? string.Empty : Encoding.UTF8.GetString(reader.ReadBytes(nameLen));
                Vector3 sMins = reader.ReadVec3();
                Vector3 sMaxs = reader.ReadVec3();
                Brush[]? sBrushes = ReadBrushGroup(ref reader, strings,
                    planeTableOff, planeTableBytes, matTableOff, matTableBytes, parallel: false, maxDop: 1);
                if (sBrushes is null) return false;
                submodels.Add(new BspCollisionBuilder.Submodel(name, sMins, sMaxs, sBrushes));
            }

            if (reader.Remaining != 0)
                return false;

            var world = new CollisionWorld
            {
                DarkPlacesArithmetic = dpArith,
                UseBih = useBih,
            };
            world.LoadPrebuilt(worldBrushes, worldMins, worldMaxs, bih);
            if (!useBih)
                world.BuildBroadphase();

            loadedKeyHash = keyCopy;
            result = new BspCollisionBuilder.Result
            {
                World = world,
                Submodels = submodels,
                PatchCollision = patchMode,
                PatchTriangles = patchTriangles,
                DarkPlacesWorldBounds = dpWorldBounds,
            };
            return true;
        }
        catch
        {
            loadedKeyHash = null;
            result = null;
            return false;
        }
        finally
        {
            if (rented is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static Brush[]? ReadBrushGroup(
        ref SpanReader reader,
        string[] strings,
        int planeTableOff,
        int planeTableBytes,
        int matTableOff,
        int matTableBytes,
        bool parallel,
        int maxDop)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > 2_000_000) return null;
        if (count == 0) return Array.Empty<Brush>();

        (int recOff, int recBytes) = reader.ReserveTypedSlice<BrushRecord>(count);
        int totalPoints = reader.ReadInt32();
        int totalEdges = reader.ReadInt32();
        int totalSides = reader.ReadInt32();
        if (totalPoints < 0 || totalEdges < 0 || totalSides < 0) return null;

        (int ptsOff, int ptsBytes) = reader.ReserveTypedSlice<Vector3>(totalPoints);
        (int edgesOff, int edgesBytes) = reader.ReserveTypedSlice<Vector3>(totalEdges);
        (int sidesOff, int sidesBytes) = reader.ReserveTypedSlice<CompactSideRecord>(totalSides);

        byte[] raw = reader.Buffer;
        var brushes = new Brush[count];
        bool bad = false;

        void ReconstructRange(int from, int to)
        {
            ReadOnlySpan<BrushRecord> records = MemoryMarshal.Cast<byte, BrushRecord>(raw.AsSpan(recOff, recBytes));
            ReadOnlySpan<Vector3> allPoints = MemoryMarshal.Cast<byte, Vector3>(raw.AsSpan(ptsOff, ptsBytes));
            ReadOnlySpan<Vector3> allEdges = MemoryMarshal.Cast<byte, Vector3>(raw.AsSpan(edgesOff, edgesBytes));
            ReadOnlySpan<CompactSideRecord> allSides = MemoryMarshal.Cast<byte, CompactSideRecord>(raw.AsSpan(sidesOff, sidesBytes));
            ReadOnlySpan<PlaneEntry> planeTable = MemoryMarshal.Cast<byte, PlaneEntry>(raw.AsSpan(planeTableOff, planeTableBytes));
            ReadOnlySpan<PlaneMatEntry> matTable = MemoryMarshal.Cast<byte, PlaneMatEntry>(raw.AsSpan(matTableOff, matTableBytes));

            for (int i = from; i < to; i++)
            {
                ref readonly BrushRecord rec = ref records[i];
                if ((uint)rec.PointStart + (uint)rec.PointCount > (uint)allPoints.Length
                    || (uint)rec.EdgeStart + (uint)rec.EdgeCount > (uint)allEdges.Length
                    || (uint)rec.SideStart + (uint)rec.SideCount > (uint)allSides.Length)
                {
                    Volatile.Write(ref bad, true);
                    return;
                }

                int sc = rec.SideCount;
                var sides = sc == 0 ? Array.Empty<BrushPlane>() : new BrushPlane[sc];
                for (int s = 0; s < sc; s++)
                {
                    ref readonly CompactSideRecord sr = ref allSides[rec.SideStart + s];
                    if ((uint)sr.PlaneIdx >= (uint)planeTable.Length || (uint)sr.MatIdx >= (uint)matTable.Length)
                    {
                        Volatile.Write(ref bad, true);
                        return;
                    }
                    ref readonly PlaneEntry pe = ref planeTable[sr.PlaneIdx];
                    ref readonly PlaneMatEntry me = ref matTable[sr.MatIdx];
                    string? pt = (uint)me.TextureId < (uint)strings.Length ? strings[me.TextureId] : null;
                    sides[s] = new BrushPlane(pe.Normal, pe.Dist, me.SurfaceFlags, me.Contents, pt);
                }
                string? texName = (uint)rec.TextureId < (uint)strings.Length ? strings[rec.TextureId] : null;

                Vector3[] points;
                if (rec.PointCount == 0)
                {
                    points = Array.Empty<Vector3>();
                }
                else if (rec.PointCount == 3)
                {
                    int ps = rec.PointStart;
                    points = new[] { allPoints[ps], allPoints[ps + 1], allPoints[ps + 2] };
                }
                else
                {
                    points = new Vector3[rec.PointCount];
                    allPoints.Slice(rec.PointStart, rec.PointCount).CopyTo(points);
                }

                Vector3[] edges;
                if (rec.EdgeCount == 0)
                {
                    edges = Array.Empty<Vector3>();
                }
                else
                {
                    edges = new Vector3[rec.EdgeCount];
                    allEdges.Slice(rec.EdgeStart, rec.EdgeCount).CopyTo(edges);
                }

                brushes[i] = new Brush(
                    sides, points, edges, rec.Contents, rec.SurfaceFlags,
                    isAabb: (rec.Flags & 1) != 0,
                    hasAabbPlanes: (rec.Flags & 2) != 0,
                    isTriangle: (rec.Flags & 4) != 0,
                    texture: texName,
                    mins: rec.Mins,
                    maxs: rec.Maxs,
                    sourceBspBrushIndex: rec.SourceBspBrushIndex);
            }
        }

        if (parallel && count >= 4096 && maxDop > 1)
        {
            System.Threading.Tasks.Parallel.ForEach(
                Partitioner.Create(0, count, rangeSize: 2048),
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(maxDop, 2, Math.Max(2, Environment.ProcessorCount - 1)) },
                range => ReconstructRange(range.Item1, range.Item2));
        }
        else
        {
            ReconstructRange(0, count);
        }

        return Volatile.Read(ref bad) ? null : brushes;
    }

    private static void TrySaveToFile(string path, string cacheDir, byte[] keyHash, BspCollisionBuilder.Result built)
    {
        string tmpPath = $"{path}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            Directory.CreateDirectory(cacheDir);

            // Build deduplicated string, plane, and plane-material tables across world + submodels so dense
            // maps shrink ~2x (1.08M sides reference ~25k unique planes and ~200 unique texture/flag combos).
            var stringList = new List<string>();
            var stringIds = new Dictionary<string, int>(StringComparer.Ordinal);
            int InternString(string? s)
            {
                if (s is null) return -1;
                if (stringIds.TryGetValue(s, out int id)) return id;
                id = stringList.Count;
                stringList.Add(s);
                stringIds[s] = id;
                return id;
            }

            var planeList = new List<PlaneEntry>();
            var planeIds = new Dictionary<PlaneBitsKey, int>();
            int InternPlane(Vector3 normal, float dist)
            {
                var key = new PlaneBitsKey(normal, dist);
                if (planeIds.TryGetValue(key, out int id)) return id;
                id = planeList.Count;
                planeList.Add(new PlaneEntry { Normal = normal, Dist = dist });
                planeIds[key] = id;
                return id;
            }

            var matList = new List<PlaneMatEntry>();
            var matIds = new Dictionary<PlaneMatKey, int>();
            int InternMat(int surfaceFlags, int contents, int textureId)
            {
                var key = new PlaneMatKey(surfaceFlags, contents, textureId);
                if (matIds.TryGetValue(key, out int id)) return id;
                id = matList.Count;
                matList.Add(new PlaneMatEntry { SurfaceFlags = surfaceFlags, Contents = contents, TextureId = textureId });
                matIds[key] = id;
                return id;
            }

            void CollectTables(IReadOnlyList<Brush> brushes)
            {
                for (int i = 0; i < brushes.Count; i++)
                {
                    Brush b = brushes[i];
                    InternString(b.Texture);
                    for (int s = 0; s < b.Sides.Length; s++)
                    {
                        ref readonly BrushPlane bp = ref b.Sides[s];
                        int tid = InternString(bp.Texture);
                        InternPlane(bp.Normal, bp.Dist);
                        InternMat(bp.SurfaceFlags, bp.Contents, tid);
                    }
                }
            }

            CollectTables(built.World.Brushes);
            for (int i = 0; i < built.Submodels.Count; i++)
                CollectTables(built.Submodels[i].Brushes);

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(Magic);
                bw.Write(FormatVersion);
                bw.Write(keyHash);
                bw.Write((int)built.PatchCollision);
                bw.Write(built.PatchTriangles);

                CollisionBih? bih = built.World.UseBih ? built.World.Bih : null;
                byte worldFlags = (byte)(
                    (built.World.DarkPlacesArithmetic ? 1 : 0)
                    | (built.World.UseBih ? 2 : 0)
                    | (built.DarkPlacesWorldBounds.HasValue ? 4 : 0)
                    | (bih is not null ? 8 : 0));
                bw.Write(worldFlags);
                WriteVec3(bw, built.World.WorldMins);
                WriteVec3(bw, built.World.WorldMaxs);
                if (built.DarkPlacesWorldBounds is { } dpBounds)
                {
                    WriteVec3(bw, dpBounds.Mins);
                    WriteVec3(bw, dpBounds.Maxs);
                }

                bw.Write(stringList.Count);
                for (int i = 0; i < stringList.Count; i++)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(stringList[i]);
                    bw.Write(utf8.Length);
                    bw.Write(utf8);
                }

                bw.Write(planeList.Count);
                bw.Write(matList.Count);
                bw.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(planeList)));
                bw.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(matList)));

                WriteBrushGroup(bw, built.World.Brushes, InternString, InternPlane, InternMat);

                if (bih is not null)
                {
                    ReadOnlySpan<CollisionBih.Node> nodes = bih.RawNodes;
                    ReadOnlySpan<int> children = bih.RawChildren;
                    ReadOnlySpan<Vector3> leafMins = bih.RawLeafMins;
                    ReadOnlySpan<Vector3> leafMaxs = bih.RawLeafMaxs;
                    bw.Write(nodes.Length);
                    bw.Write(children.Length);
                    bw.Write(leafMins.Length);
                    bw.Write(MemoryMarshal.AsBytes(nodes));
                    bw.Write(MemoryMarshal.AsBytes(children));
                    bw.Write(MemoryMarshal.AsBytes(leafMins));
                    bw.Write(MemoryMarshal.AsBytes(leafMaxs));
                }

                bw.Write(built.Submodels.Count);
                for (int i = 0; i < built.Submodels.Count; i++)
                {
                    BspCollisionBuilder.Submodel sm = built.Submodels[i];
                    byte[] nameBytes = Encoding.UTF8.GetBytes(sm.Name);
                    bw.Write(nameBytes.Length);
                    bw.Write(nameBytes);
                    WriteVec3(bw, sm.Mins);
                    WriteVec3(bw, sm.Maxs);
                    WriteBrushGroup(bw, sm.Brushes, InternString, InternPlane, InternMat);
                }
            }

            File.Move(tmpPath, path, overwrite: true);
            PruneCacheDir(cacheDir, path);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static void WriteBrushGroup(
        BinaryWriter bw,
        IReadOnlyList<Brush> brushes,
        Func<string?, int> internString,
        Func<Vector3, float, int> internPlane,
        Func<int, int, int, int> internMat)
    {
        int count = brushes.Count;
        bw.Write(count);
        if (count == 0) return;

        int totalPoints = 0, totalEdges = 0, totalSides = 0;
        for (int i = 0; i < count; i++)
        {
            Brush b = brushes[i];
            totalPoints += b.Points.Length;
            totalEdges += b.EdgeDirs.Length;
            totalSides += b.Sides.Length;
        }

        var records = new BrushRecord[count];
        var allPoints = new Vector3[totalPoints];
        var allEdges = new Vector3[totalEdges];
        var allSides = new CompactSideRecord[totalSides];

        int pOff = 0, eOff = 0, sOff = 0;
        for (int i = 0; i < count; i++)
        {
            Brush b = brushes[i];
            int sideStart = sOff;
            int sideCount = b.Sides.Length;
            for (int s = 0; s < sideCount; s++)
            {
                ref readonly BrushPlane bp = ref b.Sides[s];
                allSides[sOff++] = new CompactSideRecord
                {
                    PlaneIdx = internPlane(bp.Normal, bp.Dist),
                    MatIdx = internMat(bp.SurfaceFlags, bp.Contents, internString(bp.Texture)),
                };
            }

            int pCount = b.Points.Length;
            if (pCount > 0)
            {
                Array.Copy(b.Points, 0, allPoints, pOff, pCount);
            }
            int eCount = b.EdgeDirs.Length;
            if (eCount > 0)
            {
                Array.Copy(b.EdgeDirs, 0, allEdges, eOff, eCount);
            }

            records[i] = new BrushRecord
            {
                SourceBspBrushIndex = b.SourceBspBrushIndex,
                SideStart = sideStart,
                SideCount = sideCount,
                PointStart = pOff,
                PointCount = pCount,
                EdgeStart = eOff,
                EdgeCount = eCount,
                Contents = b.Contents,
                SurfaceFlags = b.SurfaceFlags,
                TextureId = internString(b.Texture),
                Mins = b.Mins,
                Maxs = b.Maxs,
                Flags = (b.IsAabb ? 1 : 0) | (b.HasAabbPlanes ? 2 : 0) | (b.IsTriangle ? 4 : 0),
            };
            pOff += pCount;
            eOff += eCount;
        }

        bw.Write(MemoryMarshal.AsBytes<BrushRecord>(records));
        bw.Write(totalPoints);
        bw.Write(totalEdges);
        bw.Write(totalSides);
        bw.Write(MemoryMarshal.AsBytes<Vector3>(allPoints));
        bw.Write(MemoryMarshal.AsBytes<Vector3>(allEdges));
        bw.Write(MemoryMarshal.AsBytes<CompactSideRecord>(allSides));
    }

    private static void WriteVec3(BinaryWriter bw, Vector3 v)
    {
        bw.Write(v.X);
        bw.Write(v.Y);
        bw.Write(v.Z);
    }

    private static void PruneCacheDir(string cacheDir, string keepPath)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir).GetFiles($"bspcol_v{FormatVersion}_*.bin");
            if (files.Length <= 1) return;
            long total = 0;
            for (int i = 0; i < files.Length; i++) total += files[i].Length;
            if (total <= MaxCacheBytes && files.Length <= MaxCacheFiles) return;

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int remaining = files.Length;
            string keepFull = Path.GetFullPath(keepPath);
            for (int i = 0; i < files.Length && (total > MaxCacheBytes || remaining > MaxCacheFiles); i++)
            {
                if (string.Equals(files[i].FullName, keepFull, StringComparison.Ordinal))
                    continue;
                long len = files[i].Length;
                try
                {
                    files[i].Delete();
                    total -= len;
                    remaining--;
                }
                catch { }
            }
        }
        catch { }
    }

    private ref struct SpanReader
    {
        private readonly byte[] _buffer;
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;

        public SpanReader(byte[] buffer, int length) { _buffer = buffer; _data = buffer.AsSpan(0, length); _pos = 0; }
        public byte[] Buffer => _buffer;
        public int Remaining => _data.Length - _pos;

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            if (count < 0 || _pos + count > _data.Length)
                throw new EndOfStreamException();
            ReadOnlySpan<byte> slice = _data.Slice(_pos, count);
            _pos += count;
            return slice;
        }

        public (int Offset, int ByteLength) ReserveTypedSlice<T>(int count) where T : unmanaged
        {
            if (count == 0) return (0, 0);
            long byteLen = (long)count * Unsafe.SizeOf<T>();
            if (byteLen > int.MaxValue || _pos + (int)byteLen > _data.Length)
                throw new EndOfStreamException();
            int off = _pos;
            _pos += (int)byteLen;
            return (off, (int)byteLen);
        }

        public byte ReadByte() => ReadBytes(1)[0];
        public int ReadInt32() => MemoryMarshal.Read<int>(ReadBytes(4));
        public uint ReadUInt32() => MemoryMarshal.Read<uint>(ReadBytes(4));
        public Vector3 ReadVec3() => MemoryMarshal.Read<Vector3>(ReadBytes(12));

        public T[] ReadArray<T>(int count) where T : unmanaged
        {
            if (count == 0) return Array.Empty<T>();
            long byteLen = (long)count * Unsafe.SizeOf<T>();
            if (byteLen > int.MaxValue || _pos + (int)byteLen > _data.Length)
                throw new EndOfStreamException();
            var arr = new T[count];
            _data.Slice(_pos, (int)byteLen).CopyTo(MemoryMarshal.AsBytes<T>(arr));
            _pos += (int)byteLen;
            return arr;
        }
    }
}
