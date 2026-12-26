using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Cached collision brush plane and bounding-box summary stored alongside triangulated render surfaces in
/// Tier 1 (<c>derived.vcache</c>). Godot-free so it lives in <c>VortexArena.Formats</c>.
/// </summary>
public sealed class VmapCachedBrushSummary
{
    public int BrushId { get; init; }
    public int SubmodelIndex { get; init; }
    public int ContentFlags { get; init; }
    public Vector3 Mins { get; init; }
    public Vector3 Maxs { get; init; }
    public IReadOnlyList<VmapPlane> Planes { get; init; } = Array.Empty<VmapPlane>();
}

/// <summary>
/// Tier 2 baked cache payload (<c>baked.vcache</c>): expensive, versioned, shippable artifacts keyed on the
/// canonical document SHA-256 and an optional recipe hash (e.g. lightmaps, occluders, procedural decoration).
/// </summary>
public sealed class VmapBakedCache
{
    /// <summary>Well-known blob name for baked lightmap atlas/luxel payloads (backlog P3).</summary>
    public const string LightmapsBlob = "lightmaps";

    /// <summary>Well-known blob name for baked Godot occlusion geometry (backlog P4).</summary>
    public const string OccludersBlob = "occluders";

    /// <summary>Well-known blob name for cached procedural decoration output (backlog D13).</summary>
    public const string DecorBlob = "decor";

    public int FormatVersion { get; init; } = VmapBuildCache.BakedFormatVersion;
    public string DocumentHash { get; set; } = string.Empty;
    public string RecipeHash { get; set; } = string.Empty;
    public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> BlobVersions { get; } = new(StringComparer.Ordinal);

    /// <summary>The same blobs in a cache of its own, which another thread may add to.</summary>
    public VmapBakedCache Copy()
    {
        var copy = new VmapBakedCache { FormatVersion = FormatVersion, DocumentHash = DocumentHash, RecipeHash = RecipeHash };
        foreach (var (name, data) in Blobs)
            copy.SetBlob(name, data, GetBlobVersion(name));
        return copy;
    }

    /// <summary>Retrieve a named binary blob if present.</summary>
    public bool TryGetBlob(string name, [NotNullWhen(true)] out byte[]? data)
    {
        if (string.IsNullOrEmpty(name))
        {
            data = null;
            return false;
        }
        return Blobs.TryGetValue(name, out data);
    }

    /// <summary>Schema version recorded for <paramref name="name"/>, defaulting to 1 when unspecified.</summary>
    public int GetBlobVersion(string name)
        => BlobVersions.TryGetValue(name, out int version) ? version : 1;

    /// <summary>Store a named versioned binary blob.</summary>
    public void SetBlob(string name, byte[] data, int version = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(data);
        Blobs[name] = data;
        BlobVersions[name] = version;
    }
}

/// <summary>
/// Two-tier build cache for <c>.vmap</c> documents (backlog P6):
/// <list type="bullet">
///   <item><b>Tier 1 — Derived (<c>derived.vcache</c>, local &amp; disposable):</b> triangulated
///     <see cref="VmapSurface"/> buffers and collision brush plane/bound summaries keyed on the document SHA-256
///     and <see cref="VmapSurfaceOptions"/> signature. Rebuilt silently on any miss, version mismatch, hash
///     mismatch, or corruption. Deleting the cache directory costs rebuild time only, never correctness.</item>
///   <item><b>Tier 2 — Baked (<c>baked.vcache</c>, versioned &amp; shippable):</b> named binary blobs
///     (<c>"lightmaps"</c>, <c>"occluders"</c>, <c>"decor"</c>) keyed on the document SHA-256 and an optional
///     recipe hash. On any miss or hash mismatch this loader NEVER silently serves stale data — it returns
///     <c>false</c> with a plain <c>missReason</c> so the host degrades cleanly (unlit / no occluders).</item>
/// </list>
/// </summary>
public static class VmapBuildCache
{
    public const string DerivedFileName = "derived.vcache";
    public const string BakedFileName = "baked.vcache";

    public const int DerivedFormatVersion = 3;
    public const int BakedFormatVersion = 1;
    public const int OccluderBlobVersion = 2;

    private static readonly byte[] DerivedMagic = "VDER"u8.ToArray();
    private static readonly byte[] BakedMagic = "VBAK"u8.ToArray();
    private static readonly byte[] OccluderMagic = "VOCC"u8.ToArray();

    private const int Sha256Bytes = 32;
    private const int MaxStringBytes = 1024 * 1024;
    private const int MaxSurfaceCount = 250_000;
    private const int MaxLayerCount = 64;
    private const int MaxVertexCount = 20_000_000;
    private const int MaxIndexCount = 60_000_000;
    private const int MaxBrushSummaryCount = 500_000;
    private const int MaxPlanesPerBrush = 4096;
    private const int MaxBlobCount = 1024;
    private const int MaxBlobBytes = 256 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // =============================================================================================
    //  Canonical Document Hash & Cache Paths
    // =============================================================================================

    // The procedural sky and the weather are drawn over the finished map. Changing them must not throw away its
    // geometry and baked light, so these lines stay out of the hash. The one thing the caches do hold from them is
    // the light of the sky, which goes in as a rounded summary.
    internal const string AtmosphereKeyPrefix = "atmo_";

    private static string WithoutAtmosphere(string text)
    {
        const string start = "k \"" + AtmosphereKeyPrefix;
        if (!text.Contains(start, StringComparison.Ordinal))
            return text;
        var kept = new StringBuilder(text.Length);
        int at = 0;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at);
            end = end < 0 ? text.Length : end + 1;
            ReadOnlySpan<char> line = text.AsSpan(at, end - at);
            if (!line.TrimStart().StartsWith(start, StringComparison.Ordinal))
                kept.Append(line);
            at = end;
        }
        return kept.ToString();
    }

    /// <summary>
    /// Compute the deterministic lowercase SHA-256 hex digest of <paramref name="doc"/> over its canonical
    /// <see cref="VmapText"/> representation plus sorted uncompressed blend-map payloads (if any).
    /// Platform- and locale-independent: avoids platform zlib differences by hashing raw texel payloads
    /// sorted by <see cref="VmapBlendMap.Id"/> with little-endian IEEE 754 floats.
    /// </summary>
    public static string ComputeDocumentHash(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        using var hasher = new BufferedHash();

        string canonicalText = WithoutAtmosphere(VmapText.Write(doc, includeBlendMaps: false));
        canonicalText += Lighting.SkyBake.Signature(doc);
        byte[] textBytes = Utf8NoBom.GetBytes(canonicalText);
        hasher.AppendData(textBytes);

        // Domain separator + sorted blend-map payloads (raw, uncompressed, id-ordered).
        Span<byte> scratch = stackalloc byte[48];
        scratch[0] = 0x00;
        hasher.AppendData(scratch[..1]);

        if (doc.BlendMaps.Count == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(scratch, 0);
            hasher.AppendData(scratch[..4]);
        }
        else
        {
            var sorted = new List<VmapBlendMap>(doc.BlendMaps);
            sorted.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            BinaryPrimitives.WriteInt32LittleEndian(scratch, sorted.Count);
            hasher.AppendData(scratch[..4]);

            foreach (VmapBlendMap bm in sorted)
            {
                BinaryPrimitives.WriteInt32LittleEndian(scratch[0..4], bm.Id);
                BinaryPrimitives.WriteInt32LittleEndian(scratch[4..8], bm.Width);
                BinaryPrimitives.WriteInt32LittleEndian(scratch[8..12], bm.Height);
                WriteCanonicalFloat(scratch[12..16], bm.UnitsPerTexel);
                WriteCanonicalFloat(scratch[16..20], bm.Projection.AxisU.X);
                WriteCanonicalFloat(scratch[20..24], bm.Projection.AxisU.Y);
                WriteCanonicalFloat(scratch[24..28], bm.Projection.AxisU.Z);
                WriteCanonicalFloat(scratch[28..32], bm.Projection.AxisV.X);
                WriteCanonicalFloat(scratch[32..36], bm.Projection.AxisV.Y);
                WriteCanonicalFloat(scratch[36..40], bm.Projection.AxisV.Z);
                WriteCanonicalFloat(scratch[40..44], bm.Projection.OffsetU);
                WriteCanonicalFloat(scratch[44..48], bm.Projection.OffsetV);
                hasher.AppendData(scratch);

                byte[] texels = bm.Texels ?? Array.Empty<byte>();
                BinaryPrimitives.WriteInt32LittleEndian(scratch[..4], texels.Length);
                hasher.AppendData(scratch[..4]);
                if (texels.Length > 0)
                    hasher.AppendData(texels);
            }
        }

        byte[] digest = hasher.GetHashAndReset();
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Compute a deterministic SHA-256 signature over every field of <paramref name="options"/> (including
    /// sorted <see cref="VmapSurfaceOptions.HiddenSubmodels"/> and <see cref="VmapVisibility"/> state) so
    /// changing any build option automatically invalidates the Tier 1 derived cache.
    /// </summary>
    public static string ComputeOptionsKey(VmapSurfaceOptions? options)
    {
        options ??= new VmapSurfaceOptions();

        using var hasher = new BufferedHash();
        Span<byte> buf = stackalloc byte[32];

        int atlasPageSize = options.BlendAtlasPageSize > 0
            ? options.BlendAtlasPageSize
            : VmapBlendAtlas.DefaultPageSize;

        buf[0] = (byte)(options.IncludeSky ? 1 : 0);
        buf[1] = (byte)(options.IncludeToolBrushes ? 1 : 0);
        buf[2] = (byte)(options.CullOccludedFaces ? 1 : 0);
        buf[3] = (byte)(options.Visibility is not null ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], options.PatchSubdivisions);
        BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], atlasPageSize);
        hasher.AppendData(buf[..12]);

        AppendSortedIntSet(hasher, options.HiddenSubmodels);
        AppendSortedIntSet(hasher, options.HiddenPatches);

        if (options.Visibility is { } vis)
        {
            buf[0] = (byte)(vis.IncludeToolBrushes ? 1 : 0);
            buf[1] = (byte)(vis.HasRegion ? 1 : 0);
            hasher.AppendData(buf[..2]);

            AppendSortedIntSet(hasher, vis.HiddenSubmodels);
            AppendSortedIntSet(hasher, vis.HiddenGroups);
            AppendSortedIntSet(hasher, vis.HiddenBrushIds);
            AppendSortedIntSet(hasher, vis.HiddenPatchIds);
            AppendSortedIntSet(hasher, vis.HiddenEntityIds);

            if (vis.HasRegion)
            {
                Vector3 lo = vis.RegionMins!.Value;
                Vector3 hi = vis.RegionMaxs!.Value;
                WriteCanonicalFloat(buf[0..4], lo.X);
                WriteCanonicalFloat(buf[4..8], lo.Y);
                WriteCanonicalFloat(buf[8..12], lo.Z);
                WriteCanonicalFloat(buf[12..16], hi.X);
                WriteCanonicalFloat(buf[16..20], hi.Y);
                WriteCanonicalFloat(buf[20..24], hi.Z);
                hasher.AppendData(buf[..24]);
            }
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Sidecar cache directory beside a <c>.vmap</c> file: <c>&lt;vmapPath&gt;.cache</c>
    /// (for example <c>maps/arena.vmap</c> -&gt; <c>maps/arena.vmap.cache</c>).
    /// </summary>
    public static string CacheDirFor(string vmapPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(vmapPath);
        string trimmed = vmapPath.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            throw new ArgumentException("vmapPath cannot consist solely of directory separators.", nameof(vmapPath));
        return trimmed + ".cache";
    }

    public static string DerivedPath(string cacheDir) => Path.Combine(cacheDir, DerivedFileName);

    public static string BakedPath(string cacheDir) => Path.Combine(cacheDir, BakedFileName);

    // =============================================================================================
    //  Tier 1 — Derived (derived.vcache, disposable, local)
    // =============================================================================================

    /// <summary>
    /// Build collision brush plane/bound summaries for every valid brush in <paramref name="doc"/>.
    /// </summary>
    public static IReadOnlyList<VmapCachedBrushSummary> BuildBrushSummaries(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var list = new List<VmapCachedBrushSummary>(doc.Brushes.Count);
        foreach (VmapBrush brush in doc.Brushes)
        {
            if (brush.Faces.Count < 4)
                continue;
            if (!VmapWinding.TryGetBounds(brush, out Vector3 mins, out Vector3 maxs))
                continue;

            var planes = new VmapPlane[brush.Faces.Count];
            for (int i = 0; i < brush.Faces.Count; i++)
                planes[i] = brush.Faces[i].Plane;

            list.Add(new VmapCachedBrushSummary
            {
                BrushId = brush.Id,
                SubmodelIndex = brush.SubmodelIndex,
                ContentFlags = brush.ContentFlags,
                Mins = mins,
                Maxs = maxs,
                Planes = planes,
            });
        }
        return list;
    }

    /// <summary>
    /// Try to load Tier 1 derived surfaces from <c>&lt;cacheDir&gt;/derived.vcache</c>. Returns <c>false</c>
    /// on missing file, I/O error, corrupt data, checksum failure, version mismatch, document hash mismatch,
    /// or options signature mismatch.
    /// </summary>
    public static bool TryLoadDerived(
        string cacheDir,
        string docHash,
        string optionsKey,
        out IReadOnlyList<VmapSurface> surfaces)
        => TryLoadDerived(cacheDir, docHash, optionsKey, out surfaces, out _);

    /// <summary>
    /// Try to load Tier 1 derived surfaces and collision brush summaries from <c>&lt;cacheDir&gt;/derived.vcache</c>.
    /// </summary>
    public static bool TryLoadDerived(
        string cacheDir,
        string docHash,
        string optionsKey,
        out IReadOnlyList<VmapSurface> surfaces,
        out IReadOnlyList<VmapCachedBrushSummary> brushSummaries)
    {
        surfaces = Array.Empty<VmapSurface>();
        brushSummaries = Array.Empty<VmapCachedBrushSummary>();

        if (string.IsNullOrEmpty(cacheDir) || string.IsNullOrEmpty(docHash) || optionsKey is null)
            return false;

        string path = DerivedPath(cacheDir);
        if (!File.Exists(path))
            return false;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return TryLoadDerivedBytes(bytes, docHash, optionsKey, out surfaces, out brushSummaries);
    }

    /// <summary>
    /// Parse and validate a Tier 1 <c>derived.vcache</c> buffer against <paramref name="docHash"/> and
    /// <paramref name="optionsKey"/>.
    /// </summary>
    public static bool TryLoadDerivedBytes(
        ReadOnlySpan<byte> bytes,
        string docHash,
        string optionsKey,
        out IReadOnlyList<VmapSurface> surfaces,
        out IReadOnlyList<VmapCachedBrushSummary> brushSummaries)
    {
        surfaces = Array.Empty<VmapSurface>();
        brushSummaries = Array.Empty<VmapCachedBrushSummary>();

        if (string.IsNullOrEmpty(docHash) || optionsKey is null)
            return false;
        if (!VerifyChecksumEnvelope(bytes, DerivedMagic, out int payloadLength))
            return false;

        try
        {
            using var ms = new MemoryStream(bytes[..payloadLength].ToArray(), writable: false);
            using var reader = new BinaryReader(ms, Utf8NoBom, leaveOpen: false);

            // Skip 4-byte magic already verified above.
            ms.Position = DerivedMagic.Length;

            int version = reader.ReadInt32();
            if (version != DerivedFormatVersion)
                return false;

            if (!TryReadString(reader, out string cachedDocHash)
                || !string.Equals(cachedDocHash, docHash, StringComparison.Ordinal))
                return false;

            if (!TryReadString(reader, out string cachedOptionsKey)
                || !string.Equals(cachedOptionsKey, optionsKey, StringComparison.Ordinal))
                return false;

            int surfaceCount = reader.ReadInt32();
            if (surfaceCount < 0 || surfaceCount > MaxSurfaceCount)
                return false;

            var loadedSurfaces = new List<VmapSurface>(Math.Min(surfaceCount, 1024));
            for (int s = 0; s < surfaceCount; s++)
            {
                if (!TryReadSurface(reader, out VmapSurface? surface))
                    return false;
                loadedSurfaces.Add(surface!);
            }

            int summaryCount = reader.ReadInt32();
            if (summaryCount < 0 || summaryCount > MaxBrushSummaryCount)
                return false;

            var loadedSummaries = new List<VmapCachedBrushSummary>(Math.Min(summaryCount, 1024));
            for (int b = 0; b < summaryCount; b++)
            {
                if (!TryReadBrushSummary(reader, out VmapCachedBrushSummary? summary))
                    return false;
                loadedSummaries.Add(summary!);
            }

            if (ms.Position != payloadLength)
                return false;

            surfaces = loadedSurfaces;
            brushSummaries = loadedSummaries;
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            surfaces = Array.Empty<VmapSurface>();
            brushSummaries = Array.Empty<VmapCachedBrushSummary>();
            return false;
        }
    }

    /// <summary>
    /// Atomically write Tier 1 derived surfaces (and optional collision brush summaries) to
    /// <c>&lt;cacheDir&gt;/derived.vcache</c> via a same-directory temp file + move.
    /// </summary>
    public static void SaveDerived(
        string cacheDir,
        string docHash,
        string optionsKey,
        IReadOnlyList<VmapSurface> surfaces,
        IReadOnlyList<VmapCachedBrushSummary>? brushSummaries = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(docHash);
        ArgumentNullException.ThrowIfNull(optionsKey);
        ArgumentNullException.ThrowIfNull(surfaces);

        using var ms = new MemoryStream(capacity: Math.Max(4096, surfaces.Count * 256));
        using (var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true))
        {
            writer.Write(DerivedMagic);
            writer.Write(DerivedFormatVersion);
            WriteString(writer, docHash);
            WriteString(writer, optionsKey);

            writer.Write(surfaces.Count);
            for (int i = 0; i < surfaces.Count; i++)
                WriteSurface(writer, surfaces[i]);

            IReadOnlyList<VmapCachedBrushSummary> summaries = brushSummaries ?? Array.Empty<VmapCachedBrushSummary>();
            writer.Write(summaries.Count);
            for (int i = 0; i < summaries.Count; i++)
                WriteBrushSummary(writer, summaries[i]);

            writer.Flush();
        }

        byte[] finalBytes = AppendChecksum(ms);
        WriteFileAtomic(cacheDir, DerivedFileName, finalBytes);
    }

    /// <summary>
    /// Load cached Tier 1 surfaces when <paramref name="cacheDir"/> holds a valid <c>derived.vcache</c>
    /// matching <paramref name="doc"/> and <paramref name="options"/>; otherwise rebuild silently via
    /// <see cref="VmapGeometryBuilder.BuildSurfaces(VmapDocument, VmapSurfaceOptions)"/> and persist to
    /// <paramref name="cacheDir"/> (best-effort if the directory is read-only).
    /// </summary>
    public static IReadOnlyList<VmapSurface> GetOrBuildSurfaces(
        VmapDocument doc,
        VmapSurfaceOptions? options,
        string? cacheDir,
        out bool cacheHit)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string docHash = ComputeDocumentHash(doc);
        return GetOrBuildSurfaces(doc, options, cacheDir, docHash, out cacheHit);
    }

    /// <summary>
    /// Same as <see cref="GetOrBuildSurfaces(VmapDocument, VmapSurfaceOptions?, string?, out bool)"/>, reusing
    /// a precomputed <paramref name="docHash"/> (for example computed immediately on load before runtime
    /// submodel assignment touches entity fields).
    /// </summary>
    public static IReadOnlyList<VmapSurface> GetOrBuildSurfaces(
        VmapDocument doc,
        VmapSurfaceOptions? options,
        string? cacheDir,
        string docHash,
        out bool cacheHit)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrEmpty(docHash);

        options ??= new VmapSurfaceOptions { CullOccludedFaces = true };
        string optionsKey = ComputeOptionsKey(options);

        if (!string.IsNullOrEmpty(cacheDir)
            && TryLoadDerived(cacheDir, docHash, optionsKey, out IReadOnlyList<VmapSurface> cached))
        {
            cacheHit = true;
            return cached;
        }

        cacheHit = false;
        IReadOnlyList<VmapSurface> built = VmapGeometryBuilder.BuildSurfaces(doc, options);

        if (!string.IsNullOrEmpty(cacheDir))
        {
            try
            {
                IReadOnlyList<VmapCachedBrushSummary> summaries = BuildBrushSummaries(doc);
                SaveDerived(cacheDir, docHash, optionsKey, built, summaries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disposable cache: a read-only or unavailable cache directory must never break loading.
            }
        }

        return built;
    }

    // =============================================================================================
    //  Tier 2 — Baked (baked.vcache, versioned, shippable alongside .vmap)
    // =============================================================================================

    /// <summary>
    /// Try to load Tier 2 baked blobs from <c>&lt;cacheDir&gt;/baked.vcache</c>. On any miss, corruption,
    /// version mismatch, or document hash mismatch this NEVER silently serves stale data: it returns
    /// <c>false</c> with a human-readable <paramref name="missReason"/> so the caller runs degraded and logs why.
    /// </summary>
    public static bool TryLoadBaked(
        string? cacheDir,
        string docHash,
        [NotNullWhen(true)] out VmapBakedCache? baked,
        out string? missReason)
        => TryLoadBaked(cacheDir, docHash, expectedRecipeHash: null, out baked, out missReason);

    /// <summary>
    /// Try to load Tier 2 baked blobs from <c>&lt;cacheDir&gt;/baked.vcache</c>, additionally verifying
    /// <paramref name="expectedRecipeHash"/> when non-null.
    /// </summary>
    public static bool TryLoadBaked(
        string? cacheDir,
        string docHash,
        string? expectedRecipeHash,
        [NotNullWhen(true)] out VmapBakedCache? baked,
        out string? missReason)
    {
        baked = null;
        if (string.IsNullOrEmpty(docHash))
        {
            missReason = "document hash is empty";
            return false;
        }
        if (string.IsNullOrEmpty(cacheDir))
        {
            missReason = "no cache directory configured";
            return false;
        }

        string path = BakedPath(cacheDir);
        if (!File.Exists(path))
        {
            missReason = $"baked cache missing ('{path}' not found)";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            missReason = $"baked cache unreadable ({ex.Message})";
            return false;
        }

        return TryLoadBakedBytes(bytes, docHash, expectedRecipeHash, out baked, out missReason);
    }

    /// <summary>
    /// Try to load a shipped Tier 2 <c>baked.vcache</c> stored beside a <c>.vmap</c> inside the VFS
    /// (at <c>&lt;vmapVpath&gt;.cache/baked.vcache</c>).
    /// </summary>
    public static bool TryLoadBakedFromVfs(
        VirtualFileSystem? vfs,
        string vmapVpath,
        string docHash,
        [NotNullWhen(true)] out VmapBakedCache? baked,
        out string? missReason,
        string? expectedRecipeHash = null)
    {
        baked = null;
        if (vfs is null || string.IsNullOrWhiteSpace(vmapVpath))
        {
            missReason = "VFS baked cache path unavailable";
            return false;
        }

        string normalized = vmapVpath.Replace('\\', '/').TrimEnd('/');
        string bakedVpath = $"{normalized}.cache/{BakedFileName}";
        if (!vfs.Exists(bakedVpath))
        {
            missReason = $"baked cache missing ('{bakedVpath}' not found in VFS)";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = vfs.ReadBytes(bakedVpath);
        }
        catch (AssetParseException ex)
        {
            missReason = $"baked cache unreadable in VFS ({ex.Message})";
            return false;
        }

        return TryLoadBakedBytes(bytes, docHash, expectedRecipeHash, out baked, out missReason);
    }

    /// <summary>
    /// Parse and validate raw <c>baked.vcache</c> bytes against <paramref name="docHash"/> and optional
    /// <paramref name="expectedRecipeHash"/>.
    /// </summary>
    public static bool TryLoadBakedBytes(
        ReadOnlySpan<byte> bytes,
        string docHash,
        string? expectedRecipeHash,
        [NotNullWhen(true)] out VmapBakedCache? baked,
        out string? missReason)
    {
        baked = null;
        if (string.IsNullOrEmpty(docHash))
        {
            missReason = "document hash is empty";
            return false;
        }
        if (bytes.Length < BakedMagic.Length + sizeof(int) + Sha256Bytes)
        {
            missReason = "baked cache corrupt (file truncated)";
            return false;
        }
        if (!bytes[..BakedMagic.Length].SequenceEqual(BakedMagic))
        {
            missReason = "baked cache corrupt (invalid magic header)";
            return false;
        }
        if (!VerifyChecksumEnvelope(bytes, BakedMagic, out int payloadLength))
        {
            missReason = "baked cache corrupt (checksum mismatch)";
            return false;
        }

        try
        {
            using var ms = new MemoryStream(bytes[..payloadLength].ToArray(), writable: false);
            using var reader = new BinaryReader(ms, Utf8NoBom, leaveOpen: false);

            ms.Position = BakedMagic.Length;

            int version = reader.ReadInt32();
            if (version != BakedFormatVersion)
            {
                missReason = $"baked cache version mismatch (found v{version}, expected v{BakedFormatVersion})";
                return false;
            }

            if (!TryReadString(reader, out string cachedDocHash))
            {
                missReason = "baked cache corrupt (unreadable document hash)";
                return false;
            }
            if (!string.Equals(cachedDocHash, docHash, StringComparison.Ordinal))
            {
                missReason = $"baked cache stale: document hash mismatch (cached {ShortHash(cachedDocHash)}, current {ShortHash(docHash)})";
                return false;
            }

            if (!TryReadString(reader, out string cachedRecipeHash))
            {
                missReason = "baked cache corrupt (unreadable recipe hash)";
                return false;
            }
            if (expectedRecipeHash is not null
                && !string.Equals(cachedRecipeHash, expectedRecipeHash, StringComparison.Ordinal))
            {
                missReason = $"baked cache stale: recipe hash mismatch (cached '{ShortHash(cachedRecipeHash)}', expected '{ShortHash(expectedRecipeHash)}')";
                return false;
            }

            int blobCount = reader.ReadInt32();
            if (blobCount < 0 || blobCount > MaxBlobCount)
            {
                missReason = $"baked cache corrupt (invalid blob count {blobCount})";
                return false;
            }

            var result = new VmapBakedCache
            {
                FormatVersion = version,
                DocumentHash = cachedDocHash,
                RecipeHash = cachedRecipeHash,
            };

            for (int i = 0; i < blobCount; i++)
            {
                if (!TryReadString(reader, out string name) || string.IsNullOrEmpty(name))
                {
                    missReason = "baked cache corrupt (empty or unreadable blob name)";
                    return false;
                }
                int blobVersion = reader.ReadInt32();
                int byteCount = reader.ReadInt32();
                long remaining = payloadLength - ms.Position;
                if (byteCount < 0 || byteCount > MaxBlobBytes || byteCount > remaining)
                {
                    missReason = $"baked cache corrupt (blob '{name}' length {byteCount} out of range)";
                    return false;
                }
                byte[] data = reader.ReadBytes(byteCount);
                if (data.Length != byteCount)
                {
                    missReason = $"baked cache corrupt (truncated blob '{name}')";
                    return false;
                }
                result.Blobs[name] = data;
                result.BlobVersions[name] = blobVersion;
            }

            if (ms.Position != payloadLength)
            {
                missReason = "baked cache corrupt (unexpected trailing bytes)";
                return false;
            }

            baked = result;
            missReason = null;
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            baked = null;
            missReason = $"baked cache corrupt ({ex.Message})";
            return false;
        }
    }

    /// <summary>
    /// Atomically write Tier 2 baked blobs to <c>&lt;cacheDir&gt;/baked.vcache</c> via a same-directory temp
    /// file + move.
    /// </summary>
    public static void SaveBaked(string cacheDir, string docHash, VmapBakedCache baked)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(docHash);
        ArgumentNullException.ThrowIfNull(baked);

        using var ms = new MemoryStream(capacity: 4096);
        using (var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true))
        {
            writer.Write(BakedMagic);
            writer.Write(BakedFormatVersion);
            WriteString(writer, docHash);
            WriteString(writer, baked.RecipeHash ?? string.Empty);

            // Sort blob keys deterministically so identical bakes write identical bytes.
            var keys = new List<string>(baked.Blobs.Keys);
            keys.Sort(StringComparer.Ordinal);

            writer.Write(keys.Count);
            foreach (string key in keys)
            {
                byte[] payload = baked.Blobs[key] ?? Array.Empty<byte>();
                WriteString(writer, key);
                writer.Write(baked.GetBlobVersion(key));
                writer.Write(payload.Length);
                if (payload.Length > 0)
                    writer.Write(payload);
            }

            writer.Flush();
        }

        byte[] finalBytes = AppendChecksum(ms);
        WriteFileAtomic(cacheDir, BakedFileName, finalBytes);
    }

    /// <summary>
    /// Atomically update a single named blob inside <c>&lt;cacheDir&gt;/baked.vcache</c> for
    /// <paramref name="docHash"/> while preserving every other valid blob already stored for that exact
    /// document hash (for example writing <c>"occluders"</c> without clobbering <c>"lightmaps"</c> or
    /// <c>"decor"</c>).
    /// </summary>
    public static VmapBakedCache SaveOrUpdateBakedBlob(
        string cacheDir,
        string docHash,
        string blobName,
        byte[] blobData,
        int blobVersion = 1,
        string? recipeHash = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(docHash);
        ArgumentException.ThrowIfNullOrEmpty(blobName);
        ArgumentNullException.ThrowIfNull(blobData);

        var updates = new Dictionary<string, (byte[] Data, int Version)>(1, StringComparer.Ordinal)
        {
            [blobName] = (blobData, blobVersion),
        };
        return SaveOrUpdateBakedBlobs(cacheDir, docHash, updates, recipeHash);
    }

    /// <summary>
    /// Atomically merge one or more named blobs into <c>&lt;cacheDir&gt;/baked.vcache</c> for
    /// <paramref name="docHash"/>, preserving any other sibling blobs already stored for that hash.
    /// </summary>
    public static VmapBakedCache SaveOrUpdateBakedBlobs(
        string cacheDir,
        string docHash,
        IReadOnlyDictionary<string, (byte[] Data, int Version)> updates,
        string? recipeHash = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(docHash);
        ArgumentNullException.ThrowIfNull(updates);

        TryLoadBaked(cacheDir, docHash, expectedRecipeHash: null, out VmapBakedCache? existing, out _);

        var merged = new VmapBakedCache
        {
            FormatVersion = BakedFormatVersion,
            DocumentHash = docHash,
            RecipeHash = recipeHash ?? existing?.RecipeHash ?? string.Empty,
        };

        if (existing is not null)
        {
            foreach (KeyValuePair<string, byte[]> kv in existing.Blobs)
            {
                merged.Blobs[kv.Key] = kv.Value;
                merged.BlobVersions[kv.Key] = existing.GetBlobVersion(kv.Key);
            }
        }

        foreach (KeyValuePair<string, (byte[] Data, int Version)> kv in updates)
        {
            if (string.IsNullOrEmpty(kv.Key))
                continue;
            merged.Blobs[kv.Key] = kv.Value.Data ?? Array.Empty<byte>();
            merged.BlobVersions[kv.Key] = kv.Value.Version;
        }

        SaveBaked(cacheDir, docHash, merged);
        return merged;
    }

    /// <summary>
    /// Atomically remove a single named blob (and its version entry) from <c>&lt;cacheDir&gt;/baked.vcache</c>
    /// when a matching cache for <paramref name="docHash"/> exists, preserving every sibling blob. Returns
    /// <c>true</c> if the blob was present and removed.
    /// </summary>
    public static bool RemoveBakedBlob(string cacheDir, string docHash, string blobName)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(docHash);
        ArgumentException.ThrowIfNullOrEmpty(blobName);

        if (!TryLoadBaked(cacheDir, docHash, expectedRecipeHash: null, out VmapBakedCache? existing, out _)
            || existing is null)
        {
            return false;
        }

        bool removedBlob = existing.Blobs.Remove(blobName);
        bool removedVer = existing.BlobVersions.Remove(blobName);
        if (!removedBlob && !removedVer)
            return false;

        SaveBaked(cacheDir, docHash, existing);
        return true;
    }

    // =============================================================================================
    //  Baked Occluder Blob Codec (Quake-space triangle mesh for Godot ArrayOccluder3D)
    // =============================================================================================

    /// <summary>
    /// Encode a Quake-space triangle mesh into the canonical binary format stored under
    /// <see cref="VmapBakedCache.OccludersBlob"/> (<c>"occluders"</c>).
    /// </summary>
    public static byte[] EncodeOccluderBlob(ReadOnlySpan<Vector3> quakeVertices, ReadOnlySpan<int> indices)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Occluder index count must be a multiple of 3.", nameof(indices));

        int totalBytes = OccluderMagic.Length + sizeof(int) * 3
            + quakeVertices.Length * sizeof(float) * 3
            + indices.Length * sizeof(int);

        var data = new byte[totalBytes];
        Span<byte> span = data;
        OccluderMagic.CopyTo(span);
        int at = OccluderMagic.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), OccluderBlobVersion); at += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), quakeVertices.Length); at += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), indices.Length); at += 4;

        for (int i = 0; i < quakeVertices.Length; i++)
        {
            Vector3 v = quakeVertices[i];
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), BitConverter.SingleToInt32Bits(v.X)); at += 4;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), BitConverter.SingleToInt32Bits(v.Y)); at += 4;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), BitConverter.SingleToInt32Bits(v.Z)); at += 4;
        }
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            if ((uint)idx >= (uint)quakeVertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Occluder index {idx} out of bounds [0, {quakeVertices.Length}).");
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), idx); at += 4;
        }

        return data;
    }

    /// <summary>
    /// Decode a <see cref="VmapBakedCache.OccludersBlob"/> payload into Quake-space vertices and triangle indices.
    /// Returns <c>false</c> on corrupt, truncated, or unsupported version data.
    /// </summary>
    public static bool TryDecodeOccluderBlob(
        ReadOnlySpan<byte> blob, out Vector3[] quakeVertices, out int[] indices)
    {
        quakeVertices = Array.Empty<Vector3>();
        indices = Array.Empty<int>();

        const int headerSize = 4 + 4 + 4 + 4;
        if (blob.Length < headerSize || !blob[..OccluderMagic.Length].SequenceEqual(OccluderMagic))
            return false;

        int at = OccluderMagic.Length;
        int version = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4)); at += 4;
        if (version != OccluderBlobVersion)
            return false;

        int vertCount = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4)); at += 4;
        int idxCount = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4)); at += 4;
        if (vertCount <= 0 || vertCount > MaxVertexCount
            || idxCount <= 0 || idxCount > MaxIndexCount
            || (idxCount % 3) != 0)
            return false;

        long expectedLen = headerSize + (long)vertCount * 12L + (long)idxCount * 4L;
        if (blob.Length != expectedLen)
            return false;

        var verts = new Vector3[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            float x = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4))); at += 4;
            float y = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4))); at += 4;
            float z = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4))); at += 4;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return false;
            verts[i] = new Vector3(x, y, z);
        }

        var tris = new int[idxCount];
        for (int i = 0; i < idxCount; i++)
        {
            int idx = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(at, 4)); at += 4;
            if ((uint)idx >= (uint)vertCount)
                return false;
            tris[i] = idx;
        }

        quakeVertices = verts;
        indices = tris;
        return true;
    }

    // =============================================================================================
    //  Binary serialization helpers
    // =============================================================================================

    private static void WriteSurface(BinaryWriter w, VmapSurface s)
    {
        WriteString(w, s.Material);
        WriteString(w, s.StackKey);
        w.Write(s.SurfaceFlags);
        w.Write(s.BlendAtlasPage);

        w.Write(s.ExtraLayers.Count);
        for (int i = 0; i < s.ExtraLayers.Count; i++)
        {
            VmapFaceLayer l = s.ExtraLayers[i];
            WriteString(w, l.Material);
            w.Write((int)l.Blend);
            w.Write(l.WeightChannel);
            WriteVec3(w, l.Projection.AxisU);
            WriteVec3(w, l.Projection.AxisV);
            w.Write(l.Projection.OffsetU);
            w.Write(l.Projection.OffsetV);
        }

        int vCount = s.Positions.Count;
        w.Write(vCount);
        for (int i = 0; i < vCount; i++)
            WriteVec3(w, s.Positions[i]);
        for (int i = 0; i < vCount; i++)
            WriteVec3(w, i < s.Normals.Count ? s.Normals[i] : Vector3.UnitZ);
        for (int i = 0; i < vCount; i++)
            WriteVec2(w, i < s.Uvs.Count ? s.Uvs[i] : Vector2.Zero);

        int bCount = s.BlendUvs.Count == vCount ? vCount : 0;
        w.Write(bCount);
        for (int i = 0; i < bCount; i++)
            WriteVec2(w, s.BlendUvs[i]);

        w.Write(s.Indices.Count);
        for (int i = 0; i < s.Indices.Count; i++)
            w.Write(s.Indices[i]);

        w.Write(s.Sources.Count);
        foreach ((int first, int brush, int face) in s.Sources)
        {
            w.Write(first);
            w.Write(brush);
            w.Write(face);
        }
    }

    private static bool TryReadSurface(BinaryReader r, out VmapSurface? surface)
    {
        surface = null;
        Stream stream = r.BaseStream;

        if (!TryReadString(r, out string material))
            return false;
        if (!TryReadString(r, out string stackKey))
            return false;

        int surfaceFlags = r.ReadInt32();
        int blendAtlasPage = r.ReadInt32();

        int layerCount = r.ReadInt32();
        if (layerCount < 0 || layerCount > MaxLayerCount)
            return false;

        VmapFaceLayer[] extraLayers = layerCount == 0
            ? Array.Empty<VmapFaceLayer>()
            : new VmapFaceLayer[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            if (!TryReadString(r, out string layerMat))
                return false;
            int blendVal = r.ReadInt32();
            int weightChan = r.ReadInt32();
            Vector3 axisU = ReadVec3(r);
            Vector3 axisV = ReadVec3(r);
            float offsetU = r.ReadSingle();
            float offsetV = r.ReadSingle();
            extraLayers[i] = new VmapFaceLayer
            {
                Material = layerMat,
                Blend = (VmapBlend)blendVal,
                WeightChannel = weightChan,
                Projection = new VmapTexProjection(axisU, axisV, offsetU, offsetV),
            };
        }

        int vCount = r.ReadInt32();
        long minVertexBytes = (long)vCount * (12L + 12L + 8L);
        if (vCount < 0 || vCount > MaxVertexCount || minVertexBytes > stream.Length - stream.Position)
            return false;

        var result = new VmapSurface
        {
            Material = material,
            ExtraLayers = extraLayers,
            BlendAtlasPage = blendAtlasPage,
            StackKey = stackKey,
            SurfaceFlags = surfaceFlags,
        };

        result.Positions.Capacity = vCount;
        for (int i = 0; i < vCount; i++)
            result.Positions.Add(ReadVec3(r));

        result.Normals.Capacity = vCount;
        for (int i = 0; i < vCount; i++)
            result.Normals.Add(ReadVec3(r));

        result.Uvs.Capacity = vCount;
        for (int i = 0; i < vCount; i++)
            result.Uvs.Add(ReadVec2(r));

        int bCount = r.ReadInt32();
        if (bCount != 0 && bCount != vCount)
            return false;
        if ((long)bCount * 8L > stream.Length - stream.Position)
            return false;
        if (bCount > 0)
        {
            result.BlendUvs.Capacity = bCount;
            for (int i = 0; i < bCount; i++)
                result.BlendUvs.Add(ReadVec2(r));
        }

        int idxCount = r.ReadInt32();
        if (idxCount < 0 || idxCount > MaxIndexCount || (long)idxCount * 4L > stream.Length - stream.Position)
            return false;

        result.Indices.Capacity = idxCount;
        for (int i = 0; i < idxCount; i++)
        {
            int idx = r.ReadInt32();
            if ((uint)idx >= (uint)vCount)
                return false;
            result.Indices.Add(idx);
        }

        int runs = r.ReadInt32();
        if (runs < 0 || runs > vCount || runs * 12L > stream.Length - stream.Position)
            return false;
        result.Sources.Capacity = runs;
        for (int i = 0; i < runs; i++)
            result.Sources.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));

        surface = result;
        return true;
    }

    private static void WriteBrushSummary(BinaryWriter w, VmapCachedBrushSummary b)
    {
        w.Write(b.BrushId);
        w.Write(b.SubmodelIndex);
        w.Write(b.ContentFlags);
        WriteVec3(w, b.Mins);
        WriteVec3(w, b.Maxs);
        w.Write(b.Planes.Count);
        for (int i = 0; i < b.Planes.Count; i++)
        {
            WriteVec3(w, b.Planes[i].Normal);
            w.Write(b.Planes[i].Dist);
        }
    }

    private static bool TryReadBrushSummary(BinaryReader r, out VmapCachedBrushSummary? summary)
    {
        summary = null;
        Stream stream = r.BaseStream;

        int brushId = r.ReadInt32();
        int submodelIndex = r.ReadInt32();
        int contentFlags = r.ReadInt32();
        Vector3 mins = ReadVec3(r);
        Vector3 maxs = ReadVec3(r);

        int planeCount = r.ReadInt32();
        if (planeCount < 0 || planeCount > MaxPlanesPerBrush || (long)planeCount * 16L > stream.Length - stream.Position)
            return false;

        var planes = new VmapPlane[planeCount];
        for (int i = 0; i < planeCount; i++)
        {
            Vector3 normal = ReadVec3(r);
            float dist = r.ReadSingle();
            planes[i] = new VmapPlane(normal, dist);
        }

        summary = new VmapCachedBrushSummary
        {
            BrushId = brushId,
            SubmodelIndex = submodelIndex,
            ContentFlags = contentFlags,
            Mins = mins,
            Maxs = maxs,
            Planes = planes,
        };
        return true;
    }

    private static void WriteString(BinaryWriter w, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            w.Write(0);
            return;
        }
        byte[] utf8 = Utf8NoBom.GetBytes(value);
        w.Write(utf8.Length);
        w.Write(utf8);
    }

    private static bool TryReadString(BinaryReader r, out string value)
    {
        value = string.Empty;
        int len = r.ReadInt32();
        if (len < 0 || len > MaxStringBytes || len > r.BaseStream.Length - r.BaseStream.Position)
            return false;
        if (len == 0)
            return true;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len)
            return false;
        value = Utf8NoBom.GetString(bytes);
        return true;
    }

    private static void WriteVec3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.X);
        w.Write(v.Y);
        w.Write(v.Z);
    }

    private static Vector3 ReadVec3(BinaryReader r)
        => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    private static void WriteVec2(BinaryWriter w, Vector2 v)
    {
        w.Write(v.X);
        w.Write(v.Y);
    }

    private static Vector2 ReadVec2(BinaryReader r)
        => new(r.ReadSingle(), r.ReadSingle());

    private static void WriteCanonicalFloat(Span<byte> dst, float v)
    {
        if (v == 0f)
            v = 0f;
        BinaryPrimitives.WriteInt32LittleEndian(dst, BitConverter.SingleToInt32Bits(v));
    }

    private static void AppendSortedIntSet(BufferedHash hasher, IReadOnlySet<int>? set)
    {
        Span<byte> intBuf = stackalloc byte[4];
        if (set is null || set.Count == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(intBuf, 0);
            hasher.AppendData(intBuf);
            return;
        }

        var sorted = new int[set.Count];
        int k = 0;
        foreach (int v in set)
            sorted[k++] = v;
        Array.Sort(sorted);

        BinaryPrimitives.WriteInt32LittleEndian(intBuf, sorted.Length);
        hasher.AppendData(intBuf);
        foreach (int v in sorted)
        {
            BinaryPrimitives.WriteInt32LittleEndian(intBuf, v);
            hasher.AppendData(intBuf);
        }
    }

    private static byte[] AppendChecksum(MemoryStream payloadStream)
    {
        int payloadLen = checked((int)payloadStream.Length);
        var finalBytes = new byte[payloadLen + Sha256Bytes];
        byte[] raw = payloadStream.GetBuffer();
        Buffer.BlockCopy(raw, 0, finalBytes, 0, payloadLen);

        Span<byte> digest = finalBytes.AsSpan(payloadLen, Sha256Bytes);
        SHA256.HashData(finalBytes.AsSpan(0, payloadLen), digest);
        return finalBytes;
    }

    private static bool VerifyChecksumEnvelope(ReadOnlySpan<byte> bytes, byte[] magic, out int payloadLength)
    {
        payloadLength = 0;
        if (bytes.Length < magic.Length + sizeof(int) + Sha256Bytes)
            return false;
        if (!bytes[..magic.Length].SequenceEqual(magic))
            return false;

        payloadLength = bytes.Length - Sha256Bytes;
        Span<byte> expected = stackalloc byte[Sha256Bytes];
        SHA256.HashData(bytes[..payloadLength], expected);
        return expected.SequenceEqual(bytes.Slice(payloadLength, Sha256Bytes));
    }

    private static void WriteFileAtomic(string cacheDir, string fileName, byte[] bytes)
    {
        Directory.CreateDirectory(cacheDir);
        string targetPath = Path.Combine(cacheDir, fileName);
        string tempPath = Path.Combine(cacheDir, $"{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private static string ShortHash(string hash)
        => string.IsNullOrEmpty(hash) ? "<none>" : (hash.Length <= 12 ? hash : hash[..12]);
}
