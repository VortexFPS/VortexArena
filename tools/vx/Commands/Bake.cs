using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VortexArena.Formats.Vmap;

namespace Vx.Commands;

/// <summary>
/// <c>./vx bake &lt;map.vmap&gt; [options]</c> — headless P6/P4 cache baker for <c>.vmap</c> packages.
///
/// Builds Tier 1 <c>derived.vcache</c> (cached render surfaces + collision brush summaries) and Tier 2
/// <c>baked.vcache</c> with P4 conservative Godot occluder geometry (<c>"occluders"</c> blob), preserving
/// any existing sibling blobs (<c>"lightmaps"</c>, <c>"decor"</c>) for the same document SHA-256 hash.
/// </summary>
internal static class Bake
{
    private const int JsonSchemaVersion = 1;

    internal static int Run(string[] args, bool json)
    {
        if (args.Length == 0 || args.Any(static a => a is "--help" or "-h" or "help"))
        {
            PrintUsage();
            return 0;
        }

        if (!TryParseArgs(args, out BakeCliOptions opts, out string? parseError))
        {
            if (json)
                EmitJsonError(parseError ?? "Invalid arguments.", 2);
            else
            {
                Console.Error.WriteLine($"vx bake: {parseError}");
                Console.Error.WriteLine("Run `./vx bake --help` for usage.");
            }
            return 2;
        }

        string inputPath = Path.GetFullPath(opts.InputPath!);
        if (!File.Exists(inputPath))
        {
            string msg = $"Input .vmap file not found: '{opts.InputPath}'.";
            if (json) EmitJsonError(msg, 1);
            else Console.Error.WriteLine($"vx bake: {msg}");
            return 1;
        }

        var sw = Stopwatch.StartNew();
        VmapDocument doc;
        try
        {
            doc = VmapPackage.Read(inputPath);
        }
        catch (Exception ex)
        {
            string msg = $"Failed to read '{inputPath}': {ex.Message}";
            if (json) EmitJsonError(msg, 1);
            else Console.Error.WriteLine($"vx bake: {msg}");
            return 1;
        }

        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        string cacheDir = !string.IsNullOrWhiteSpace(opts.OutCacheDir)
            ? Path.GetFullPath(opts.OutCacheDir!)
            : VmapBuildCache.CacheDirFor(inputPath);

        string? derivedPath = null;
        int derivedSurfaceCount = 0;
        if (opts.WriteDerived)
        {
            var surfaceOptions = new VmapSurfaceOptions { CullOccludedFaces = true };
            IReadOnlyList<VmapSurface> surfaces = VmapGeometryBuilder.BuildSurfaces(doc, surfaceOptions);
            IReadOnlyList<VmapCachedBrushSummary> summaries = VmapBuildCache.BuildBrushSummaries(doc);
            string optionsKey = VmapBuildCache.ComputeOptionsKey(surfaceOptions);
            VmapBuildCache.SaveDerived(cacheDir, docHash, optionsKey, surfaces, summaries);
            derivedPath = VmapBuildCache.DerivedPath(cacheDir);
            derivedSurfaceCount = surfaces.Count;
        }

        string? bakedPath = null;
        VmapOccluderBakeResult occ = VmapOccluderBakeResult.Empty;
        int occluderBlobBytes = 0;
        int totalBakedBlobs = 0;
        if (opts.WriteOccluders)
        {
            var bakeOptions = new VmapOccluderBakeOptions
            {
                IncludePatches = opts.IncludePatches,
                IncludeBlocks = opts.IncludeBlocks,
                IncludeDetailBrushes = opts.IncludeDetailBrushes,
                MinTriangleArea = opts.MinTriangleArea,
            };
            occ = VmapOccluderBaker.Bake(doc, bakeOptions);
            if (!occ.IsEmpty)
            {
                byte[] blob = occ.EncodeBlob();
                occluderBlobBytes = blob.Length;
                VmapBakedCache saved = VmapBuildCache.SaveOrUpdateBakedBlob(
                    cacheDir,
                    docHash,
                    VmapBakedCache.OccludersBlob,
                    blob,
                    VmapBuildCache.OccluderBlobVersion);
                totalBakedBlobs = saved.Blobs.Count;
                bakedPath = VmapBuildCache.BakedPath(cacheDir);
            }
            else
            {
                VmapBuildCache.RemoveBakedBlob(cacheDir, docHash, VmapBakedCache.OccludersBlob);
            }
        }

        sw.Stop();
        string mapName = !string.IsNullOrWhiteSpace(doc.Manifest?.Name)
            ? doc.Manifest.Name
            : Path.GetFileNameWithoutExtension(inputPath);

        if (json)
        {
            var payload = new
            {
                schema = JsonSchemaVersion,
                command = "bake",
                ok = true,
                map = mapName,
                input_path = inputPath,
                cache_dir = cacheDir,
                document_hash = docHash,
                derived_written = derivedPath is not null,
                derived_path = derivedPath,
                derived_surfaces = derivedSurfaceCount,
                occluders_written = bakedPath is not null,
                baked_path = bakedPath,
                baked_blobs = totalBakedBlobs,
                occluders = new
                {
                    vertices = occ.VertexCount,
                    triangles = occ.TriangleCount,
                    blob_bytes = occluderBlobBytes,
                    source_brushes = occ.SourceBrushCount,
                    source_patches = occ.SourcePatchCount,
                    source_block_chunks = occ.SourceBlockChunkCount,
                    skipped_brushes = occ.SkippedBrushCount,
                    skipped_surfaces = occ.SkippedSurfaceCount,
                    welded_vertices = occ.WeldedVertexCount,
                    dropped_slivers = occ.DroppedSliverCount,
                },
                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            Console.WriteLine($"Baked '{mapName}' ({inputPath})");
            Console.WriteLine($"  {"Document SHA-256",-20} {docHash}");
            Console.WriteLine($"  {"Cache Directory",-20} {cacheDir}");
            if (derivedPath is not null)
                Console.WriteLine($"  {"Derived Cache",-20} {derivedSurfaceCount} surfaces -> {derivedPath}");
            if (opts.WriteOccluders)
            {
                if (bakedPath is not null)
                {
                    Console.WriteLine(
                        $"  {"Baked Occluders",-20} {occ.VertexCount} verts, {occ.TriangleCount} tris ({occluderBlobBytes:N0} B; " +
                        $"{occ.SourceBrushCount} brushes, {occ.SourcePatchCount} patches, {occ.SourceBlockChunkCount} block chunks; " +
                        $"welded {occ.WeldedVertexCount}, dropped {occ.DroppedSliverCount} slivers)");
                    Console.WriteLine($"  {"Baked Cache",-20} {totalBakedBlobs} blob(s) -> {bakedPath}");
                }
                else
                {
                    Console.WriteLine($"  {"Baked Occluders",-20} (none — 0 qualifying opaque worldspawn triangles)");
                }
            }
            Console.WriteLine($"  {"Elapsed",-20} {sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)} ms");
        }

        return 0;
    }

    private sealed class BakeCliOptions
    {
        public string? InputPath { get; set; }
        public string? OutCacheDir { get; set; }
        public bool WriteDerived { get; set; } = true;
        public bool WriteOccluders { get; set; } = true;
        public bool IncludePatches { get; set; } = true;
        public bool IncludeBlocks { get; set; } = true;
        public bool IncludeDetailBrushes { get; set; } = true;
        public float MinTriangleArea { get; set; } = VmapOccluderBakeOptions.DefaultMinTriangleArea;
    }

    private static bool TryParseArgs(string[] args, out BakeCliOptions opts, out string? error)
    {
        opts = new BakeCliOptions();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (!raw.StartsWith('-'))
            {
                if (opts.InputPath is null)
                {
                    opts.InputPath = raw;
                    continue;
                }
                error = $"Unexpected positional argument '{raw}'.";
                return false;
            }

            string flag = raw;
            string? inlineVal = null;
            int eq = raw.IndexOf('=');
            if (eq > 0)
            {
                flag = raw[..eq];
                inlineVal = raw[(eq + 1)..];
            }

            switch (flag)
            {
                case "--out-cache":
                case "-o":
                    if (inlineVal is not null)
                    {
                        if (string.IsNullOrWhiteSpace(inlineVal))
                        {
                            error = $"Option '{flag}' requires a non-empty directory path.";
                            return false;
                        }
                        opts.OutCacheDir = inlineVal;
                    }
                    else if (i + 1 < args.Length)
                    {
                        opts.OutCacheDir = args[++i];
                    }
                    else
                    {
                        error = $"Option '{flag}' requires a directory path.";
                        return false;
                    }
                    break;

                case "--no-derived":
                    opts.WriteDerived = false;
                    break;

                case "--no-occluders":
                    opts.WriteOccluders = false;
                    break;

                case "--no-patches":
                    opts.IncludePatches = false;
                    break;

                case "--no-blocks":
                    opts.IncludeBlocks = false;
                    break;

                case "--no-detail":
                    opts.IncludeDetailBrushes = false;
                    break;

                case "--min-area":
                    string? rawArea = inlineVal ?? (i + 1 < args.Length ? args[++i] : null);
                    if (rawArea is null
                        || !float.TryParse(rawArea, NumberStyles.Float, CultureInfo.InvariantCulture, out float area)
                        || !float.IsFinite(area)
                        || area < 0f)
                    {
                        error = $"Invalid --min-area value '{rawArea ?? ""}' (expected non-negative number).";
                        return false;
                    }
                    opts.MinTriangleArea = area;
                    break;

                default:
                    error = $"Unknown option '{raw}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(opts.InputPath))
        {
            error = "Missing required <map.vmap> path.";
            return false;
        }
        return true;
    }

    private static void EmitJsonError(string message, int exitCode)
    {
        var payload = new
        {
            schema = JsonSchemaVersion,
            command = "bake",
            ok = false,
            exit_code = exitCode,
            error = message,
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            vx bake — bake P6 build cache and P4 Godot occluders for a .vmap package

            Usage:
              ./vx bake <map.vmap> [options]

            Options:
              --out-cache, -o <dir>   Output cache directory (default: <map.vmap>.cache).
              --no-derived            Skip writing Tier 1 derived.vcache.
              --no-occluders          Skip baking Tier 2 P4 "occluders" into baked.vcache.
              --no-patches            Exclude bezier patches from baked occluders.
              --no-blocks             Exclude Phase 3 block-layer cells from baked occluders.
              --no-detail             Exclude detail brushes from baked occluders.
              --min-area <u2>         Minimum occluder triangle area in sq Quake units (default: 16).
              --json                  Emit machine-readable JSON output.
            """);
    }
}
