using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using VortexArena.Formats;
using VortexArena.Formats.Images;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Corrections for faulty lightmap pages (<see cref="LightmapRepair"/>), and the ones shipped for Xoylent, whose
/// compile has rings of bright dots on the underside of the map
/// (planning/xoylent-underside-lights-2026-12-27.md).
/// </summary>
public class LightmapRepairTests(ITestOutputHelper output)
{
    private static readonly byte[] Page = "the page file"u8.ToArray();

    private static byte[] Build(int width, int height, (int Start, int Length)[] runs, byte[] rgb, int? luxels = null)
    {
        using var file = new MemoryStream();
        using var w = new BinaryWriter(file);
        w.Write("VALMREP1"u8);
        w.Write(SHA256.HashData(Page));
        w.Write(width); w.Write(height); w.Write(runs.Length); w.Write(luxels ?? rgb.Length / 3);
        w.Flush();
        using (var deflate = new DeflateStream(file, CompressionLevel.Optimal, leaveOpen: true))
        using (var body = new BinaryWriter(deflate))
        {
            foreach ((int start, int length) in runs) { body.Write((uint)start); body.Write((ushort)length); }
            body.Write(rgb);
        }
        return file.ToArray();
    }

    [Theory]
    [InlineData("maps/xoylent/lm_0002.png", "maps/xoylent/lm_0002.lmrepair")]
    [InlineData("maps/xoylent/lm_0002.tga", "maps/xoylent/lm_0002.lmrepair")]
    [InlineData("maps/xoylent.png", null)]
    [InlineData("textures/xoylent/lm_0002.png", null)]
    [InlineData("maps/xoylent/radar.png", null)]
    [InlineData("lm_0002", null)]
    public void Only_lightmap_pages_have_a_repair(string image, string? expected)
        => Assert.Equal(expected, LightmapRepair.PathFor(image));

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Applies_its_runs_and_leaves_the_rest(int channels)
    {
        LightmapRepair repair = LightmapRepair.Parse(Build(4, 2, [(1, 2), (7, 1)], [1, 2, 3, 4, 5, 6, 7, 8, 9]));
        Assert.Equal(3, repair.LuxelCount);
        byte[] pixels = Enumerable.Repeat((byte)200, 8 * channels).ToArray();
        Assert.True(repair.Apply(pixels, 4, 2, channels));
        byte[] Texel(int i) => pixels[(i * channels)..(i * channels + 3)];
        Assert.Equal([1, 2, 3], Texel(1));
        Assert.Equal([4, 5, 6], Texel(2));
        Assert.Equal([7, 8, 9], Texel(7));
        foreach (int i in new[] { 0, 3, 4, 5, 6 }) Assert.Equal([200, 200, 200], Texel(i));
        if (channels == 4) Assert.All(Enumerable.Range(0, 8), i => Assert.Equal(200, pixels[i * 4 + 3]));
    }

    [Fact]
    public void Belongs_to_one_page_file_of_one_size()
    {
        LightmapRepair repair = LightmapRepair.Parse(Build(4, 2, [(0, 1)], [1, 2, 3]));
        Assert.True(repair.Matches(Page));
        Assert.False(repair.Matches("another compile"u8));
        byte[] pixels = new byte[8 * 3];
        Assert.False(repair.Apply(pixels, 2, 4, 3));
        Assert.All(pixels, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Malformed_files_are_refused()
    {
        byte[] good = Build(4, 2, [(0, 1)], [1, 2, 3]);
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse([]));
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(good.AsSpan(1)));
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(good.AsSpan(0, 58)));                       // cut short
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(Build(0, 2, [], [])));
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(Build(4, 2, [(7, 2)], new byte[6])));       // leaves the page
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(Build(4, 2, [(0, 1)], new byte[6])));       // runs and luxels disagree
        Assert.Throws<AssetParseException>(() => LightmapRepair.Parse(Build(4, 2, [(0, 1)], new byte[3], 9)));    // more than the page
    }

    [Fact]
    public void Shipped_repairs_parse()
    {
        string folder = Path.Combine(TestPaths.CorePk3Dir, "maps", "xoylent");
        if (!Directory.Exists(folder)) return;
        string[] files = Directory.GetFiles(folder, "*." + LightmapRepair.Extension);
        Assert.Equal(8, files.Length);
        Assert.All(files, f => Assert.True(LightmapRepair.Parse(File.ReadAllBytes(f)).LuxelCount > 0, f));
    }

    /// <summary>Against the real pack: the stray light goes, nothing gets brighter, and the pack has no other
    /// source of lights under the map.</summary>
    [Fact]
    public void Xoylent_loses_the_lights_on_its_underside()
    {
        string pack = Path.Combine(TestPaths.Data, "maps", "xoylent.pk3");
        if (!File.Exists(pack)) { output.WriteLine(TestPaths.NoMapsReason); return; }
        using ZipArchive zip = ZipFile.OpenRead(pack);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".rtlights", StringComparison.OrdinalIgnoreCase));

        // Even pages are light, odd ones its direction.
        foreach (int page in new[] { 0, 2, 4, 6 })
        {
            string name = $"maps/xoylent/lm_{page:D4}.png";
            string repairFile = Path.Combine(TestPaths.CorePk3Dir, LightmapRepair.PathFor(name)!);
            if (zip.GetEntry(name) is not { } entry || !File.Exists(repairFile)) continue;
            using var buffer = new MemoryStream();
            using (Stream s = entry.Open()) s.CopyTo(buffer);
            byte[] file = buffer.ToArray();
            LightmapRepair repair = LightmapRepair.Parse(File.ReadAllBytes(repairFile));
            if (!repair.Matches(file)) { output.WriteLine($"{name}: another compile, repair not used"); continue; }

            Assert.True(FastPngDecoder.TryDecode(file, file.Length, n => new byte[n], out int w, out int h, out int channels, out byte[]? before));
            byte[] after = (byte[])before!.Clone();
            Assert.True(repair.Apply(after, w, h, channels));
            long was = 0, now = 0; int changed = 0;
            for (int i = 0; i < w * h * channels; i++)
            {
                if (before[i] == after[i]) continue;
                changed++; was += before[i]; now += after[i];
            }
            output.WriteLine($"{name}: {repair.LuxelCount} luxels, mean of the changed bytes {was / (double)changed:F1} -> {now / (double)changed:F1}");
            Assert.InRange(changed, 1, repair.LuxelCount * 3);
            Assert.True(now < was, name);
        }
    }
}
