using System.Security.Cryptography;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>
/// A compatibility bake keeps the compiler's complete render model. A brush chart
/// cannot represent all its seams, UVs, tessellation, light styles or vertex lighting.
/// Only the offline authoring tool writes new compiler bytes. No map can execute a tool.
/// </summary>
public sealed class CompiledLight
{
    public const string SourceKey = "_vx_light_source";
    public const string ModelBlob = "q3map2.bsp";
    public const string PagesBlob = "q3map2.deluxe-rgb";
    public const int Version = 1;
    private const int MaxBytes = 256 * 1024 * 1024; // VmapBuildCache limit per blob
    public byte[] ModelBytes { get; }
    public byte[]? PageBytes { get; }
    public string Fingerprint { get; }
    public BspData World { get; }

    private static string Digest(byte[] model, byte[]? pages)
        => Convert.ToHexString(SHA256.HashData(model)) +
            (pages == null ? "" : "+" + Convert.ToHexString(SHA256.HashData(pages)));

    public CompiledLight(byte[] model, byte[]? pages = null) : this(model, pages, null) { }

    private CompiledLight(byte[] model, byte[]? pages, string? expected)
    {
        if (model.Length > MaxBytes || pages is { Length: > MaxBytes })
            throw new InvalidDataException("Compiler payload exceeds the cache size limit.");
        ModelBytes = model;
        PageBytes = pages;
        Fingerprint = Digest(model, pages);
        if (expected != null && expected != Fingerprint)
            throw new InvalidDataException("The q3map2 lighting payload does not match this map.");
        World = BspReader.Read(model, null, pages);
        if (World.Models.Length == 0 || World.Faces.Length == 0)
            throw new InvalidDataException("The compiled map has no render model.");
        int internalBytes = World.RawLumps[(int)BspLump.Lightmaps].Length;
        if (internalBytes != 0 && (pages != null || internalBytes !=
            (World.Lightmaps.Length + World.Deluxemaps.Length) * BspData.LightmapSize * BspData.LightmapSize * 3))
            throw new InvalidDataException("The compiler's internal lightmap section is incomplete.");
        if (World.RawLumps[(int)BspLump.LightGrid].Length != 0 && World.LightGrid == null)
            throw new InvalidDataException("The compiled light grid does not match the map bounds and spacing.");
        foreach (var face in World.Faces)
        {
            if (face.LightmapIndex < 0) continue;
            int page = World.RealLightmapIndex(face.LightmapIndex);
            if ((World.IsDeluxemapped && ((face.LightmapIndex & 1) != 0 || page >= World.Deluxemaps.Length))
                || page >= World.Lightmaps.Length)
                throw new InvalidDataException("Incomplete lightmaps. External paired pages require --deluxe-rgb.");
        }
    }

    public void Store(VmapBakedCache cache)
    {
        // Never allow a legacy projection to be mistaken for the compiler result.
        cache.Blobs.Remove(VmapBakedCache.LightmapsBlob);
        cache.BlobVersions.Remove(VmapBakedCache.LightmapsBlob);
        cache.SetBlob(ModelBlob, ModelBytes, Version);
        if (PageBytes != null) cache.SetBlob(PagesBlob, PageBytes, Version);
        else
        {
            cache.Blobs.Remove(PagesBlob);
            cache.BlobVersions.Remove(PagesBlob);
        }
    }

    /// <summary>The caller supplies the canonical document hash from before collision
    /// preparation adds transient model keys. Only an unchanged snapshot may reuse it.</summary>
    public static CompiledLight Load(VmapDocument doc, VmapBakedCache? cache, string hash)
    {
        if (MapLighting.Read(doc).Path != LightingPath.Q3Map2 || cache == null ||
            cache.DocumentHash != hash || cache.GetBlobVersion(ModelBlob) != Version ||
            !cache.TryGetBlob(ModelBlob, out var model))
            throw new InvalidDataException("Missing or stale q3map2 bake. Rebuild with vx light and include baked.vcache.");
        cache.TryGetBlob(PagesBlob, out var pages);
        if ((pages != null && cache.GetBlobVersion(PagesBlob) != Version) ||
            doc.Worldspawn()?.Fields.GetValueOrDefault(SourceKey) is not { } expected)
            throw new InvalidDataException("The q3map2 lighting payload does not match this map.");
        return new CompiledLight(model, pages, expected);
    }
}
