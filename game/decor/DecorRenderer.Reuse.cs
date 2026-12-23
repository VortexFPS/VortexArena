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
    /// <summary>The content of what is on screen, for resources that nothing changed since their upload.</summary>
    private readonly Dictionary<Resource, Func<UInt128?>> _uploaded = new(ReferenceEqualityComparer.Instance);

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
            var jobs = new List<(object Source, Action<IncrementalHash> Add)>();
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
                    Add<Vector3>(hash, CollectionsMarshal.AsSpan(kit.CasterPoints));
                    Add<int>(hash, CollectionsMarshal.AsSpan(kit.CasterIndices));
                }));
            foreach (var page in pages)
                foreach (var pixels in new[] { page.Atlas, page.LightingRgba })
                    if (pixels != null) jobs.Add((pixels, hash => Add(hash, pixels)));
            Parallel.ForEach(jobs, job => _keys[job.Source] = Hash(job.Add));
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

        private static UInt128 Hash(Action<IncrementalHash> add)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            add(hash);
            return MemoryMarshal.Read<UInt128>(hash.GetHashAndReset());
        }

        private static void Add<T>(IncrementalHash hash, T[]? values) where T : unmanaged => Add<T>(hash, values.AsSpan());

        // The length keeps two arrays apart from the same values split at another place.
        private static void Add<T>(IncrementalHash hash, ReadOnlySpan<T> values) where T : unmanaged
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
