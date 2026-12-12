using System.Numerics;
using System.Text.Json;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace Vx.Commands;

internal static class Light
{
    public static int Run(string[] args)
    {
        if (args.Length < 3 || args.Contains("--help"))
        {
            Console.WriteLine("vx light input.map|.bsp|.vmap out.vmap \"q3map2 [spacing]\" [--compiled file.bsp [--deluxe-rgb pages.rgb]]");
            Console.WriteLine("vx light input.map|.bsp|.vmap out.vmap \"enhanced [spacing [rays [lights [shadows]]]]\"");
            return args.Contains("--help") ? 0 : 2;
        }
        if (!MapLighting.TryParse(args[2], out var settings) || settings.Path == LightingPath.Legacy ||
            args.Length != 3 && !(args.Length is 5 or 7 && args[3] == "--compiled" &&
                settings.Path == LightingPath.Q3Map2 && (args.Length == 5 || args[5] == "--deluxe-rgb")))
            throw new ArgumentException(MapLighting.Usage);
        string output = args[1];
        if (!output.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFullPath(output) == Path.GetFullPath(args[0]))
            throw new ArgumentException("Choose a separate .vmap output.");
        var doc = DecorHeadlessRunner.LoadDocument(args[0], out _);
        var world = doc.Worldspawn() ?? throw new InvalidDataException("Missing worldspawn.");
        world.Fields[MapLighting.Key] = args[2];
        CompiledLight? compiled = null;
        if (args.Length >= 5)
        {
            byte[] bytes = File.ReadAllBytes(args[4]);
            byte[]? pages = args.Length == 7 ? File.ReadAllBytes(args[6]) : null;
            compiled = new(BspReader.Read(bytes), pages);
            world.Fields["_vx_light_source"] = VmapPackage.HashBytes(bytes) +
                (pages == null ? "" : "+" + VmapPackage.HashBytes(pages));
        }
        else world.Fields.Remove("_vx_light_source");
        // Bake the exact representation the player will load.
        doc = VmapText.Read(VmapText.Write(doc));
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        string dir = VmapBuildCache.CacheDirFor(output);
        VmapBuildCache.TryLoadBaked(dir, hash, out var existing, out _);
        var cache = existing ?? new VmapBakedCache { DocumentHash = hash };
        var bake = new MapBake(doc, compiled);
        var atlas = bake.Bake(doc);
        if (atlas.IsEmpty) throw new InvalidDataException("No drawable brush charts.");
        cache.SetBlob(VmapBakedCache.LightmapsBlob, atlas.Serialize(),
            compiled == null ? MapBake.BlobVersion : MapBake.CompiledBlobVersion);
        VmapPackage.Write(doc, output);
        VmapBuildCache.SaveBaked(dir, hash, cache);
        if (!VmapBuildCache.TryLoadBaked(dir, VmapBuildCache.ComputeDocumentHash(VmapPackage.Read(output)),
            out var check, out var reason) || MapBake.Cached(check, hash, settings) is not { } reloaded)
            throw new InvalidDataException($"Saved lightmap failed validation. {reason}");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            output, hash, settings, charts = atlas.Charts.Count, pages = atlas.PageCount,
            luxels = atlas.Charts.Values.Sum(c => c.Width * c.Height), compiledLuxels = bake.Matched,
            comparison = compiled == null ? null : Compare(doc, reloaded, compiled),
        }));
        return 0;
    }

    // Compare both independent native lighting and the stored, reprojected result
    // to the compiled lightmap at exactly the same world positions.
    private static object Compare(VmapDocument doc, VmapLightmapAtlas atlas, CompiledLight reference)
    {
        var native = new MapBake(doc);
        long samples = 0, nativeSum = 0, storedSum = 0;
        int nativeMax = 0, storedMax = 0;
        static int Code(float value) => (int)MathF.Round(255 * MapEmitter.Srgb(value));
        foreach (var (key, chart) in atlas.Charts)
        {
            var slot = atlas.Slots[key];
            var bytes = atlas.LightmapPages[slot.Page];
            for (int j = 0; j < chart.Height; j++)
            for (int i = 0; i < chart.Width; i++)
            {
                var p = chart.LuxelWorldPosition(i, j);
                if (!reference.Sample(p, chart.Normal, out var rgb, out _)) continue;
                var independent = native.Sample(p, chart.Normal).Light;
                int k = 4 * ((slot.Y + j) * atlas.PageSize + slot.X + i);
                for (int c = 0; c < 3; c++)
                {
                    float stored = bytes[k + c] / 255f;
                    int a = Math.Abs(Code(independent[c]) - Code(rgb[c]));
                    int b = Math.Abs(Code(stored * stored * atlas.EncodeRange) - Code(rgb[c]));
                    nativeSum += a;
                    storedSum += b;
                    nativeMax = Math.Max(nativeMax, a);
                    storedMax = Math.Max(storedMax, b);
                    samples++;
                }
            }
        }
        return new { samples, nativeMAE = (double)nativeSum / samples, nativeMax,
            storedMAE = (double)storedSum / samples, storedMax };
    }
}
