using System.Numerics;
using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;

namespace VortexArena.Formats.Lighting;

/// <summary>Shared offline, editor and runtime brush lightmaps. Values are normalized
/// linear irradiance, independent of the legacy editor's global exposure settings.</summary>
public sealed class MapBake
{
    public const int BlobVersion = 4;
    private readonly MapLighting _settings;
    private readonly LightTrace _trace;
    private readonly MapEmitter[] _sources;
    private readonly DiffuseGather.Incident _reflect;
    private readonly SkyLamp[] _suns;
    private readonly Vector3 _sky;

    public MapBake(VmapDocument doc)
    {
        _settings = MapLighting.Read(doc);
        if (_settings.Path != LightingPath.Enhanced)
            throw new ArgumentException("The native solver is for Enhanced only. Compatibility requires q3map2 output.");
        _trace = new(LightTrace.World(doc));
        _sources = MapEmitter.Read(doc).OrderByDescending(e => e.LiveOmni).ToArray();
        var sky = SkyBake.Of(doc);
        _suns = new[] { sky?.Sun, sky?.Sun2 }.OfType<SkyLamp>().ToArray();
        // The rays of a floor that see only sky add up to about this share of a q3map_skylight amount.
        _sky = (sky?.Dome ?? default) * (.55f / 255);
        _reflect = (p, n, payload) => Vector3.Clamp(Direct(p, n, out _, false), Vector3.Zero, Vector3.One) * .48f;
    }

    private Vector3 Direct(Vector3 p, Vector3 n, out Vector3 direction, bool splitLive)
    {
        direction = default;
        Vector3 rgb = default;
        for (int i = 0; i < _sources.Length; i++)
        {
            var light = _sources[i].Sample(p, n, _trace, ref direction, splitLive ? _settings.AreaSamples : 1);
            // Reserve part of the direct term for the same shadowed lights in the live rig.
            rgb += splitLive && i < _settings.Shadows && _sources[i].LiveOmni ? light * .72f : light;
        }
        const float far = 16384;
        foreach (var sun in _suns)
        {
            float dot = Vector3.Dot(n, sun.ToLight);
            if (dot <= 0) continue;
            float seen = _trace.DiskVisibility(p, sun.ToLight, far, far * MathF.Tan(sun.Spread * (MathF.PI / 180)),
                splitLive ? _settings.AreaSamples : 1);
            if (seen <= 0) continue;
            direction += sun.ToLight * (sun.Strength / 255 * dot * seen);
            rgb += sun.Photons * (dot * seen / 255);
        }
        return rgb;
    }

    public (Vector3 Light, Vector3 Direction) Sample(Vector3 p, Vector3 normal)
    {
        var origin = p + normal * .4f;
        var direct = Direct(origin, normal, out var direction, true);
        var bounce = DiffuseGather.Sample(_trace, origin, normal, _settings.Rays, _reflect, out float visibility, _sky);
        // Fast quality traces no diffuse rays. One look up tells open ground from indoors.
        if (_settings.Rays == 0 && _sky != default && normal.Z > -.9f &&
            !_trace.Blocked(origin, Vector3.Normalize(normal + Vector3.UnitZ * 1.5f), 16384))
            bounce += _sky * (.5f + .3f * normal.Z);
        direct += bounce + new Vector3(.012f + .045f * visibility);
        var rgb = Vector3.Max(Vector3.Zero, direct);
        float peak = Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z));
        return (rgb / Math.Max(1, peak), direction);
    }

    public VmapLightmapAtlas Bake(VmapDocument doc, CancellationToken cancellation = default, bool onLoad = false)
    {
        var atlas = VmapLightmapAtlas.BuildCharts(doc, new() { CullOccludedFaces = true },
            _settings.Luxel, includeEndSample: true);
        cancellation.ThrowIfCancellationRequested();
        if (atlas.PageCount > 24) throw new InvalidDataException("More than 24 lightmap pages. Increase spacing.");
        // Avoid stalling a match start for a large uncached map. Editors and offline
        // tools may spend more time, but a synchronous load has a bounded work budget.
        if (onLoad && atlas.Charts.Values.Sum(c => (long)c.Width * c.Height) *
            (_settings.AreaSamples + _settings.Rays) * Math.Max(1, _sources.Length) > 16_000_000)
            throw new InvalidDataException("Load-time lighting budget exceeded. Prebake the map with vx light.");
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
            CancellationToken = cancellation,
        };
        atlas.BakeCharts(Sample, true, (count, work) => Parallel.For(0, count, options, work));
        return atlas;
    }

    // The P6 envelope validates the full canonical document including worldspawn,
    // materials, geometry and recipe. Also reject previous lightmap encodings.
    public static VmapLightmapAtlas? Cached(VmapBakedCache? cache, string documentHash, MapLighting settings)
    {
        if (settings.Path != LightingPath.Enhanced || cache == null || cache.DocumentHash != documentHash ||
            !cache.TryGetBlob(VmapBakedCache.LightmapsBlob, out var bytes)) return null;
        int version = cache.GetBlobVersion(VmapBakedCache.LightmapsBlob);
        if (version != BlobVersion)
            return null;
        try
        {
            var atlas = VmapLightmapAtlas.Deserialize(bytes);
            return atlas.HasLightmapPages && atlas.LuxelSize == settings.Luxel && atlas.PageCount <= 24
                ? atlas : null;
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException or ArgumentException)
        {
            return null;
        }
    }
}
