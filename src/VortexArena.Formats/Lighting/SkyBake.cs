using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Decides whether a map's lightmaps take the sun and the open sky from its procedural sky.</summary>
public static class SkyBake
{
    /// <summary>The light of the map's sky, or null. The external q3map2 compiler does not know these skies.</summary>
    public static SkyLighting? Of(VmapDocument? doc)
        => SkyLighting.Of(doc?.Worldspawn()?.Fields) is { } sky && MapLighting.Read(doc).Path != LightingPath.Q3Map2
            ? sky : null;

    /// <summary>Equal for documents whose skies light them the same way. Empty when the sky does not.</summary>
    public static string Signature(VmapDocument? doc) => Of(doc)?.Signature ?? "";
}
