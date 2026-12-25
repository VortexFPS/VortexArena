using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VortexArena.Formats;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;
using VortexArena.Modding;
using Wasmtime;
using Xunit;

namespace VortexArena.Tests.Modding;

/// <summary>Builds asset packs for the tests, and breaks them in the ways a hostile server would.</summary>
internal static class ModPackFixture
{
    public static byte[] Zip(params (string Name, byte[] Body)[] entries) => Zip(CompressionLevel.Optimal, entries);

    public static byte[] Zip(CompressionLevel level, params (string Name, byte[] Body)[] entries)
    {
        using MemoryStream buffer = new();
        using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach ((string name, byte[] body) in entries)
            {
                using Stream stream = zip.CreateEntry(name, level).Open();
                stream.Write(body);
            }
        return buffer.ToArray();
    }

    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    public static string Write(this ModTempDir dir, string name, byte[] bytes)
    {
        string path = dir.Sub(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static string Pack(this ModTempDir dir, string name, params (string Name, string Body)[] entries) =>
        dir.Write(name, Zip(entries.Select(e => (e.Name, Text(e.Body))).ToArray()));

    /// <summary>The offset of the first central directory record.</summary>
    public static int Directory0(byte[] zip) => (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(End(zip) + 16));
    public static int End(byte[] zip) => zip.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4B, 5, 6 });

    /// <summary>Overwrites a 32-bit field of the first directory record.</summary>
    public static byte[] Patch32(byte[] zip, int field, uint value)
    {
        byte[] forged = (byte[])zip.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(Directory0(zip) + field), value);
        return forged;
    }

    public static byte[] Patch16(byte[] zip, int field, ushort value)
    {
        byte[] forged = (byte[])zip.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(forged.AsSpan(Directory0(zip) + field), value);
        return forged;
    }

    /// <summary>Makes the pack claim that its first file decompresses to <paramref name="size"/> bytes.</summary>
    public static byte[] ForgeSize(byte[] zip, uint size)
    {
        byte[] forged = Patch32(zip, 24, size);
        BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(22), size); // the local header agrees with the lie
        return forged;
    }

    /// <summary>Changes how many records the end of the file declares.</summary>
    public static byte[] ForgeCount(byte[] zip, ushort count)
    {
        byte[] forged = (byte[])zip.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(forged.AsSpan(End(zip) + 8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(forged.AsSpan(End(zip) + 10), count);
        return forged;
    }

    /// <summary>Fails if anything still holds the file open.</summary>
    public static void AssertClosed(string path)
    {
        using FileStream _ = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}

/// <summary>
/// A mod's asset packs in a scope of their own (planning/specs/modding.md, section 9.8): what a pack from a
/// stranger's server may not be, and how the files of the ones that pass are found.
/// </summary>
public class ModPackScopeTests
{
    private static string Refusal(string path, ModPackLimits? limits = null) => Refusal(new[] { path }, limits);

    private static string Refusal(string[] paths, ModPackLimits? limits = null)
    {
        ModPackException e = Assert.Throws<ModPackException>(() => ModPackScope.Open(paths, limits));
        // The text is sent to the server, so it must not tell it where this player's files are.
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('/', '\\'), e.Message);
        foreach (string path in paths.Where(File.Exists)) ModPackFixture.AssertClosed(path);
        return e.Message;
    }

    // ---- archive bombs ------------------------------------------------------------------------------------

    [Fact]
    public void AZipBomb_IsRefusedByItsRatio_ButASmallRepetitiveFileIsNot()
    {
        using ModTempDir dir = new();
        string bomb = dir.Write("bomb.pk3", ModPackFixture.Zip(("textures/bomb.tga", new byte[8 << 20])));
        Assert.Contains("the limit is 100:1", Refusal(bomb));

        string blank = dir.Write("blank.pk3", ModPackFixture.Zip(("textures/blank.tga", new byte[1 << 20])));
        using (ModPackScope scope = ModPackScope.Open(new[] { blank })) Assert.True(scope.Exists("textures/blank.tga"));
        Assert.Contains("expands", Refusal(blank, ModPackLimits.Default with { CompressionRatioFloorBytes = 64 << 10 }));
        using (ModPackScope.Open(new[] { bomb }, ModPackLimits.Default with { MaxCompressionRatio = 2000 })) { }
    }

    [Fact]
    public void AForgedHeader_CannotSmuggleABombPastTheChecks()
    {
        using ModTempDir dir = new();
        byte[] honest = ModPackFixture.Zip(("textures/bomb.tga", new byte[8 << 20]));
        // Claims 100 bytes: passes every check that looks at headers.
        string path = dir.Write("forged.pk3", ModPackFixture.ForgeSize(honest, 100));
        using ModPackScope scope = ModPackScope.Open(new[] { path });
        Assert.Equal(100, scope.TotalUncompressedBytes);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Contains("larger than the 100 bytes", Assert.Throws<ModPackException>(() => scope.TryReadBytes("textures/bomb.tga", int.MaxValue, out _)).Message);
        Assert.Throws<ModPackException>(() => scope.TryReadInto("textures/bomb.tga", new byte[4096], out _));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20, "the data was decompressed before it was refused");

        // The same file through the game's file system: an error the loaders already handle, and no data.
        using VirtualFileSystem vfs = new();
        vfs.MountModPackOverlay(new[] { path });
        Assert.Throws<AssetParseException>(() => vfs.ReadBytes("textures/bomb.tga"));
    }

    [Fact]
    public void AFileShorterThanDeclared_IsAnError_NotPaddedOrCut()
    {
        using ModTempDir dir = new();
        byte[] honest = ModPackFixture.Zip(("a.txt", ModPackFixture.Text("only this")));
        using ModPackScope scope = ModPackScope.Open(new[] { dir.Write("a.pk3", ModPackFixture.ForgeSize(honest, 5000)) });
        Assert.Throws<ModPackException>(() => scope.TryReadBytes("a.txt", int.MaxValue, out _));
        Assert.Throws<ModPackException>(() => scope.TryReadInto("a.txt", new byte[100], out _));

        byte[] stored = ModPackFixture.Zip(CompressionLevel.NoCompression, ("a.txt", ModPackFixture.Text("only this")));
        if (stored[8] == 0)   // the writer may choose deflate even for this level
            Assert.Contains("declares two sizes", Refusal(dir.Write("b.pk3", ModPackFixture.ForgeSize(stored, 3))));
    }

    [Fact]
    public void TooManyEntries_InOnePackOrInAllOfThem_AreRefused()
    {
        using ModTempDir dir = new();
        (string, byte[])[] files = Enumerable.Range(0, 20).Select(i => ($"f/{i}.txt", new byte[1])).ToArray();
        string a = dir.Write("a.pk3", ModPackFixture.Zip(files)), b = dir.Write("b.pk3", ModPackFixture.Zip(files));

        Assert.Contains("the limit is 19", Refusal(a, ModPackLimits.Default with { MaxEntriesPerPack = 19 }));
        Assert.Contains("39 entries in total", Refusal(new[] { a, b }, ModPackLimits.Default with { MaxTotalEntries = 39 }));
        using (ModPackScope scope = ModPackScope.Open(new[] { a, b }, ModPackLimits.Default with { MaxEntriesPerPack = 20, MaxTotalEntries = 40 }))
            Assert.Equal((2, 40), (scope.MountedPackCount, scope.EntryCount));

        // The default, met by a real archive of empty files.
        Assert.Contains("16384", Refusal(dir.Write("many.pk3", ModPackFixture.Zip(Enumerable.Range(0, 16_385).Select(i => ($"{i}", Array.Empty<byte>())).ToArray()))));

        // Declaring fewer records than there are does not hide the rest, nor does declaring more pass.
        Assert.Contains("more records", Refusal(dir.Write("fewer.pk3", ModPackFixture.ForgeCount(ModPackFixture.Zip(files), 3))));
        Assert.Contains("malformed", Refusal(dir.Write("more.pk3", ModPackFixture.ForgeCount(ModPackFixture.Zip(files), 21))));
        Assert.Contains("Zip64", Refusal(dir.Write("zip64.pk3", ModPackFixture.ForgeCount(ModPackFixture.Zip(files), 0xFFFF))));
    }

    [Fact]
    public void TooManyBytes_InOneFileOrInAllPacks_AreRefused()
    {
        using ModTempDir dir = new();
        byte[] noise = ModOfferFixture.Bytes(1000, 1);
        string a = dir.Write("a.pk3", ModPackFixture.Zip(("a", noise), ("b", noise))), b = dir.Write("b.pk3", ModPackFixture.Zip(("c", noise)));

        Assert.Contains("the limit is 999", Refusal(a, ModPackLimits.Default with { MaxSingleFileUncompressedBytes = 999 }));
        Assert.Contains("more than 1999 bytes in total", Refusal(a, ModPackLimits.Default with { MaxTotalUncompressedBytes = 1999 }));
        Assert.Contains("more than 2999 bytes in total", Refusal(new[] { a, b }, ModPackLimits.Default with { MaxTotalUncompressedBytes = 2999 }));
        using ModPackScope scope = ModPackScope.Open(new[] { a, b }, ModPackLimits.Default with { MaxTotalUncompressedBytes = 3000 });
        Assert.Equal(3000, scope.TotalUncompressedBytes);

        // The defaults, with sizes only a header can claim this cheaply.
        Assert.Contains(((64L << 20)).ToString(), Refusal(dir.Write("big.pk3", ModPackFixture.ForgeSize(ModPackFixture.Zip(("a", noise)), (64 << 20) + 1))));
    }

    // ---- unsafe names and malformed files -----------------------------------------------------------------

    [Theory]
    [InlineData("../evil.cfg")]
    [InlineData("maps/../../evil.cfg")]
    [InlineData("maps/..")]
    [InlineData("/abs/evil.cfg")]
    [InlineData("\\abs\\evil.cfg")]
    [InlineData("..\\evil.cfg")]
    [InlineData("maps\\..\\..\\evil.cfg")]
    [InlineData("C:\\evil.cfg")]
    [InlineData("c:evil.cfg")]
    [InlineData("maps/evil\0.cfg")]
    [InlineData("maps/evil\n.cfg")]
    [InlineData("maps/evil\u001b[2J.cfg")]
    [InlineData("maps//evil.cfg")]
    [InlineData("./evil.cfg")]
    [InlineData("../")]
    public void AnUnsafePath_RefusesTheWholePack(string name)
    {
        using ModTempDir dir = new();
        string message = Refusal(dir.Write("evil.pk3", ModPackFixture.Zip(("good.txt", new byte[1]), (name, new byte[1]))));
        Assert.Contains("not a safe relative path", message);
        Assert.DoesNotContain(message, char.IsControl);
    }

    [Fact]
    public void APathThatIsTooLong_IsRefused()
    {
        using ModTempDir dir = new();
        string at = new('a', 256);
        using (ModPackScope scope = ModPackScope.Open(new[] { dir.Pack("ok.pk3", (at, "x")) })) Assert.True(scope.Exists(at));
        Assert.Contains("257 characters", Refusal(dir.Pack("long.pk3", (at + "a", "x"))));
    }

    [Fact]
    public void AFileThatIsNotAPlainZip_IsRefused()
    {
        using ModTempDir dir = new();
        byte[] good = ModPackFixture.Zip(("a.txt", ModPackFixture.Text(new string('x', 200))), ("b.txt", new byte[10]));

        Refusal(dir.Write("empty.pk3", Array.Empty<byte>()));
        Refusal(dir.Write("noise.pk3", ModOfferFixture.Bytes(5000, 3)));
        Refusal(dir.Sub("missing.pk3"));
        for (int cut = 1; cut < good.Length; cut += 7) Refusal(dir.Write("cut.pk3", good[..^cut]));
        Refusal(dir.Write("prefix.pk3", new byte[10].Concat(good).ToArray()));

        Assert.Contains("encrypted", Refusal(dir.Write("crypt.pk3", ModPackFixture.Patch16(good, 8, 1))));
        Assert.Contains("other than deflate", Refusal(dir.Write("lzma.pk3", ModPackFixture.Patch16(good, 10, 14))));
        Assert.Contains("reparse point", Refusal(dir.Write("reparse.pk3", ModPackFixture.Patch32(good, 38, (uint)FileAttributes.ReparsePoint))));
        Assert.Contains("symbolic link", Refusal(dir.Write("link.pk3", ModPackFixture.Patch32(good, 38, 0xA1FF0000))));
        Assert.Contains("outside the file", Refusal(dir.Write("offset.pk3", ModPackFixture.Patch32(good, 42, 1u << 30))));
        Assert.Contains("outside the file", Refusal(dir.Write("length.pk3", ModPackFixture.Patch32(good, 20, 1u << 30))));
        using (ModPackScope.Open(new[] { dir.Write("good.pk3", good) })) { }
    }

    [Fact]
    public void DamagedBytes_NeverDoMoreThanThrowTheOneException()
    {
        using ModTempDir dir = new();
        byte[] good = ModPackFixture.Zip(("a.txt", ModPackFixture.Text(string.Join(' ', Enumerable.Range(0, 400)))), ("b/c.bin", ModOfferFixture.Bytes(300, 4)));
        Random random = new(12345);
        int opened = 0, refused = 0;
        for (int i = 0; i < 3000; i++)
        {
            byte[] bad = (byte[])good.Clone();
            for (int n = random.Next(1, 4); n > 0; n--) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            string path = dir.Write("fuzz.pk3", bad);
            try
            {
                using ModPackScope scope = ModPackScope.Open(new[] { path });
                opened++;
                foreach (string file in scope.ListFiles("")) scope.TryReadBytes(file, 1 << 20, out _);
            }
            catch (ModPackException) { refused++; }
        }
        Assert.True(opened > 100 && refused > 100, $"{opened} opened, {refused} refused: the test no longer reaches both sides");
    }

    [Fact]
    public void WhenOnePackFails_TheOnesBeforeItAreClosed()
    {
        using ModTempDir dir = new();
        string good = dir.Pack("a.pk3", ("a.txt", "a")), bad = dir.Write("b.pk3", new byte[100]);
        ModPackException e = Assert.Throws<ModPackException>(() => ModPackScope.Open(new[] { good, bad }));
        Assert.Equal(bad, e.PackPath);
        ModPackFixture.AssertClosed(good);
    }

    // ---- finding and reading files ------------------------------------------------------------------------

    [Fact]
    public void ALaterPackWins_AndNamesIgnoreCaseAndSlashes()
    {
        using ModTempDir dir = new();
        string first = dir.Pack("z.pk3", ("Data/Shared.TXT", "first"), ("only/first.txt", "1")), second = dir.Pack("a.pk3", ("data/shared.txt", "second!"), ("x\\y.txt", "backslash"));
        using ModPackScope scope = ModPackScope.Open(new[] { first, second });

        Assert.True(scope.TryReadBytes("DATA\\shared.txt", 100, out byte[] data));
        Assert.Equal("second!", Encoding.UTF8.GetString(data));
        Assert.True(scope.Exists("only/FIRST.txt"));
        Assert.True(scope.Exists("x/y.txt"));
        Assert.Equal((2, 4), (scope.MountedPackCount, scope.EntryCount));
        Assert.Equal(5 + 1 + 7 + 9, scope.TotalUncompressedBytes);

        foreach (string bad in new[] { "", "only", "only/", "/only/first.txt", "only/../only/first.txt", "nope.txt", "only//first.txt" }) Assert.False(scope.Exists(bad), bad);
        Assert.False(scope.TryReadBytes("nope.txt", 100, out byte[] none));
        Assert.Empty(none);
    }

    [Fact]
    public void ListFiles_FindsCartridges_InOrder()
    {
        using ModTempDir dir = new();
        string a = dir.Pack("a.pk3", ("data/p8/zelda.p8", ""), ("data/p8/readme.txt", ""), ("data/p8extra/no.p8", "")), b = dir.Pack("b.pk3", ("data/p8/Celeste.P8", ""), ("data/p8/sub/x.p8", ""), ("data/p8/zelda.p8", "2"));
        using ModPackScope scope = ModPackScope.Open(new[] { a, b });
        string[] expected = { "data/p8/celeste.p8", "data/p8/sub/x.p8", "data/p8/zelda.p8" };
        Assert.Equal(expected, scope.ListFiles("data/p8/", ".p8"));
        Assert.Equal(expected, scope.ListFiles("Data\\P8\\", "P8"));
        Assert.Equal(5, scope.ListFiles("").Count);
        Assert.Equal(4, scope.ListFiles("data/p8/").Count);
        Assert.Empty(scope.ListFiles("maps/", ".bsp"));
    }

    [Fact]
    public void Reads_RespectTheCallersSize()
    {
        using ModTempDir dir = new();
        using ModPackScope scope = ModPackScope.Open(new[] { dir.Pack("a.pk3", ("a.txt", "0123456789"), ("empty.txt", "")) });

        Assert.False(scope.TryReadBytes("a.txt", 9, out _));
        Assert.True(scope.TryReadBytes("a.txt", 10, out byte[] all));
        Assert.Equal("0123456789", Encoding.UTF8.GetString(all));

        byte[] exact = new byte[10], small = new byte[4], large = Enumerable.Repeat((byte)'.', 12).ToArray();
        Assert.True(scope.TryReadInto("a.txt", exact, out int total));
        Assert.Equal((10, "0123456789"), (total, Encoding.UTF8.GetString(exact)));
        Assert.True(scope.TryReadInto("a.txt", small, out total));
        Assert.Equal((10, "0123"), (total, Encoding.UTF8.GetString(small)));
        Assert.True(scope.TryReadInto("a.txt", large, out total));
        Assert.Equal((10, "0123456789.."), (total, Encoding.UTF8.GetString(large)));
        Assert.True(scope.TryReadInto("a.txt", Span<byte>.Empty, out total));
        Assert.Equal(10, total);

        Assert.True(scope.TryReadBytes("empty.txt", 0, out byte[] empty));
        Assert.Empty(empty);
        Assert.False(scope.TryReadInto("nope", exact, out total));
        Assert.Equal(0, total);
    }

    [Fact]
    public void ADirectory_WorksLikeAPack_UnderTheSameLimits()
    {
        using ModTempDir dir = new();
        dir.Write("mod/Data/p8/Game.p8", ModPackFixture.Text("cart"));
        dir.Write("mod/.git/config", ModPackFixture.Text("not part of it"));
        string zip = dir.Pack("a.pk3", ("data/p8/game.p8", "zip"), ("b.txt", "b")), mod = dir.Sub("mod");
        using (ModPackScope scope = ModPackScope.Open(new[] { zip, mod }))
        {
            Assert.True(scope.TryReadBytes("data/p8/game.p8", 100, out byte[] data));
            Assert.Equal("cart", Encoding.UTF8.GetString(data));
            Assert.Equal(3, scope.EntryCount);
        }
        Refusal(mod, ModPackLimits.Default with { MaxSingleFileUncompressedBytes = 3 });
        Refusal(new[] { zip, mod }, ModPackLimits.Default with { MaxTotalEntries = 2 });
    }

    [Fact]
    public void ADirectory_SkipsDotFilesAndDotDirectoriesBeforeCounting()
    {
        using ModTempDir dir = new();
        dir.Write("mod/.env", [1, 2]);
        dir.Write("mod/.git/config", [1, 2]);
        dir.Write("mod/data/.notes", [1, 2]);
        dir.Write("mod/data/.cache/sub/file", [1, 2]);
        dir.Write("mod/data/v1.2/game.p8", [3]);

        var limits = ModPackLimits.Default with { MaxEntriesPerPack = 1, MaxTotalUncompressedBytes = 1 };
        using ModPackScope scope = ModPackScope.Open([dir.Sub("mod")], limits);
        Assert.Equal(1, scope.EntryCount);
        Assert.Equal(1, scope.TotalUncompressedBytes);
        Assert.Equal("data/v1.2/game.p8", Assert.Single(scope.ListFiles("")));
    }

    [Fact]
    public void ManyThreadsMayRead_AndAClosedScopeIsEmpty()
    {
        using ModTempDir dir = new();
        (string, byte[])[] files = Enumerable.Range(0, 16).Select(i => ($"f{i}", ModOfferFixture.Bytes(20_000 + i, i))).ToArray();
        string path = dir.Write("a.pk3", ModPackFixture.Zip(files));
        ModPackScope scope = ModPackScope.Open(new[] { path });
        Parallel.For(0, 400, i =>
        {
            (string name, byte[] body) = files[i % files.Length];
            Assert.True(scope.TryReadBytes(name, int.MaxValue, out byte[] data));
            Assert.True(body.AsSpan().SequenceEqual(data));
        });

        scope.Dispose();
        scope.Dispose();
        ModPackFixture.AssertClosed(path);
        Assert.False(scope.Exists("f0"));
        Assert.False(scope.TryReadBytes("f0", int.MaxValue, out _));
        Assert.False(scope.TryReadInto("f0", new byte[4], out _));
        Assert.Empty(scope.ListFiles(""));
    }

    [Fact]
    public void WhatThePackReaderPullsIn_HasNoNetworkingEither()
    {
        // ModOfferTests pins the mod library itself; it now references these two as well.
        foreach (System.Reflection.Assembly assembly in new[] { typeof(ModPackArchive).Assembly, typeof(VortexArena.Common.Framework.Entity).Assembly })
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name!.StartsWith("System.Net", StringComparison.Ordinal));
    }

    [Fact]
    public void DetachingSharedArchivesLeavesTheGuestScopeUsable()
    {
        using ModTempDir dir = new();
        string a = dir.Pack("a.pk3", ("a", "first")), b = dir.Pack("b.pk3", ("a", "last"));
        using ModPackScope scope = ModPackScope.Open([a, b]);
        using VirtualFileSystem vfs = new();
        scope.MountOverlay(vfs);
        Assert.Equal("last", vfs.ReadText("a"));
        Assert.Equal(2, vfs.UnmountModPacks());
        Assert.False(vfs.Exists("a"));
        Assert.True(scope.TryReadBytes("a", 10, out byte[] bytes));
        Assert.Equal("last", Encoding.UTF8.GetString(bytes));
        scope.Dispose();
        Assert.Throws<ObjectDisposedException>(() => scope.MountOverlay(vfs));
        ModPackFixture.AssertClosed(a);
        ModPackFixture.AssertClosed(b);
    }

    [Fact]
    public void TheRealQuakePacks_MountWithinTheDefaultLimits()
    {
        string root = Environment.GetEnvironmentVariable("SMBMOD_PACKS_DIR") is { Length: > 0 } folder ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "XonData", "mods", "smbmod", "packs");
        string[] packs = new[] { "assets_05", "champions_01", "items_01", "monsters_01" }
            .Select(n => Path.Combine(root, $"zzz-quake1-{n}.pk3")).ToArray();
        if (!packs.All(File.Exists)) return;   // only on the machine that has them

        using ModPackScope scope = ModPackScope.Open(packs);
        Assert.Equal(4, scope.MountedPackCount);
        Assert.True(scope.EntryCount > 4000, $"{scope.EntryCount} files");
        Assert.True(scope.TryReadBytes("progs/armor.mdl", 16 << 20, out byte[] model));
        Assert.Equal("IDPO", Encoding.ASCII.GetString(model, 0, 4));
        Assert.True(scope.TryReadBytes("sound/monsters/grenling/grcoon.wav", 16 << 20, out byte[] sound));
        Assert.Equal("RIFF", Encoding.ASCII.GetString(sound, 0, 4));

        // Every file really is what its pack says.
        long bytes = 0;
        Parallel.ForEach(scope.ListFiles(""), file =>
        {
            Assert.True(scope.TryReadBytes(file, int.MaxValue, out byte[] data), file);
            System.Threading.Interlocked.Add(ref bytes, data.Length);
        });
        Assert.InRange(bytes, 1, scope.TotalUncompressedBytes);

        using VirtualFileSystem vfs = new();
        vfs.MountModPackOverlay(packs);
        Assert.Equal(model, vfs.ReadBytes("progs/armor.mdl"));
    }
}

/// <summary>Mod packs in the game's own file system: they add files and can never replace one.</summary>
public class VirtualFileSystemModPackTests
{
    private static string Read(VirtualFileSystem vfs, string path) => vfs.ReadText(path);

    [Fact]
    public void ConfigAndBaseImageChecksIgnoreOverlayOnlyFiles()
    {
        using ModTempDir dir = new();
        using VirtualFileSystem vfs = new();
        vfs.Mount(dir.Pack("base.pk3", ("settings.cfg", "base"), ("textures/wall.png", "base")));
        vfs.MountModPackOverlay([dir.Pack("mod.pk3", ("settings.cfg", "mod"), ("extra.cfg", "mod"), ("textures/new.png", "mod"))]);
        Assert.Equal("base", vfs.ReadBaseText("settings.cfg"));
        Assert.Equal("mod", vfs.ReadText("extra.cfg"));
        Assert.Null(vfs.ReadBaseText("extra.cfg"));
        Assert.True(vfs.HasBaseImage("textures/wall"));
        Assert.False(vfs.HasBaseImage("textures/new"));
    }

    [Fact]
    public void LooseEntryRecheckedBeforeGrowingReadBuffer()
    {
        using ModTempDir dir = new();
        string path = dir.Write("pack/data", [1]);
        using VirtualFileSystem vfs = new();
        var limits = ModPackLimits.Default with { MaxSingleFileUncompressedBytes = 4 };
        vfs.MountModPackOverlay([dir.Sub("pack")], limits);
        using var scope = ModPackScope.Open([dir.Sub("pack")], limits);
        File.WriteAllBytes(path, new byte[1024]);
        byte[]? buffer = null;
        Assert.Throws<AssetParseException>(() => vfs.ReadBytesInto("data", ref buffer));
        Assert.Null(buffer);
        Assert.False(scope.TryReadInto("data", Span<byte>.Empty, out _));
        if (OperatingSystem.IsWindows()) return; // link creation can require elevated rights
        File.Delete(path);
        File.CreateSymbolicLink(path, dir.Write("outside", [9]));
        Assert.False(scope.TryReadBytes("data", 4, out _));
        Assert.Throws<AssetParseException>(() => vfs.ReadBytesInto("data", ref buffer));
        Assert.Null(buffer);
    }

    [Fact]
    public void TheBaseGameAlwaysWins_AndAModOnlyFileResolvesUntilUnmounted()
    {
        using ModTempDir dir = new();
        string mod = dir.Pack("mod.pk3", ("models/a.md3", "MOD"), ("progs/v_gameboy.mdl", "gameboy"), ("maps/smb.mapinfo", "title SMB"));
        using VirtualFileSystem vfs = new();
        // Mounted before, after, and in every other way: the mod stays at the bottom.
        vfs.MountModPackOverlay(new[] { mod });
        vfs.Mount(dir.Pack("base.pk3", ("models/a.md3", "BASE")));
        Assert.Equal("BASE", Read(vfs, "models/a.md3"));
        vfs.MountBelowDirectories(dir.Pack("downloaded.pk3", ("models/b.md3", "DOWNLOADED")));
        dir.Pack("game/late.pk3", ("models/c.md3", "GAMEDIR"));
        vfs.MountGameDir(dir.Sub("game"));
        vfs.MountContentRoot(dir.Sub("absent"));
        Assert.Equal(Path.GetFullPath(mod), Path.GetFullPath(vfs.MountedPaths[^1]));

        Assert.Equal("BASE", Read(vfs, "models/a.md3"));
        Assert.False(vfs.IsModPackFile("models/a.md3"));
        Assert.True(vfs.IsModPackFile("PROGS/v_gameboy.mdl"));
        Assert.Equal("gameboy", Read(vfs, "progs/v_gameboy.mdl"));
        byte[]? buffer = null;
        Assert.Equal(7, vfs.ReadBytesInto("progs/v_gameboy.mdl", ref buffer));
        Assert.Equal(new[] { "maps/smb.mapinfo" }, vfs.Find("maps/", "mapinfo"));
        Assert.Equal(new[] { "models/a.md3" }, vfs.Find("models/a", "md3"));
        Assert.Null(vfs.TryResolveDiskPath("progs/v_gameboy.mdl"));
        Assert.False(vfs.TryGetFastFingerprint("progs/v_gameboy.mdl", out _));
        Assert.Equal(new[] { mod }, vfs.MountedModPackPaths);

        Assert.True(vfs.Exists("progs/v_gameboy.mdl"));             // cached as a hit...
        Assert.Equal(1, vfs.UnmountModPacks());
        Assert.False(vfs.Exists("progs/v_gameboy.mdl"));            // ...and forgotten
        Assert.Throws<AssetParseException>(() => vfs.ReadBytes("progs/v_gameboy.mdl"));
        Assert.Empty(vfs.Find("maps/", "mapinfo"));
        Assert.Empty(vfs.MountedModPackPaths);
        Assert.Equal("BASE", Read(vfs, "models/a.md3"));
        Assert.Equal(0, vfs.UnmountModPacks());
        ModPackFixture.AssertClosed(mod);

        vfs.MountModPackOverlay(new[] { mod });                     // a cached miss is forgotten too
        Assert.True(vfs.Exists("progs/v_gameboy.mdl"));
    }

    [Fact]
    public void AModCannotReplaceABaseImage_WithAnotherFormatOfIt()
    {
        using ModTempDir dir = new();
        using VirtualFileSystem vfs = new();
        vfs.Mount(dir.Pack("base.pk3", ("textures/wall.jpg", "BASE"), ("textures/shells.tga", "BASE")));
        // Every one of these is looked for before the base game's own file.
        vfs.MountModPackOverlay(new[] { dir.Pack("mod.pk3", ("dds/textures/wall.dds", "M"), ("override/textures/wall.tga", "M"), ("textures/wall.tga", "M"),
            ("shells.tga", "M"), ("textures/new.png", "M"), ("dds/textures/new.dds", "M")) });

        Assert.Equal("textures/wall.jpg", vfs.ResolveImage("textures/wall"));
        Assert.Equal("textures/shells.tga", vfs.ResolveImage("shells"));
        Assert.NotNull(vfs.ResolveImage("textures/new"));
        vfs.UnmountModPacks();
        Assert.Null(vfs.ResolveImage("textures/new"));
        Assert.Equal("textures/wall.jpg", vfs.ResolveImage("textures/wall"));
    }

    [Fact]
    public void AModCannotReplaceABaseSoundOrMap_ByShippingTheFormatThatIsTriedFirst()
    {
        using ModTempDir dir = new();
        using VirtualFileSystem vfs = new();
        vfs.Mount(dir.Pack("base.pk3", ("sound/fire.wav", "BASE"), ("maps/arena.vmap", "BASE")));
        vfs.MountModPackOverlay(new[] { dir.Pack("mod.pk3", ("sound/fire.ogg", "M"), ("maps/arena.bsp", "M"), ("sound/blip.ogg", "M"), ("maps/smb.bsp", "M")) });

        Assert.False(vfs.Exists("sound/fire.ogg"));
        Assert.False(vfs.Exists("maps/arena.bsp"));
        Assert.Throws<AssetParseException>(() => vfs.ReadBytes("maps/arena.bsp"));
        Assert.Equal(new[] { "maps/smb.bsp" }, vfs.Find("maps/", "bsp"));
        Assert.True(vfs.Exists("sound/blip.ogg"));
    }

    [Fact]
    public void AModsShaderScript_CannotRedefineABaseShader_WhateverItIsCalled()
    {
        using ModTempDir dir = new();
        using VirtualFileSystem vfs = new();
        vfs.Mount(dir.Pack("base.pk3", ("scripts/zzz.shader", "textures/wall { surfaceparm nodraw }")));
        vfs.MountModPackOverlay(new[] { dir.Pack("mod.pk3", ("scripts/aaa.shader", "textures/wall { surfaceparm trans }\ntextures/new { surfaceparm trans }")) });

        // The order AssetSystem, ModelCollisionCache and MapTextureSizes read them in.
        string[] order = vfs.Find("scripts/", "shader").OrderBy(vfs.IsModPackFile).ThenBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "scripts/zzz.shader", "scripts/aaa.shader" }, order);
        IReadOnlyDictionary<string, ShaderDef> shaders = Q3ShaderParser.ParseFiles(order.Select(vfs.ReadText));
        Assert.Contains("nodraw", shaders["textures/wall"].SurfaceParms);
        Assert.True(shaders.ContainsKey("textures/new"));
    }

    [Fact]
    public void LaterModPacksWin_ANewSetReplacesTheOld_AndABadSetChangesNothing()
    {
        using ModTempDir dir = new();
        string a = dir.Pack("a.pk3", ("x.txt", "a"), ("a.txt", "a")), b = dir.Pack("b.pk3", ("x.txt", "b")), bomb = dir.Write("bomb.pk3", ModPackFixture.Zip(("x.txt", new byte[8 << 20])));
        using VirtualFileSystem vfs = new();
        vfs.MountModPackOverlay(new[] { a, b });
        Assert.Equal("b", Read(vfs, "x.txt"));
        Assert.Equal(new[] { a, b }, vfs.MountedModPackPaths);

        Assert.Throws<ModPackException>(() => vfs.MountModPackOverlay(new[] { a, bomb }));
        Assert.Throws<ModPackException>(() => vfs.MountModPackOverlay(new[] { a }, ModPackLimits.Default with { MaxEntriesPerPack = 1 }));
        Assert.Equal("b", Read(vfs, "x.txt"));
        ModPackFixture.AssertClosed(bomb);

        vfs.MountModPackOverlay(new[] { a });
        Assert.Equal("a", Read(vfs, "x.txt"));
        ModPackFixture.AssertClosed(b);

        vfs.Dispose();
        ModPackFixture.AssertClosed(a);
        Assert.Throws<ObjectDisposedException>(() => vfs.MountModPackOverlay(new[] { a }));
        ModPackFixture.AssertClosed(a);
    }

    [Fact]
    public void Rescan_KeepsModPacks_BelowWhatItFinds()
    {
        using ModTempDir dir = new();
        dir.Pack("game/a.pk3", ("a.txt", "BASE"));
        string mod = dir.Pack("mod.pk3", ("a.txt", "MOD"), ("late.txt", "MOD"), ("mod.txt", "MOD"));
        using VirtualFileSystem vfs = new();
        vfs.MountGameDir(dir.Sub("game"));
        vfs.MountModPackOverlay(new[] { mod });
        Assert.Equal("MOD", Read(vfs, "late.txt"));

        dir.Pack("game/b.pk3", ("late.txt", "BASE"));               // the player installs a pack mid-session
        VirtualFileSystem.RescanResult result = vfs.Rescan();
        Assert.Equal((4, 0 + 1), (result.Mounts, result.Removed));  // a, b, the directory, the mod; the old directory went
        Assert.Equal("BASE", Read(vfs, "late.txt"));
        Assert.Equal("MOD", Read(vfs, "mod.txt"));

        vfs.UnmountModPacks();
        vfs.Rescan();
        Assert.False(vfs.Exists("mod.txt"));                        // and a rescan does not bring it back
    }
}

/// <summary>A server-offered mod's packs, from the offer to the end of the session.</summary>
public class ModClientSessionPackTests
{
    private const string Quiet = "(memory (export \"memory\") 1) (func (export \"mod_frame\") (param f32))";
    // Looks up a picture in mod_init, which is when real mods do it.
    private const string AsksInInit = """
        (import "vortex_1" "asset_id" (func $asset (param i32 i32 i32) (result i32)))
        (memory (export "memory") 1)
        (data (i32.const 0) "gfx/logo")
        (func (export "mod_init") (drop (call $asset (i32.const 1) (i32.const 0) (i32.const 8))))
        (func (export "mod_frame") (param f32))
        """;
    private const string Faulty = "(memory (export \"memory\") 1) (func (export \"mod_frame\") (param f32) unreachable)";

    private sealed class NullHost : IModHost
    {
        public readonly List<string> Calls = new();
        public int ReadModData(string path, Span<byte> destination) { Calls.Add("local read"); return 1; }
        public int ListModData(string prefix, Span<byte> destination) { Calls.Add("local list"); return 1; }
        public int CreateDynamicTexture(int width, int height) { Calls.Add($"create {width} {height}"); return 17; }
        public bool UpdateDynamicTexture(int id, ReadOnlySpan<byte> pixels) { Calls.Add($"update {id} {Convert.ToHexString(pixels)}"); return true; }
        public void DestroyDynamicTexture(int id) => Calls.Add($"destroy {id}");
        public void BindViewmodelScreenTexture(int id, int slot) => Calls.Add($"screen {id} {slot}");
        public void SetInputCapture(int flags) => Calls.Add($"capture {flags}");
        public bool PushAudioPcm(int channel, int rate, ReadOnlySpan<byte> bytes) { Calls.Add($"pcm {channel} {rate} {bytes.Length}"); return true; }
        public void DrawDynamicTex(int id, float x, float y, float w, float h, uint color) => Calls.Add($"texture {id}");
        public void DrawSubPic(int id, float x, float y, float w, float h, float u, float v, float u1, float v1, uint color) => Calls.Add($"subpic {id}");
        public void DrawLine(float x, float y, float x1, float y1, float thickness, uint color) => Calls.Add($"line {color}");
        public Action? OnResolve;
        public void Log(ModLogLevel level, string message) { }
        public int EntityCount => 0;
        public double Time => 0;
        public int ReadState(ModStateKind kind, int index, Span<byte> destination) => -1;
        public bool TryGetCvar(string name, out string value) { value = ""; return false; }
        public int ResolveAsset(ModAssetKind kind, string path) { OnResolve?.Invoke(); return 1; }
        public float MeasureText(int fontId, float size, string text) => 0;
        public bool SendToServer(ReadOnlySpan<byte> payload) => false;
        public void DrawRect(float x, float y, float w, float h, uint rgba) { }
        public void DrawPic(int id, float x, float y, float w, float h, uint rgba) { }
        public void DrawText(int font, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) { }
        public void SetClip(float x, float y, float w, float h) { }
        public void ResetClip() { }
        public void PlaySound(int id, int channel, float volume, float pitch) { }
    }

    /// <summary>A server offering a mod, the client session, and a file system the host mounts the packs in.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly ModTempDir Dir = new();
        public readonly NullHost Host = new();
        public readonly VirtualFileSystem Vfs = new();
        public readonly List<string> Log = new();
        public readonly ModClientSession Session;
        public readonly ModOfferPeer Peer;
        public double Now;

        public Rig(string? module, byte[][] packs, bool offThread = false, params string[] capabilities)
        {
            ModOffer offer = ModOffer.FromMemory(ModOfferFixture.Description(false, capabilities), module is null ? null : ("client.wasm", Module.ConvertText($"(module {module})")),
                packs.Select((p, i) => ($"pack{i}.pk3", p)).ToArray());
            Session = new ModClientSession(ModOfferFixture.Options(), new ModCache(Dir.Sub("cache")), new ModConsentStore(), Host, Log.Add) { CompileOffThread = offThread };
            Session.PacksMounted += _ => { Log.Add("MOUNTED"); Session.MountedPacks!.MountOverlay(Vfs); };
            Session.PacksUnmounted += _ => { Log.Add("UNMOUNTED"); Vfs.UnmountModPacks(); };
            Session.Loaded += _ => Log.Add("LOADED");
            Session.Unloaded += _ => Log.Add("UNLOADED");
            Peer = new ModOfferPeer(offer, 0);
        }

        public IEnumerable<string> Events => Log.Where(l => l.All(char.IsUpper));

        public void Pump()
        {
            for (int idle = 0; idle < 3;)
            {
                bool moved = false;
                while (Peer.TryDequeueOutbound(Now, out byte[] frame)) { Session.HandleFrame(frame, Now); moved = true; }
                Session.Update(Now);
                if (Session.IsPreparing) { System.Threading.Thread.Sleep(2); moved = true; }
                if (Session.Offer.State == ModClientState.AwaitingConsent) { Session.ResolveConsent(ModConsentDecision.AllowOnce); moved = true; }
                while (Session.TryDequeueOutbound(out byte[] frame)) { Peer.HandleFrame(frame, Now); moved = true; }
                Peer.Update(Now);
                Now += 0.05;
                idle = moved || Peer.State == ModPeerState.Sending ? 0 : idle + 1;
            }
        }

        public void AssertNothingMounted()
        {
            Assert.Null(Session.MountedPacks);
            Assert.Empty(Session.MountedPackPaths);
            Assert.Empty(Vfs.MountedModPackPaths);
            foreach (string file in Dir.Files("cache")) ModPackFixture.AssertClosed(file);
        }

        public void Dispose() { Session.Dispose(); Peer.Dispose(); Vfs.Dispose(); Dir.Dispose(); }
    }

    private static byte[] Pack(string name, string body) => ModPackFixture.Zip((name, ModPackFixture.Text(body)));

    [Fact]
    public void ServerGuestWithoutPacksCannotReadLocalDeveloperFiles()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using Rig rig = new(ModAbiExtensionsTests.Imports + """
            (memory (export "memory") 1)
            (data (i32.const 0) "a")
            (func (export "mod_frame") (param f32)
              (if (i32.ne (call $read (i32.const 0) (i32.const 1) (i32.const 8) (i32.const 1)) (i32.const -1)) (then unreachable))
              (if (call $list (i32.const 0) (i32.const 0) (i32.const 8) (i32.const 1)) (then unreachable)))
            """, []);
        rig.Pump();
        Assert.True(rig.Session.Frame(0.01f, rig.Now), string.Join("\n", rig.Log));
        Assert.Empty(rig.Host.Calls);
    }

    [Fact]
    public void OverlayUsesTheSameVerifiedFileAsTheGuestEvenIfCachePathChanges()
    {
        using Rig rig = new(null, [Pack("a.txt", "original")], offThread: true);
        rig.Session.Starting += () =>
        {
            string path = rig.Session.Offer.Plan!.Packs.Single().Path;
            File.Move(path, path + ".old");
            File.WriteAllBytes(path, Pack("a.txt", "replaced"));
        };
        rig.Pump();
        Assert.True(rig.Session.MountedPacks!.TryReadBytes("a.txt", 32, out var bytes));
        Assert.Equal("original", Encoding.UTF8.GetString(bytes));
        Assert.Equal("original", rig.Vfs.ReadText("a.txt"));
        rig.Session.Disconnected();
        rig.AssertNothingMounted();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackAndDevicesReachServerGuestThroughGate(bool sound)
    {
        var writer = new ModCommandWriter();
        writer.DrawDynamicTex(17, 0, 0, 8, 8, 1);
        writer.DrawSubPic(1, 0, 0, 8, 8, 0, 0, 1, 1, 2);
        writer.DrawLine(0, 0, 8, 8, 1, 3);
        string commands = string.Concat(writer.Written.ToArray().Select(b => $"\\{b:x2}"));
        string guest = ModAbiExtensionsTests.Imports + $$"""
            (memory (export "memory") 1)
            (data (i32.const 128) "{{commands}}")
            (func (export "mod_init") (local $t i32)
              ;; Two names "a\né" take four bytes. A short read still returns four.
              (if (i32.ne (call $list (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 3)) (i32.const 4)) (then unreachable))
              (if (i32.ne (i32.load (i32.const 0)) (i32.const 0xc30a61)) (then unreachable))
              (if (i32.ne (call $read (i32.const 0) (i32.const 1) (i32.const 8) (i32.const 4)) (i32.const 5)) (then unreachable))
              (local.set $t (call $create (i32.const 1) (i32.const 1)))
              (drop (call $update (local.get $t) (i32.const 8) (i32.const 4)))
              (call $bind (local.get $t) (i32.const 2))
              (call $capture (i32.const 3))
              (if (i32.ne (call $pcm (i32.const 1) (i32.const 22050) (i32.const 8) (i32.const 4))
                          (i32.const {{(sound ? 1 : 0)}})) (then unreachable)))
            (func (export "mod_frame") (param f32)
              (call $commands (i32.const 128) (i32.const {{writer.Written.Length}}))
              (call $destroy (i32.const 17)))
            """;
        using Rig rig = new(guest, [Pack("a", "hello"), Pack("é", "second")], true, sound ? ["sound"] : []);
        rig.Pump();
        Assert.True(rig.Session.Frame(0.016f, rig.Now), string.Join("\n", rig.Log));
        rig.Session.StopForConnection();
        List<string> expected = ["create 1 1", "update 17 68656C6C", "screen 17 2", "capture 3"];
        if (sound) expected.Add("pcm 1 22050 4");
        expected.AddRange(["texture 17", "subpic 1", "line 3", "screen 0 0", "destroy 17", "capture 0"]);
        Assert.Equal(expected, rig.Host.Calls);
        rig.AssertNothingMounted();
    }

    private static byte[] Bomb() => ModPackFixture.Zip(("gfx/bomb.tga", new byte[8 << 20]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PacksAreMountedBeforeTheModStarts_AndGoneWhenItStops(bool offThread)
    {
        if (!WasmModSandbox.IsAvailable) return;
        using Rig rig = new(AsksInInit, new[] { Pack("gfx/logo", "one"), Pack("gfx/logo", "two") }, offThread);
        string? seenInInit = null;
        rig.Host.OnResolve = () => seenInInit = rig.Session.MountedPacks!.TryReadBytes("gfx/logo", 10, out byte[] data) ? Encoding.UTF8.GetString(data) : "missing";
        rig.Pump();

        Assert.Equal(ModPeerState.Ready, rig.Peer.State);
        Assert.Equal("two", seenInInit);
        Assert.Equal("two", rig.Vfs.ReadText("gfx/logo"));
        Assert.Equal(2, rig.Session.MountedPacks!.MountedPackCount);
        Assert.Equal(rig.Session.LoadedPlan!.Packs.Select(p => p.Path), rig.Session.MountedPackPaths);
        ModPackScope first = rig.Session.MountedPacks;

        rig.Session.LevelChanged();
        rig.AssertNothingMounted();
        Assert.False(first.Exists("gfx/logo"));

        rig.Peer.Reoffer(rig.Now);
        rig.Pump();
        Assert.NotSame(first, rig.Session.MountedPacks);
        Assert.True(rig.Session.MountedPacks!.Exists("gfx/logo"));
        Assert.Equal(new[] { "MOUNTED", "LOADED", "UNMOUNTED", "UNLOADED", "MOUNTED", "LOADED" }, rig.Events);
    }

    public static TheoryData<string> Endings() => new() { "disconnect", "stop", "mods off", "abort", "dispose" };

    [Theory]
    [MemberData(nameof(Endings))]
    public void EveryWayAModEnds_UnmountsItsPacks(string ending)
    {
        if (!WasmModSandbox.IsAvailable) return;
        using Rig rig = new(Quiet, new[] { Pack("a.txt", "a") });
        rig.Pump();
        Assert.NotNull(rig.Session.MountedPacks);
        switch (ending)
        {
            case "disconnect": rig.Session.Disconnected(); break;
            case "stop": rig.Session.StopForConnection(); break;
            case "mods off": rig.Session.SetAllowMods(false); break;
            case "abort": rig.Session.HandleFrame(ModWire.Abort(1, "withdrawn"), rig.Now); break;
            case "dispose": rig.Session.Dispose(); break;
        }
        rig.AssertNothingMounted();
        Assert.Equal(new[] { "MOUNTED", "LOADED", "UNMOUNTED", "UNLOADED" }, rig.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedInitReleasesDevicesAndSignalsUnloadOnce(bool withPack)
    {
        using Rig rig = new(ModAbiExtensionsTests.Imports + """
            (memory (export "memory") 1)
            (func (export "mod_init")
              (call $capture (i32.const 3))
              (call $bind (call $create (i32.const 1) (i32.const 1)) (i32.const 1))
              unreachable)
            (func (export "mod_frame") (param f32))
            """, withPack ? [Pack("file", "a")] : []);
        rig.Pump();
        Assert.Equal(ModDeclineReason.LoadFailed, rig.Peer.DeclineReason);
        Assert.Contains("destroy 17", rig.Host.Calls);
        Assert.Contains("capture 0", rig.Host.Calls);
        Assert.Contains("screen 0 0", rig.Host.Calls);
        Assert.Equal(1, rig.Events.Count(name => name == "UNLOADED"));
        rig.AssertNothingMounted();
    }

    [Fact]
    public void AModThatFaults_OrCannotStart_LeavesNothingMounted()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using (Rig rig = new(Faulty, new[] { Pack("a.txt", "a") }))
        {
            rig.Pump();
            Assert.NotNull(rig.Session.MountedPacks);
            Assert.False(rig.Session.Frame(0.016f, rig.Now));
            Assert.Equal(ModDeclineReason.Faulted, rig.Session.Offer.DeclineReason);
            rig.AssertNothingMounted();
        }
        // Compiles, but has no mod_frame: refused after its packs were mounted.
        using (Rig rig = new("(memory (export \"memory\") 1)", new[] { Pack("a.txt", "a") }))
        {
            rig.Pump();
            Assert.Equal(ModDeclineReason.LoadFailed, rig.Peer.DeclineReason);
            Assert.Equal(new[] { "MOUNTED", "UNMOUNTED", "UNLOADED" }, rig.Events);
            rig.AssertNothingMounted();
        }
        // Refused by the compiler, before anything was mounted.
        using (Rig rig = new("(memory (export \"memory\") 1) (func (export \"mod_frame\") (param f32) i32.add drop)", new[] { Pack("a.txt", "a") }))
        {
            rig.Pump();
            Assert.Equal(ModDeclineReason.LoadFailed, rig.Peer.DeclineReason);
            Assert.Equal(new[] { "UNLOADED" }, rig.Events);
            rig.AssertNothingMounted();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArchiveBomb_IsDeclinedAsLoadFailed_AndTheModNeverRuns(bool offThread)
    {
        if (!WasmModSandbox.IsAvailable) return;
        using Rig rig = new(AsksInInit, new[] { Pack("a.txt", "a"), Bomb() }, offThread);
        bool ran = false;
        rig.Host.OnResolve = () => ran = true;
        rig.Pump();

        Assert.False(ran);
        Assert.Null(rig.Session.Sandbox);
        Assert.Equal(ModClientState.Declined, rig.Session.Offer.State);
        Assert.Equal(ModDeclineReason.LoadFailed, rig.Session.Offer.DeclineReason);
        Assert.Equal(ModDeclineReason.LoadFailed, rig.Peer.DeclineReason);
        Assert.True(rig.Peer.MayPlay);
        Assert.Contains("pack1.pk3", rig.Session.Offer.DeclineText);
        Assert.Contains(rig.Log, l => l.Contains("not started") && l.Contains("the limit is 100:1"));
        Assert.Equal(new[] { "UNLOADED" }, rig.Events);
        rig.AssertNothingMounted();
        Assert.Equal(3, rig.Dir.Files("cache").Count());            // the files are what the server sent: kept, not fetched again
    }

    [Fact]
    public void AnAssetsOnlyMod_MountsItsPacks_AndADamagedCacheFileIsDroppedAndFetchedAgain()
    {
        using Rig rig = new(null, new[] { Pack("a.txt", "a") }, offThread: true);
        rig.Pump();
        Assert.Equal(ModPeerState.Ready, rig.Peer.State);
        Assert.Equal("a", rig.Vfs.ReadText("a.txt"));
        string cached = rig.Session.MountedPackPaths.Single();

        rig.Session.LevelChanged();
        File.WriteAllBytes(cached, Pack("a.txt", "b"));   // same size, so the cache still offers it
        rig.Peer.Reoffer(rig.Now += 10);
        rig.Pump();
        Assert.Equal(ModDeclineReason.LoadFailed, rig.Session.Offer.DeclineReason);
        Assert.False(File.Exists(cached));

        rig.Peer.Reoffer(rig.Now += 10);
        rig.Pump();
        Assert.Equal(ModPeerState.Ready, rig.Peer.State);
        Assert.True(rig.Session.MountedPacks!.Exists("a.txt"));
    }
}
