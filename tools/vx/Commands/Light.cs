using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace Vx.Commands;

internal static class Light
{
    public static int Run(string[] args)
    {
        if (args is ["--export-map", var input, var target])
        {
            string full = Path.GetFullPath(target), mapName = Path.GetFileNameWithoutExtension(full);
            var export = Q3MapSource.Export(VmapPackage.Read(input), mapName);
            string beside = Path.Combine(Path.GetDirectoryName(full)!, mapName);
            var files = export.Models.Select(m => (Path: Path.Combine(beside, Path.GetFileName(m.Path)), m.Data))
                .Prepend((Path: full, Data: export.Map)).ToList();
            if (files.Find(f => File.Exists(f.Path)).Path is { } taken) throw new IOException($"{taken} already exists.");
            foreach (var (path, data) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                file.Write(data);
            }
            Warn(export.Warnings);
            if (export.Models.Count > 0)
                Console.WriteLine($"The map's models are in {beside}. Keep that folder beside the .map, in the game's maps folder.");
            return 0;
        }
        if (args is ["--extract", var savedPath, var directory])
        {
            // An independent checker can compare the bytes the game reads to a fresh
            // compiler run, including vertices, faces, visibility, grid and direction data.
            var saved = Reload(savedPath);
            var bake = CompiledLight.Load(saved.Doc, saved.Cache, saved.Hash);
            if (Directory.Exists(directory)) throw new IOException("Choose a new extraction directory.");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "world.bsp"), bake.ModelBytes);
            if (bake.PageBytes != null) File.WriteAllBytes(Path.Combine(directory, "pages.rgb"), bake.PageBytes);
            // Export from the decoded renderer inputs too. A correct archive can
            // still have swapped pages, missing direction data or incorrect UVs.
            var bsp = bake.World;
            using var pages = File.Create(Path.Combine(directory, "decoded.rgb"));
            for (int i = 0; i < bsp.Lightmaps.Length; i++)
            {
                pages.Write(bsp.Lightmaps[i]);
                if (bsp.IsDeluxemapped) pages.Write(bsp.Deluxemaps[i]);
            }
            using var verts = new BinaryWriter(File.Create(Path.Combine(directory, "vertices.bin")));
            foreach (var v in bsp.Vertices)
            {
                verts.Write(v.LightmapCoord.X);
                verts.Write(v.LightmapCoord.Y);
                verts.Write(v.Color.R);
                verts.Write(v.Color.G);
                verts.Write(v.Color.B);
                verts.Write(v.Color.A);
            }
            using var grid = File.Create(Path.Combine(directory, "grid.bin"));
            if (bsp.LightGrid is { } lightGrid) grid.Write(lightGrid.Cells);
            return 0;
        }
        if (args.Length < 3 || args.Contains("--help"))
        {
            Console.WriteLine("vx light input.map|.vmap out.vmap \"q3map2 [spacing]\" --compiler Q3MAP2 [--base GAME_ROOT] [--bounce N]");
            Console.WriteLine("vx light input.bsp out.vmap q3map2 [--deluxe-rgb pages.rgb]");
            Console.WriteLine("vx light --extract out.vmap NEW_DIRECTORY");
            Console.WriteLine("vx light --export-map input.vmap NEW.map");
            Console.WriteLine("vx light input.map|.bsp|.vmap out.vmap \"enhanced [spacing [rays [lights [shadows [quality 0..2]]]]]\"");
            return args.Contains("--help") ? 0 : 2;
        }
        if (!MapLighting.TryParse(args[2], out var settings) || settings.Path == LightingPath.Legacy)
            throw new ArgumentException(MapLighting.Usage);
        string output = args[1];
        if (!output.EndsWith(".vmap", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFullPath(output), Path.GetFullPath(args[0]), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a separate .vmap output.");
        var options = new Dictionary<string, string>();
        for (int i = 3; i < args.Length; i += 2)
            if (i + 1 == args.Length || !options.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException($"Invalid option {args[i]}");
        var doc = DecorHeadlessRunner.LoadDocument(args[0], out var kind,
            preserveCompilerSource: settings.Path == LightingPath.Q3Map2,
            dataRoot: options.TryGetValue("--base", out var root) ? Path.Combine(root, "data") : Path.Combine(Env.RepoRoot, "data"));
        var world = doc.Worldspawn() ?? throw new InvalidDataException("Missing worldspawn.");
        world.Fields[MapLighting.Key] = args[2];
        world.Fields.Remove(CompiledLight.SourceKey);
        CompiledLight? compiled = null;
        if (settings.Path == LightingPath.Q3Map2)
        {
            if (DecorRuntimePolicy.ShouldRenderDecoration(doc))
                throw new InvalidDataException("Generated decoration is outside the compiler scene. Use the original geometry or Enhanced.");
            if (kind == "bsp")
            {
                // A different BSP can share planes while carrying unrelated geometry.
                // Import exactly the same binary used to build the editable document.
                byte[] bytes = File.ReadAllBytes(args[0]);
                if (options.Keys.Any(k => k is not ("--compiled" or "--deluxe-rgb")) ||
                    options.TryGetValue("--compiled", out var other) && !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(other)) ||
                    VmapPackage.HashBytes(bytes) != doc.Manifest.SourceHash)
                    throw new ArgumentException("Import the original BSP and its own pages.");
                compiled = new(bytes, options.TryGetValue("--deluxe-rgb", out var rgb) ? File.ReadAllBytes(rgb) : null);
            }
            else
            {
                if (!options.TryGetValue("--compiler", out var compiler) ||
                    options.Keys.Any(k => k is not ("--compiler" or "--base" or "--bounce")) ||
                    !int.TryParse(options.GetValueOrDefault("--bounce", "2"), out int bounce) || bounce is < 0 or > 8)
                    throw new ArgumentException("Source maps require --compiler PATH [--base GAME_ROOT] [--bounce 0..8].");
                // Compile precisely the document snapshot to which the published cache belongs.
                doc = VmapText.Read(VmapText.Write(doc));
                world = doc.Worldspawn()!;
                string name = Path.GetFileNameWithoutExtension(args[0]);
                var export = kind == "map" ? new(File.ReadAllBytes(args[0]), [], []) : Q3MapSource.Export(doc, name);
                byte[] source = export.Map;
                Warn(export.Warnings);
                if (kind == "map" && VmapPackage.HashBytes(System.Text.Encoding.UTF8.GetBytes(
                    System.Text.Encoding.UTF8.GetString(source).TrimStart('\uFEFF'))) != doc.Manifest.SourceHash)
                    throw new InvalidDataException("Source changed during import.");
                compiled = Compile(compiler, options.GetValueOrDefault("--base"), export, name, settings.Luxel, bounce);
            }
            world.Fields[CompiledLight.SourceKey] = compiled.Fingerprint;
        }
        else if (options.Count != 0) throw new ArgumentException("Enhanced uses its own solver.");

        doc = VmapText.Read(VmapText.Write(doc));
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        string dir = VmapBuildCache.CacheDirFor(output);
        VmapBuildCache.TryLoadBaked(dir, hash, out var existing, out _);
        var cache = existing ?? new VmapBakedCache { DocumentHash = hash };
        if (compiled != null) compiled.Store(cache);
        else
        {
            var atlas = new MapBake(doc).Bake(doc);
            if (atlas.IsEmpty) throw new InvalidDataException("No drawable brush charts.");
            cache.SetBlob(VmapBakedCache.LightmapsBlob, atlas.Serialize(), MapBake.BlobVersion);
        }
        VmapPackage.Write(doc, output);
        VmapBuildCache.SaveBaked(dir, hash, cache);

        var check = Reload(output);
        if (check.Hash != hash) throw new InvalidDataException("Saved map changed during publication.");
        if (compiled != null)
        {
            var read = CompiledLight.Load(check.Doc, check.Cache, hash);
            if (!read.ModelBytes.AsSpan().SequenceEqual(compiled.ModelBytes) ||
                !read.PageBytes.AsSpan().SequenceEqual(compiled.PageBytes))
                throw new InvalidDataException("Lossy compiler cache.");
            var bsp = read.World;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                output, hash, settings, read.Fingerprint, faces = bsp.Faces.Length, vertices = bsp.Vertices.Length,
                lightmaps = bsp.Lightmaps.Length, directions = bsp.Deluxemaps.Length, side = bsp.LightmapWidth,
                modelBytes = read.ModelBytes.Length, externalBytes = read.PageBytes?.Length ?? 0,
            }));
        }
        else
        {
            var atlas = MapBake.Cached(check.Cache, hash, settings);
            if (atlas == null || atlas.IsEmpty) throw new InvalidDataException("No valid brush charts.");
            Console.WriteLine(JsonSerializer.Serialize(new { output, hash, settings, charts = atlas.Charts.Count,
                pages = atlas.PageCount, luxels = atlas.Charts.Values.Sum(c => c.Width * c.Height) }));
        }
        return 0;
    }

    private static void Warn(IReadOnlyList<string> warnings)
    {
        foreach (string warning in warnings) Console.Error.WriteLine($"warning: {warning}");
    }

    private static (VmapDocument Doc, VmapBakedCache Cache, string Hash) Reload(string path)
    {
        var doc = VmapPackage.Read(path);
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        if (!VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(path), hash, out var cache, out var reason))
            throw new InvalidDataException($"Saved bake failed validation. {reason}");
        return (doc, cache!, hash);
    }

    private static CompiledLight Compile(string tool, string? assets, Q3MapSource.Result source, string name, int spacing, int bounce)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('-')) throw new ArgumentException("Invalid map name.");
        var temp = Directory.CreateTempSubdirectory("vx-q3map2-");
        try
        {
            var maps = temp.CreateSubdirectory("data/maps");
            string input = Path.Combine(maps.FullName, name + ".map");
            File.WriteAllBytes(input, source.Map);
            foreach (var (path, data) in source.Models)
            {
                string file = Path.Combine(temp.FullName, "data", path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }
            void Stage(string stage, params string[] flags)
            {
                var start = new ProcessStartInfo(Path.GetFullPath(tool))
                {
                    WorkingDirectory = temp.FullName, UseShellExecute = false,
                    RedirectStandardOutput = true,
                };
                var args = start.ArgumentList;
                args.Add(stage);
                foreach (var arg in new[] { "-game", "xonotic", "-fs_basepath", temp.FullName,
                         "-fs_nohomepath", "-fs_nomagicpath", "-threads", "1" }) args.Add(arg);
                if (assets != null)
                {
                    args.Add("-fs_basepath");
                    args.Add(Path.GetFullPath(assets));
                }
                foreach (var flag in flags) args.Add(flag);
                args.Add(input);
                using var proc = Process.Start(start) ?? throw new IOException($"Could not start {tool}.");
                string log = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0 || log.Contains("**** leaked ****", StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(Path.ChangeExtension(input, ".lin")))
                    throw new InvalidDataException($"q3map2 {stage} failed. {log[Math.Max(0, log.Length - 3000)..]}");
            }
            Stage("-bsp", "-meta", "-samplesize", spacing.ToString(CultureInfo.InvariantCulture));
            Stage("-vis");
            Stage("-light", "-deluxe", "-patchshadows", "-bounce", bounce.ToString(CultureInfo.InvariantCulture));
            return new CompiledLight(File.ReadAllBytes(Path.ChangeExtension(input, ".bsp")));
        }
        finally { temp.Delete(recursive: true); }
    }
}
