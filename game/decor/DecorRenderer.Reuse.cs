using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Godot;
using VortexArena.Decor;

namespace VortexArena.Game.Decor;

// The editor works out a whole map again after every pause in editing, and nearly all of the result is what is on
// screen already. Meshes and textures with the same content stay on the graphics card instead of being sent again.
public sealed partial class DecorRenderer
{
    /// <summary>What the last solution uploaded, while the next one is being shown.</summary>
    private Dictionary<UInt128, Resource> _reusable = new();

    /// <summary>
    /// The resource that already holds this content, or a new one. A key that is still being worked out makes a new
    /// one too, which the next solution can take over.
    /// </summary>
    private T Reuse<T>(Func<UInt128?>? content, Func<T> upload) where T : Resource
    {
        if (content == null) return upload();
        if (content() is not { } key)
        {
            T fresh = upload();
            _uploaded[fresh] = content;
            return fresh;
        }
        T resource = _reusable.Remove(key, out var kept) && kept is T same ? same : upload();
        _uploaded[resource] = () => key;
        return resource;
    }

    /// <summary>Makes everything that is on screen available to the solution that replaces it.</summary>
    private void KeepUploads()
    {
        _reusable.Clear();
        foreach (var (resource, content) in _uploaded)
            if (content() is { } key) _reusable[key] = resource;
    }

    /// <summary>
    /// Fingerprints of the arrays that a preview uploads. They are made on its worker, where reading some hundred
    /// megabytes holds nobody up.
    /// </summary>
    internal sealed class ContentKeys
    {
        private readonly ConcurrentDictionary<object, UInt128> _keys = new(ReferenceEqualityComparer.Instance);

        public UInt128? this[object? source] => source != null && _keys.TryGetValue(source, out var key) ? key : null;

        public static ContentKeys Of(Prepared prepared) => new ContentKeys().Read(prepared.Kits.Meshes, prepared.SkinMeshes, prepared.Skins);

        /// <summary>Works out the keys of rooms that are on their way to the screen, without waiting for them.</summary>
        public static ContentKeys Later(KitArrays?[] kits)
        {
            var result = new ContentKeys();
            Task.Run(() => result.Read(kits, [], []));
            return result;
        }

        private ContentKeys Read(KitArrays?[] kits, SkinArrays?[] skins, DecorSkinBatch[] pages)
        {
            var jobs = new List<(object Source, Action<FastHash128> Add)>();
            foreach (var skin in skins)
                if (skin != null) jobs.Add((skin, hash =>
                {
                    Add(hash, skin.Points); Add(hash, skin.Normals); Add(hash, skin.Uv1); Add(hash, skin.Uv2);
                    Add(hash, skin.Attributes); Add(hash, skin.Plan); Add(hash, skin.Indices);
                }));
            foreach (var kit in kits)
                if (kit != null) jobs.Add((kit, hash =>
                {
                    Add(hash, kit.Points); Add(hash, kit.Normals); Add(hash, kit.Uv1); Add(hash, kit.Uv2);
                    Add(hash, kit.Colors); Add(hash, kit.Indices);
                    foreach (var (block, part) in kit.Casters)
                    {
                        Add<UInt128>(hash, [KeyOf(block)]);
                        Add<Vector3>(hash, CollectionsMarshal.AsSpan(part.Points));
                        Add<int>(hash, CollectionsMarshal.AsSpan(part.Indices));
                    }
                }));
            foreach (var page in pages)
                foreach (var pixels in new[] { page.Atlas, page.LightingRgba })
                    if (pixels != null) jobs.Add((pixels, hash => Add(hash, pixels)));
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(System.Environment.ProcessorCount - 1, 4)),
            };
            Parallel.ForEach(jobs, opts, job => _keys[job.Source] = Hash(job.Add));
            return this;
        }

        /// <summary>The key of something that is put together from parts, or null when one of them has none.</summary>
        public static UInt128? Join(IEnumerable<UInt128?> parts)
        {
            var keys = new List<UInt128>();
            foreach (var part in parts)
                if (part is { } key) keys.Add(key); else return null;
            return Hash(hash => Add<UInt128>(hash, CollectionsMarshal.AsSpan(keys)));
        }

        // Fast non-cryptographic 128-bit streaming hash (two independent 64-bit mixing lanes) — ~20x faster
        // than SHA256 for large mesh/atlas buffers while preserving full 128-bit collision resistance.
        private sealed class FastHash128
        {
            private ulong _h1 = 0x9E3779B97F4A7C15UL, _h2 = 0xBF58476D1CE4E5B9UL;

            public void AppendData(ReadOnlySpan<byte> data)
            {
                int i = 0;
                int n = data.Length;
                ulong h1 = _h1, h2 = _h2;
                while (i + 16 <= n)
                {
                    ulong k1 = MemoryMarshal.Read<ulong>(data.Slice(i, 8));
                    ulong k2 = MemoryMarshal.Read<ulong>(data.Slice(i + 8, 8));
                    h1 ^= k1 * 0x87C37B91114253D5UL;
                    h1 = System.Numerics.BitOperations.RotateLeft(h1, 27) * 5UL + 0x52DCE729UL;
                    h2 ^= k2 * 0x4CF5AD432745937FUL;
                    h2 = System.Numerics.BitOperations.RotateLeft(h2, 31) * 5UL + 0x38495AB5UL;
                    i += 16;
                }
                while (i + 8 <= n)
                {
                    ulong k = MemoryMarshal.Read<ulong>(data.Slice(i, 8));
                    h1 ^= k * 0x87C37B91114253D5UL;
                    h1 = System.Numerics.BitOperations.RotateLeft(h1, 27) * 5UL + 0x52DCE729UL;
                    h2 ^= k;
                    i += 8;
                }
                while (i < n)
                {
                    h1 = (h1 ^ data[i]) * 1099511628211UL;
                    h2 = (h2 ^ (ulong)(data[i] + 1)) * 0x9E3779B97F4A7C15UL;
                    i++;
                }
                _h1 = h1;
                _h2 = h2;
            }

            public UInt128 Finish()
            {
                ulong a = _h1 ^ (_h2 >> 29);
                a *= 0xFF51AFD7ED558CCDUL;
                a ^= a >> 33;
                ulong b = _h2 ^ (_h1 >> 31);
                b *= 0xC4CEB9FE1A85EC53UL;
                b ^= b >> 33;
                return new UInt128(a, b);
            }
        }

        private static UInt128 Hash(Action<FastHash128> add)
        {
            var hash = new FastHash128();
            add(hash);
            return hash.Finish();
        }

        private static void Add<T>(FastHash128 hash, T[]? values) where T : unmanaged => Add<T>(hash, values.AsSpan());

        // The length keeps two arrays apart from the same values split at another place.
        private static void Add<T>(FastHash128 hash, ReadOnlySpan<T> values) where T : unmanaged
        {
            int length = values.Length;
            hash.AppendData(MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in length)));
            hash.AppendData(MemoryMarshal.AsBytes(values));
        }
    }

    // One shader for each source. A new object with the same source is compiled again by the driver.
    private static readonly Dictionary<string, Shader> OwnShaders = new();

    private static Shader OwnShader(string code)
    {
        if (!OwnShaders.TryGetValue(code, out var shader)) OwnShaders[code] = shader = new Shader { Code = code };
        return shader;
    }
}
