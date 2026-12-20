using System.IO.Compression;
using System.Text;
using VortexArena.Formats.Vfs;
using Xunit;

namespace VortexArena.Tests;

public sealed class VfsParallelPk3Tests
{
    [Fact]
    public void Pk3Mount_ConcurrentReads_StoreAndDeflate_MatchExactly()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"va_pk3par_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string pk3Path = Path.Combine(dir, "test.pk3");
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using (var zip = ZipFile.Open(pk3Path, ZipArchiveMode.Create))
            {
                for (int i = 0; i < 64; i++)
                {
                    string name = i % 2 == 0 ? $"textures/s_{i}.bin" : $"models/d_{i}.bin";
                    var payload = new byte[1024 + i * 137];
                    for (int b = 0; b < payload.Length; b++)
                        payload[b] = (byte)((i * 31 + b * 17) & 0xFF);
                    expected[name] = payload;

                    CompressionLevel level = i % 2 == 0 ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                    ZipArchiveEntry entry = zip.CreateEntry(name, level);
                    using Stream s = entry.Open();
                    s.Write(payload, 0, payload.Length);
                }
            }

            using var vfs = new VirtualFileSystem();
            vfs.Mount(pk3Path);
            string[] keys = expected.Keys.ToArray();

            Parallel.For(0, 12, worker =>
            {
                byte[]? scratch = null;
                for (int iter = 0; iter < 50; iter++)
                {
                    string k = keys[(worker * 7 + iter) % keys.Length];
                    byte[] exp = expected[k];
                    byte[] got = vfs.ReadBytes(k);
                    Assert.Equal(exp, got);

                    int n = vfs.ReadBytesInto(k, ref scratch);
                    Assert.Equal(exp.Length, n);
                    Assert.True(scratch.AsSpan(0, n).SequenceEqual(exp));
                }
            });
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
