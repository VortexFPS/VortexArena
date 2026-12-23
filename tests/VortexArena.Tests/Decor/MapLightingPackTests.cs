using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Decor;

/// <summary>Opt-in release content test. Runs the same importer and solver as vx decorate,
/// then reopens both files through the gameplay resolver. Does not start Godot.</summary>
public sealed class MapLightingPackTests(ITestOutputHelper output)
{
    private sealed class InstalledPacksAttribute : TheoryAttribute
    {
        public InstalledPacksAttribute()
        {
            if (Environment.GetEnvironmentVariable("VX_LIGHTING_PACKS") != "1")
                Skip = "Set VX_LIGHTING_PACKS=1 with the four pinned map packs installed.";
        }
    }

    [InstalledPacks]
    [InlineData("runningman")]
    [InlineData("fuse")]
    [InlineData("finalrage")]
    [InlineData("catharsis")]
    public void EnhancedSurvivesDiskAndGameplayResolve(string map)
    {
        string data = Path.Combine(TestPaths.RepoRoot, "data");
        string themes = Path.Combine(data, "decor", "themes");
        string pack = Path.Combine(data, "maps", map + ".pk3");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "maps.lock.json")));
        using (var file = File.OpenRead(pack))
            Assert.Equal(manifest.RootElement.GetProperty("packs").GetProperty(map).GetProperty("sha256").GetString(),
                Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());

        var temp = Directory.CreateTempSubdirectory("lighting-");
        try
        {
            string bsp = Path.Combine(temp.FullName, map + ".bsp");
            using (var archive = ZipFile.OpenRead(pack))
                archive.GetEntry($"maps/{map}.bsp")!.ExtractToFile(bsp);
            string path = Path.ChangeExtension(bsp, ".vmap");
            var run = DecorHeadlessRunner.Run(new()
            {
                InputPath = bsp, ThemesDir = themes, StyleId = "jungle_ruin", VariantId = "canopy",
                Seed = 47, Detail = .92f, Greenery = .86f, Wear = .72f, Clutter = .36f,
                KeepCustomLights = false, KeepCustomTextures = false, Lighting = "enhanced 24 8 6 2",
                WriteBakedCache = true, OutPath = path,
            });
            Assert.True(run.Success, run.ErrorMessage);
            Assert.True(run.FairnessPassed);
            var doc = VmapPackage.Read(path);
            Assert.Equal(new MapLighting(LightingPath.Enhanced, 24, 8, 6, 2), MapLighting.Read(doc));
            Assert.Equal(run.DocumentHash, VmapBuildCache.ComputeDocumentHash(doc));
            var catalog = DecorThemeCatalog.LoadFromDirectories([themes]);
            var solution = DecorRuntimePolicy.ResolveForRuntime(doc, catalog, out var info,
                cacheDir: VmapBuildCache.CacheDirFor(path), populateCache: false);
            Assert.True(info.CacheHit);
            Assert.Equal(run.SolutionFingerprint, solution!.SolutionFingerprint);
            // Reopen the serialized decoration and the optional HDR data
            // independently, as the gameplay attachment does after a cache hit.
            Assert.True(VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(path), run.DocumentHash!,
                null, out var baked, out string? reason), reason);
            var skins = DecorSkinBatcher.Build(doc, solution.Surfaces).ToArray();
            int quality = MapLighting.Read(doc).Quality;
            var radiance = DecorRadiance.Read(baked, skins, solution, quality);
            Assert.NotNull(radiance);
            Assert.Equal(DecorRoomLight.Reflections(skins, quality), radiance.Sites);
            output.WriteLine($"{map} {run.SolvedSurfaceCount} surfaces, {run.PieceCount} pieces, {run.LightCount} lights");
        }
        finally { temp.Delete(recursive: true); }
    }
}
