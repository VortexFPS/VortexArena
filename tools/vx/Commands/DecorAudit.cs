using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VortexArena.Decor;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;

namespace Vx.Commands;

internal static class DecorAudit
{
    public static int Run(string[] args, bool json)
    {
        bool pairs = args[0] == "--profile-pairs";
        if (pairs && (args.Length != 3 || string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2])
            || Directory.Exists(args[1]) || File.Exists(args[1])))
        {
            Console.Error.WriteLine("Usage: vx decorate --profile-pairs <new-directory> <map1,map2,...>");
            return 2;
        }
        string? pairRoot = pairs ? Path.GetFullPath(args[1]) : null;
        var requested = pairs ? args[2].Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal) : null;
        if (pairs) args = [args[0]];
        bool solve = pairs || args.Contains("--solve");
        args = args.Where(a => a != "--solve").ToArray();
        if (args.Length > 2 || (args.Length == 2 && args[1].StartsWith('-')))
        {
            Console.Error.WriteLine("Usage: vx decorate --audit-maps [report-directory] [--solve] [--json]");
            return 2;
        }

        var settings = new JsonSerializerOptions { IncludeFields = true, Converters = { new JsonStringEnumConverter() } };
        string data = Path.Combine(Env.RepoRoot, "data");
        var catalog = solve ? DecorThemeCatalog.LoadFromDirectories([Path.Combine(data, "decor", "themes")]) : null;
        var themes = catalog == null ? Array.Empty<DecorThemePack>() : DecorReviewSettings.Cycle(catalog);
        int ordinal = -1;
        if (solve && themes.Length == 0)
        {
            Console.Error.WriteLine("No usable themes in data/decor/themes");
            return 1;
        }
        string? output = args.Length == 2 ? Directory.CreateDirectory(args[1]).FullName : null;
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "maps.lock.json")));
        var results = new List<object>();
        var errors = new List<string>();
        foreach (var pack in manifest.RootElement.GetProperty("packs").EnumerateObject())
        {
            try
            {
                using var file = File.OpenRead(Path.Combine(data, "maps", pack.Name + ".pk3"));
                if (!Convert.ToHexString(SHA256.HashData(file)).Equals(pack.Value.GetProperty("sha256").GetString(),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("pack checksum mismatch");
                file.Position = 0;
                using var archive = new ZipArchive(file);
                var maps = archive.Entries.Where(e => e.FullName.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (maps.Length == 0 && pack.Name != "shared") throw new InvalidDataException("missing BSP");
                foreach (var entry in maps)
                {
                    string name = Path.GetFileNameWithoutExtension(entry.Name);
                    ordinal++;
                    if (requested != null && !requested.Remove(name)) continue;
                    using var stream = entry.Open();
                    byte[] bytes = new byte[entry.Length];
                    stream.ReadExactly(bytes);
                    var bsp = BspReader.Read(bytes);
                    var inventory = DecorMapInventory.Read(bsp);
                    var doc = BspToVmap.Import(bsp, name);
                    if (pairRoot != null)
                    {
                        string path = Path.Combine(pairRoot, "original", name + ".vmap");
                        VmapPackage.Write(doc, path);
                        doc = VmapPackage.Read(path);
                        if (DecorRuntimePolicy.ShouldRenderDecoration(doc))
                            throw new InvalidDataException("control has a decoration recipe");
                    }
                    var map = MapInterpreter.Interpret(doc);
                    var issues = new List<string>();
                    if (inventory.Sides.Any(s => s.Brush < 0 || (uint)s.Plane >= bsp.Planes.Length)) issues.Add("unowned side or invalid plane");
                    if (inventory.Entities.Any(e => string.IsNullOrEmpty(e.Class))) issues.Add("missing entity class");
                    if (inventory.Faces.Any(f => f.Model < 0 || f.Role == "Unknown")) issues.Add("unclassified face");
                    if (inventory.Brushes.Any(b => b.Model < 0)) issues.Add("unowned brush");
                    if (doc.Brushes.Count != bsp.Brushes.Length) issues.Add("unimported brush");
                    if (doc.Patches.Count != bsp.Faces.Count(f => f.Type == BspFaceType.Patch)) issues.Add("unimported patch");
                    if (map.Rooms.Count == 0 || map.Surfaces.Count == 0) issues.Add("no playable geometry");
                    object? solution = null;
                    if (solve)
                    {
                        var theme = themes[ordinal % themes.Length];
                        DecorReviewSettings.Configure(doc, theme);
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        var fields = new DecorFieldSampler(doc, map);
                        var solved = pairRoot == null ? DecorSolver.Solve(doc, map, theme, fields: fields)
                            : WriteAndCheckPair(pairRoot, name, doc, catalog!);
                        timer.Stop();
                        if (!solved.Fairness.Passed) issues.Add(solved.Fairness.SummaryBadge);
                        foreach (var piece in solved.Pieces)
                        {
                            if (piece.Mesh.ValidateGeometry(out string? error)) continue;
                            issues.Add($"invalid mesh {piece.PieceId} ({piece.ProfileOrModuleId}): {error}");
                            break;
                        }
                        var rounds = solved.Pieces.Where(p => p.PieceId.Contains(":patch:", StringComparison.Ordinal))
                            .GroupBy(p => p.PieceId[..p.PieceId.LastIndexOf(':')]).ToArray();
                        // How the mouldings finish. "Dead", "Corner" and "Step" are the ones that stop on an open wall.
                        var ends = DecorTrimAudit.Measure(solved, fields);
                        int twice = solved.Pieces.Where(p => p.Mesh.Vertices.Count > 0).GroupBy(p => (p.ProfileOrModuleId, Whole(p.BoundsMin), Whole(p.BoundsMax),
                            Whole(p.AnchorNormal * 8))).Count(g => g.Count() > 1);
                        if (twice > 0) issues.Add($"{twice} pieces built twice");
                        int batches = 0, skins = 0;
                        foreach (var batch in DecorSkinBatcher.Build(doc, solved.Surfaces))
                        {
                            batches++;
                            skins += batch.Runs.Length;
                            if (batch.Skin.VerticesQuake.Any(v => !float.IsFinite(v.LengthSquared())))
                                issues.Add("non-finite skin vertex");
                        }
                        if (skins != solved.Surfaces.Count(s => !s.PreservedCustomTexture)) issues.Add("unbuilt skins");
                        solution = new
                        {
                            theme = theme.Id, solveMs = timer.ElapsedMilliseconds,
                            views = DecorReviewViews.Select(fields).Select(v => new { kind = v.Kind, source = v.Source,
                                eye = new[] { v.Eye.X, v.Eye.Y, v.Eye.Z }, target = new[] { v.Target.X, v.Target.Y, v.Target.Z } }).ToArray(),
                            pieces = solved.Pieces.Count,
                            wallFields = solved.Pieces.Count(p => p.TargetClass == DecorTargetClass.Panel &&
                                !p.AnchorKey.Contains(":return:", StringComparison.Ordinal)),
                            rounds = rounds.Length, curveSegments = rounds.Sum(r => r.Count()),
                            sharedFloorPatches = solved.Surfaces.Count(s => s.BrushId == 0 && s.SurfaceRole == SurfaceRole.Floor &&
                                s.MaskProjection.IsValid),
                            arcades = solved.Pieces.Count(p => p.AnchorKey.Contains(":arcade:", StringComparison.Ordinal)),
                            cornerReturns = solved.Pieces.Count(p => p.AnchorKey.Contains(":return:", StringComparison.Ordinal)),
                            trimEnds = Counts(ends.Select(e => e.Kind.ToString())),
                            openTrimEnds = ends.Where(e => e.Kind is DecorTrimEnd.Dead or DecorTrimEnd.Corner or DecorTrimEnd.Step)
                                .Select(e => new { piece = e.PieceId, kind = e.Kind.ToString(), at = new[] { e.Position.X, e.Position.Y, e.Position.Z } }).ToArray(),
                            materials = Counts(solved.Surfaces.Select(s => s.Finish.Material.ToString())),
                            profiles = Counts(solved.Pieces.Select(p => p.ProfileOrModuleId)),
                            triangles = solved.Pieces.Sum(p => p.Mesh.TriangleCount), skins, batches,
                            lights = solved.Lights.Count, fairness = solved.Fairness.SummaryBadge,
                        };
                        Console.Error.WriteLine($"{name} {theme.Id} {skins} skins in {batches} batches, {solved.Pieces.Count} pieces, {solved.Fairness.SummaryBadge}");
                    }
                    foreach (string issue in issues) errors.Add($"{name}: {issue}");

                    if (output != null)
                    {
                        using var report = File.Create(Path.Combine(output, name + ".json"));
                        JsonSerializer.Serialize(report, new { name, inventory, bsp.Models, map.Rooms, map.Portals,
                            map.Features, map.Entities, map.Surfaces, solution, issues }, settings);
                    }
                    var row = new
                    {
                        name, faces = bsp.Faces.Length, brushes = bsp.Brushes.Length, sides = bsp.BrushSides.Length,
                        models = bsp.Models.Length, entities = inventory.Entities.Length,
                        components = inventory.Faces.Select(f => f.Component).Distinct().Count(),
                        geometry = Counts(inventory.Faces.Select(f => f.Geometry.ToString())),
                        roles = Counts(inventory.Faces.Select(f => f.Role)),
                        volumes = Counts(inventory.Brushes.Select(b => b.Role)),
                        classes = Counts(inventory.Entities.Select(e => e.Class)),
                        entityRoles = Counts(inventory.Entities.Select(e => e.Role)),
                        cell = map.Voxels.CellSize, rooms = map.Rooms.Count, runs = map.Surfaces.Count,
                        features = Counts(map.Features.Select(f => f.Kind.ToString())), solution, issues,
                    };
                    results.Add(row);
                    if (!json)
                        Console.WriteLine($"{name,-18} {row.faces,6} faces {row.brushes,6} brushes {row.entities,5} entities {row.rooms,4} rooms {row.runs,6} runs {row.cell,4}u {string.Join(", ", issues)}");
                }
            }
            catch (Exception e)
            {
                errors.Add($"{pack.Name}: {e.Message}");
            }
        }
        if (requested != null)
            foreach (string name in requested) errors.Add($"Unknown map requested: {name}");
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new { schema = 1, maps = results, errors }));
        else
        {
            foreach (string error in errors) Console.Error.WriteLine(error);
            Console.WriteLine($"{results.Count} maps, {errors.Count} issues");
        }
        return errors.Count == 0 && results.Count > 0 ? 0 : 1;
    }

    // Both arms load the same editable map by explicit path. Read it back before solving so
    // the cache key and the runtime use the on-disk representation, including float precision.
    private static DecorSolution WriteAndCheckPair(string root, string name, VmapDocument doc, DecorThemeCatalog catalog)
    {
        string path = Path.Combine(root, "themed", name + ".vmap");
        VmapPackage.Write(doc, path);
        var persisted = VmapPackage.Read(path);
        string cache = VmapBuildCache.CacheDirFor(path);
        var solved = DecorRuntimePolicy.ResolveForRuntime(persisted, catalog, out var first, cacheDir: cache, mapKey: name);
        if (solved == null || !first.CachePopulated || solved.Pieces.Count == 0)
            throw new InvalidDataException($"Failed to bake the decorated arm. {first.Warning}");
        var read = DecorRuntimePolicy.ResolveForRuntime(VmapPackage.Read(path), catalog, out var second,
            cacheDir: cache, mapKey: name, populateCache: false);
        if (read == null || !second.CacheHit || read.SolutionFingerprint != solved.SolutionFingerprint)
            throw new InvalidDataException("The second runtime load did not reproduce the generated cache.");
        return read;
    }

    private static (int, int, int) Whole(System.Numerics.Vector3 v) => ((int)MathF.Round(v.X), (int)MathF.Round(v.Y), (int)MathF.Round(v.Z));

    private static Dictionary<string, int> Counts(IEnumerable<string> labels) =>
        labels.GroupBy(s => s).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
}
