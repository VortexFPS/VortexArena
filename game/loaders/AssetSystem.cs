using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Images;
using VortexArena.Formats.Vfs;

namespace VortexArena.Game.Loaders;

/// <summary>
/// The central asset facade: it turns Quake 3 shader names and texture base names into ready-to-use
/// Godot <see cref="Material"/>s and <see cref="Texture2D"/>s, backed by the <see cref="VirtualFileSystem"/>.
///
/// <para>On construction it parses every <c>scripts/*.shader</c> in the mounted gamedirs into a
/// case-insensitive shader dictionary (via <see cref="Q3ShaderParser.ParseFiles"/>); thereafter the BSP
/// loader, model importers, and the HUD all resolve materials through the same instance so a name is
/// compiled once and cached. The public surface is intentionally small and stable — other builders call
/// it and must keep working:</para>
/// <list type="bullet">
///   <item><see cref="ResolveMaterial"/> — name/texture → a never-null Godot material.</item>
///   <item><see cref="LoadTexture"/> — base name → a cached <see cref="Texture2D"/> (TGA/PNG/JPG).</item>
///   <item><see cref="MakeLightmapMaterial"/> — albedo + lightmap → the lightmap-modulate material.</item>
///   <item><see cref="GetShader"/> — name → the parsed <see cref="ShaderDef"/> (for surfaceparm queries).</item>
/// </list>
///
/// <para>Everything here lives on the Godot/render side; the parsed POCOs and the VFS come from the
/// Godot-free <c>VortexArena.Formats</c> library. Conversions between the two are explicit. Materials and
/// textures are cached and shared, so callers must treat returned resources as read-only.</para>
/// </summary>
public sealed class AssetSystem
{
    private readonly VirtualFileSystem _vfs;

    // name (extension-stripped, lower-cased) -> parsed shader. Case-insensitive lookups.
    //
    // Read lock-free from the streamer's worker lanes, which is safe because the dictionary is never MUTATED:
    // ReloadShaders (fs_rescan) parses a whole new one and swaps the reference. `volatile` is what makes that
    // swap publish safely — a worker mid-flight keeps reading the old snapshot, which is still a complete and
    // internally consistent table. Same immutable-snapshot discipline VirtualFileSystem uses for its mounts.
    private volatile IReadOnlyDictionary<string, ShaderDef> _shaders;

    // Caches. Materials are keyed by the *requested* name (so a shader and a bare texture of the same
    // stem share a slot, matching Q3 where the shader shadows the texture). Textures are keyed by the
    // resolved vpath so two names that resolve to the same file share one GPU texture, and deduplicated by
    // content hash via _textureAliases so byte-identical files at distinct vpaths also share one GPU texture.
    private readonly Dictionary<string, Material> _materialCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.Ordinal);
    private readonly TextureAliasRegistry _textureAliases = new();
    private readonly Dictionary<ulong, Texture2D> _texturesById = new();
    private readonly record struct DdsSourceRef(string FullPath, System.Threading.Tasks.TaskCompletionSource<bool> Ready);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ContentDedupKey, DdsSourceRef> _ddsSourcesByContent = new();
    // The texture cache is also written from the streamer's worker lane (WarmTextureOffThread — the menu
    // warm's upload half), so every read/write goes through this gate. Uncontended in the common case; a
    // double-upload race is harmless (last writer wins, the loser is collected), the same reasoning the
    // model/skeletal parse caches already document.
    private readonly object _textureCacheGate = new();
    // Same story for the material cache: the menu warm resolves materials on the streamer's worker lane so the
    // generated-shader compile never lands on a menu frame. `_shaders` itself is immutable after construction,
    // so reading a ShaderDef from a worker needs no gate — only this cache does.
    private readonly object _materialCacheGate = new();

    private Texture2D? _fallbackTexture;       // magenta/black checkerboard
    private Material? _fallbackMaterial;        // unlit material wrapping the checkerboard
    private Texture2D? _whiteTexture;           // 1×1 white ($whiteimage)
    private Texture2D? _blackTexture;           // 1×1 black (missing / all-black _glow or _gloss companion)
    private Texture2D? _flatNormalTexture;      // 1×1 flat tangent-space normal (128,128,255) for inert _norm maps

    // Autosprite deform materials, cached separately from _materialCache: the same shader NAME compiles
    // to a ShaderMaterial with baked CUSTOM0/1 semantics on the model path but keeps the plain
    // billboard fallback on the ordinary (BSP) path. A null entry caches "not an autosprite shader".
    private readonly Dictionary<string, ShaderMaterial?> _autospriteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _autospriteCacheGate = new();

    // Shared static single-frame MD3 ArrayMesh cache: pickups, world weapons, rockets, grenades, gibs, and
    // static props reuse one GPU ArrayMesh per (Md3Data, SkinFile?, frame, variant) instead of converting
    // vertices and uploading a fresh GPU vertex buffer on every entity spawn or snapshot-1 burst.
    private readonly record struct StaticMd3Key(object Md3, object? Skin, int Frame, bool WithAutosprite);
    private readonly Dictionary<StaticMd3Key, ArrayMesh> _staticMd3MeshCache = new();
    private readonly object _staticMd3MeshGate = new();

    internal ArrayMesh GetOrBuildStaticMd3Mesh(object md3, object? skin, int frame, bool withAutosprite, Func<ArrayMesh> build)
    {
        int generation = _assetGeneration;
        var key = new StaticMd3Key(md3, skin, frame, withAutosprite);
        lock (_staticMd3MeshGate)
        {
            if (_staticMd3MeshCache.TryGetValue(key, out ArrayMesh? cached) && GodotObject.IsInstanceValid(cached))
                return cached;
        }
        ArrayMesh built = build();
        Models.IqmBuilder.MarkShared(built);
        lock (_staticMd3MeshGate)
        {
            if (_staticMd3MeshCache.TryGetValue(key, out ArrayMesh? raced) && GodotObject.IsInstanceValid(raced))
                return raced;
            if (generation == _assetGeneration) _staticMd3MeshCache[key] = built;
        }
        return built;
    }

    /// <summary>
    /// Build the facade over <paramref name="vfs"/>: load and parse every <c>scripts/*.shader</c> into
    /// the shader dictionary. The VFS must already have its gamedirs mounted.
    /// </summary>
    public AssetSystem(VirtualFileSystem vfs)
    {
        _vfs = vfs ?? throw new ArgumentNullException(nameof(vfs));
        _shaders = LoadShaders(vfs);
    }

    /// <summary>
    /// Set by a legacy session on its own asset system: Quake 3 shaders are turned into materials by
    /// DarkPlaces' rules and arithmetic (<see cref="DpSurfaceShader"/>) instead of the native compiler's, and
    /// the level's unlightmapped surfaces keep their vertex colours. False for the native game.
    /// </summary>
    public bool DarkPlacesRules { get; set; }

    // Godot 4.6's dummy texture storage allocates resource IDs on the calling thread,
    // even in safe render-thread mode. Its slot table is not thread-safe. Check once
    // here so map-loading workers never have to query the display or render server.
    internal bool UsesDummyTextureStorage { get; } =
        DisplayServer.GetName() == "headless" && RenderingServer.GetRenderingDevice() is null;
    internal bool SupportsParallelTextureUploads => !VortexArena.Common.HostThreads.Single && !UsesDummyTextureStorage;

    /// <summary>The virtual filesystem this facade reads assets from.</summary>
    public VirtualFileSystem Vfs => _vfs;

    /// <summary>Number of shaders parsed at construction (diagnostics).</summary>
    public int ShaderCount => _shaders.Count;

    /// <summary>
    /// Every parsed shader name, for the editor's shader browser. The keys are the shader paths as the
    /// <c>.shader</c> files declare them, which is exactly what a face's <c>Material</c> holds.
    /// </summary>
    public IEnumerable<string> ShaderNames() => _shaders.Keys;

    // Background workers decode outside cache locks. Ignore results from an earlier overlay.
    private volatile int _assetGeneration;

    internal void InvalidateModAssets(bool shadersChanged)
    {
        // Most packs contain no shader scripts. In that case only the derived materials need rebuilding.
        if (shadersChanged) _shaders = LoadShaders(_vfs);
        _assetGeneration++;
        lock (_reflectCubes) _reflectCubes.Clear();
        LoadImageCache?.Clear();
        EndWorldTextureImageCache();
        ClearShaderCaches(dropModTextures: true);
    }

    /// <summary>
    /// Re-parse every <c>scripts/*.shader</c> off the CURRENT search path and swap the table in — the
    /// <c>fs_rescan</c> half that makes a newly mounted pack's shaders take effect (most map packs ship one).
    /// The derived caches go with it: a material or autosprite compiled from the old table has to be rebuilt,
    /// and a texture that resolved to nothing may now resolve.
    ///
    /// <para>Already-built materials held by the live scene are NOT reached by this and keep rendering as they
    /// are — clearing a cache only decides what the NEXT request builds. That is the same line
    /// <see cref="VirtualFileSystem.Rescan"/> draws, and the reason a rescan is not a substitute for a map
    /// reload when the goal is to restyle what is already on screen.</para>
    /// </summary>
    private int _contentGeneration;

    /// <summary>Monotonically incremented whenever <see cref="ReloadShaders"/> refreshes the mounted content.</summary>
    public int ContentGeneration => System.Threading.Volatile.Read(ref _contentGeneration);

    public void ReloadShaders()
    {
        _shaders = LoadShaders(_vfs);
        ClearShaderCaches(dropModTextures: false);
    }

    private void ClearShaderCaches(bool dropModTextures)
    {
        lock (_materialCacheGate)
            _materialCache.Clear();
        lock (_autospriteCacheGate)
            _autospriteCache.Clear();
        lock (_staticMd3MeshGate)
            _staticMd3MeshCache.Clear();
        _modelSkinCache = new System.Collections.Concurrent.ConcurrentDictionary<string, SkinFile?>(StringComparer.Ordinal);

        // Textures are dropped SELECTIVELY: a null entry is a cached "this file does not exist", which a new
        // pack may have just made false. A live entry is a GPU texture the running scene is sharing — evicting
        // it would re-decode and re-upload the whole working set on the next frame that touches it, for no
        // gain, since the bytes behind a texture that still resolves the same way have not changed.
        lock (_textureCacheGate)
        {
            if (dropModTextures)
            {
                foreach (string path in _textureContentFlags.Keys)
                    if (!_vfs.BaseExists(path)) _textureContentFlags.TryRemove(path, out _);
            }
            var misses = new List<string>();
            foreach (var kv in _textureCache)
            {
                if (kv.Value is null || (dropModTextures && !_vfs.BaseExists(kv.Key)))
                    misses.Add(kv.Key);
            }
            foreach (string key in misses)
            {
                if (_textureCache.Remove(key, out _))
                {
                    if (_textureAliases.Remove(key, out ulong removedId, out bool isLast) && isLast)
                        _texturesById.Remove(removedId);
                }
            }
        }

        ClearPredecodedImages();
        // Publish the incremented generation AFTER all caches are refreshed so concurrent off-thread builders
        // (such as MenuStage.Prepare) never tag pre-reload data with the post-reload generation.
        System.Threading.Interlocked.Increment(ref _contentGeneration);
    }

    // -------------------------------------------------------------------------------------------------
    //  Trimming (a level change: the last level's walls give up their video memory)
    // -------------------------------------------------------------------------------------------------

    // The materials and textures asked for on a thread while its WorldScope was set: what a level's walls are
    // made of, as against what its models wear.
    [ThreadStatic] private static bool t_worldScope;
    private readonly VortexArena.Common.Diagnostics.WorldResourceScope _worldScope = new();

    /// <summary>Set by an owner, on its own thread, around the building of a level's own geometry (the world
    /// and its doors): the materials and textures asked for meanwhile are the ones the Forget methods may
    /// forget once nothing uses them.</summary>
    public static bool WorldScope
    {
        get => t_worldScope;
        set => t_worldScope = value;
    }

    /// <summary>True once a level other than the last one has begun loading, until <see cref="EndLevelTrim"/>:
    /// the caches then hold walls that only an earlier level used.</summary>
    public bool LevelTrimDue => _worldScope.LevelTrimDue;

    /// <summary>Call as a level starts loading, before anything asks for its textures. Everything asked for by its
    /// geometry from here on belongs to it and is kept by the Forget methods. Frame thread.</summary>
    public void BeginLevel(string name) => _worldScope.BeginLevel(name);

    /// <summary>Call after the Forget methods have run for the level begun last.</summary>
    public void EndLevelTrim() => _worldScope.EndLevelTrim();

    /// <summary>Marks textures as asked for by a level's own geometry, for a caller that loads them on worker
    /// threads, where <see cref="WorldScope"/> is not set. Any thread.</summary>
    public void TagWorldTextures(IEnumerable<string> baseNames)
    {
        foreach (string name in baseNames)
            if (!string.IsNullOrEmpty(name) && name[0] != '$' && _vfs.ResolveImage(name) is { } vpath)
                TagWorldTexture(vpath);
    }

    private void TagWorldTexture(string vpath) => _worldScope.TagTexture(vpath);

    /// <summary>
    /// Forgets every cached material of a level's own geometry (<see cref="WorldScope"/>) that nothing but
    /// this cache still refers to - no mesh surface, no instance override. After a level change that is the
    /// last level's walls (the meshes that used them are freed) and nothing the new level has built. Model
    /// materials are left alone: a weapon nobody holds at this moment is unreferenced too, and forgetting it
    /// would mean decoding its textures again on the frame it is next seen. Unreferenced world materials are
    /// disposed immediately so their texture references drop before <see cref="ForgetUnreferencedTextures"/>.
    /// Returns how many were forgotten. Frame thread.
    /// </summary>
    public int ForgetUnreferencedMaterials()
    {
        int forgotten = 0;
        var names = new List<string>();
        var dropped = new List<Material>();
        lock (_materialCacheGate)
        {
            foreach (var kv in _materialCache)
                if (_worldScope.IsStaleWorldMaterial(kv.Key)
                    && (!GodotObject.IsInstanceValid(kv.Value) || kv.Value.GetReferenceCount() <= 1))
                    names.Add(kv.Key);
            foreach (string name in names)
                if (_materialCache.Remove(name, out Material? mat))
                    dropped.Add(mat);
            _worldScope.ForgetMaterials(names);
            forgotten += names.Count;
        }
        // Autosprite materials are only worn by models. The native game keeps those (see above).
        if (!_worldScope.HasLevelScope)
        {
            names.Clear();
            lock (_autospriteCacheGate)
            {
                foreach (var kv in _autospriteCache)
                    if (kv.Value is { } material && (!GodotObject.IsInstanceValid(material) || material.GetReferenceCount() <= 1))
                        names.Add(kv.Key);
                foreach (string name in names)
                    if (_autospriteCache.Remove(name, out ShaderMaterial? mat) && mat is not null)
                        dropped.Add(mat);
                forgotten += names.Count;
            }
        }
        // Dispose unreferenced world materials deterministically now so their native Ref<Texture2D> holds drop
        // immediately before ForgetUnreferencedTextures() runs (rather than waiting for finalizers under
        // SustainedLowLatency GC).
        for (int i = 0; i < dropped.Count; i++)
        {
            Material mat = dropped[i];
            if (!GodotObject.IsInstanceValid(mat))
                continue;
            VortexArena.Game.Client.ViewModelRenderFx.ForgetMaterial(mat);
            VortexArena.Game.Client.MuzzleFlashModel.ForgetMaterial(mat);
            if (mat.GetReferenceCount() <= 1)
                mat.Dispose();
        }
        return forgotten;
    }

    /// <summary>
    /// The same for the textures a level's own geometry asked for, and reflection cube maps: forgets each one that
    /// only this cache refers to (no material holds it) and disposes its unreferenced GPU resource immediately.
    /// Call it after <see cref="ForgetUnreferencedMaterials"/>. Returns how many, and the estimated video memory
    /// they held. Frame thread.
    /// </summary>
    public (int Count, long Bytes) ForgetUnreferencedTextures()
    {
        int forgotten = 0;
        long bytes = 0;
        var names = new List<string>();
        var dropped = new List<Resource>();
        lock (_textureCacheGate)
        {
            foreach (var kv in _textureCache)
            {
                if (kv.Value is not Texture2D texture)
                    continue;   // a remembered miss stays one
                if (!GodotObject.IsInstanceValid(texture))
                {
                    names.Add(kv.Key);
                    continue;
                }
                if (IsSharedSingleton(texture))
                    continue;
                if (texture.GetReferenceCount() > 1)
                    continue;
                if (!_worldScope.TryTakeStaleWorldTexture(kv.Key))
                    continue;   // the current level's, a model's, or the HUD's: kept
                names.Add(kv.Key);
            }
            foreach (string name in names)
            {
                if (!_textureCache.Remove(name, out Texture2D? tex) || tex is null)
                    continue;
                bool dispose = true;
                if (_textureAliases.Remove(name, out ulong removedId, out bool isLast))
                {
                    if (!isLast)
                        dispose = false;
                    else
                        _texturesById.Remove(removedId);
                }
                if (dispose && !IsSharedSingleton(tex))
                {
                    if (GodotObject.IsInstanceValid(tex))
                    {
                        bytes += EstimateTextureBytes(tex, out _);
                        lock (_texMetaGate)
                            _texMeta.Remove(tex.GetInstanceId());
                        dropped.Add(tex);
                    }
                    forgotten++;
                }
            }
        }
        names.Clear();
        lock (_reflectCubes)
        {
            foreach (var kv in _reflectCubes)
                if (kv.Value is { } cube && !IsLevelCube(kv.Key)
                    && (!GodotObject.IsInstanceValid(cube) || cube.GetReferenceCount() <= 1))
                    names.Add(kv.Key);
            foreach (string name in names)
                if (_reflectCubes.Remove(name, out Cubemap? cube) && cube is not null)
                    dropped.Add(cube);
            forgotten += names.Count;
        }
        for (int i = 0; i < dropped.Count; i++)
        {
            Resource r = dropped[i];
            if (GodotObject.IsInstanceValid(r) && r.GetReferenceCount() <= 1)
                r.Dispose();
        }
        return (forgotten, bytes);
    }

    /// <summary>
    /// Evict and dispose standalone cached <see cref="Texture2D"/> entries whose pixel data has already been
    /// packed into <see cref="WorldMegaBatch"/> <see cref="Texture2DArray"/> buckets and that have zero
    /// remaining live material references (<c>GetReferenceCount() &lt;= 1</c>). Eliminates the duplicate
    /// standalone GPU copy alongside the mega-batch arrays with zero visual change and zero load-time cost.
    /// Any texture still referenced by a fallback surface, brush submodel, prop, weapon, player, or HUD has
    /// refcount &gt;= 2 and stays resident untouched. Frame thread.
    /// </summary>
    public (int Count, long Bytes) ForgetUnreferencedAbsorbedTextures(IReadOnlySet<ulong>? absorbedTextureIds)
    {
        if (absorbedTextureIds is null || absorbedTextureIds.Count == 0)
            return (0, 0);

        int forgotten = 0;
        long bytes = 0;
        var names = new List<string>();
        var dropped = new List<Texture2D>();
        lock (_textureCacheGate)
        {
            foreach (var kv in _textureCache)
            {
                if (kv.Value is not Texture2D texture)
                    continue;
                if (!GodotObject.IsInstanceValid(texture))
                {
                    names.Add(kv.Key);
                    continue;
                }
                if (IsSharedSingleton(texture))
                    continue;
                ulong id = texture.GetInstanceId();
                if (!absorbedTextureIds.Contains(id))
                    continue;
                if (texture.GetReferenceCount() > 1)
                    continue;
                names.Add(kv.Key);
            }

            foreach (string name in names)
            {
                if (!_textureCache.Remove(name, out Texture2D? tex) || tex is null)
                    continue;
                _worldScope.UntagTexture(name);
                bool dispose = true;
                if (_textureAliases.Remove(name, out ulong removedId, out bool isLast))
                {
                    if (!isLast)
                        dispose = false;
                    else
                        _texturesById.Remove(removedId);
                }
                if (dispose && !IsSharedSingleton(tex))
                {
                    if (GodotObject.IsInstanceValid(tex))
                    {
                        bytes += EstimateTextureBytes(tex, out _);
                        lock (_texMetaGate)
                            _texMeta.Remove(tex.GetInstanceId());
                        dropped.Add(tex);
                    }
                    forgotten++;
                }
            }
        }

        for (int i = 0; i < dropped.Count; i++)
        {
            Texture2D t = dropped[i];
            if (GodotObject.IsInstanceValid(t) && t.GetReferenceCount() <= 1)
                t.Dispose();
        }
        return (forgotten, bytes);
    }

    private bool IsLevelCube(string name) => _worldScope.IsActiveLevelCube(name);

    /// <summary>
    /// Empties every cache and adds what was in them to <paramref name="into"/>, for the owner of a private asset
    /// system that is about to free it all. Never call this on the shared one: other scenes use its resources.
    /// Shaders are not included, because they are kept for the life of the process. Frame thread, with nothing else
    /// using this instance.
    /// </summary>
    internal void ReleaseResources(ICollection<Resource> into)
    {
        void Take(Resource? r) { if (r is not null) into.Add(r); }
        lock (_materialCacheGate)
        {
            foreach (Material m in _materialCache.Values)
            {
                VortexArena.Game.Client.ViewModelRenderFx.ForgetMaterial(m, into);
                VortexArena.Game.Client.MuzzleFlashModel.ForgetMaterial(m, into);
                Take(m);
            }
            _materialCache.Clear();
        }
        lock (_autospriteCacheGate)
        {
            foreach (ShaderMaterial? m in _autospriteCache.Values)
            {
                if (m is not null)
                {
                    VortexArena.Game.Client.ViewModelRenderFx.ForgetMaterial(m, into);
                    VortexArena.Game.Client.MuzzleFlashModel.ForgetMaterial(m, into);
                }
                Take(m);
            }
            _autospriteCache.Clear();
        }
        lock (_staticMd3MeshGate)
        {
            foreach (ArrayMesh m in _staticMd3MeshCache.Values)
            {
                if (!GodotObject.IsInstanceValid(m)) continue;
                Models.IqmBuilder.UnmarkShared(m);
                Take(m);
            }
            _staticMd3MeshCache.Clear();
        }
        lock (_textureCacheGate)
        {
            foreach (Texture2D? t in _textureCache.Values)
            {
                if (t is null || !GodotObject.IsInstanceValid(t)) continue;
                lock (_texMetaGate) _texMeta.Remove(t.GetInstanceId());
                Take(t);
            }
            _textureCache.Clear();
            _textureAliases.Clear();
            _texturesById.Clear();
            _ddsSourcesByContent.Clear();
        }
        lock (_reflectCubes)
        {
            foreach (Cubemap? c in _reflectCubes.Values) Take(c);
            _reflectCubes.Clear();
        }
        _worldScope.Clear();
        Take(_defaultReflectCube);
        Take(_whiteCube);
        Take(_fallbackMaterial);
        Take(_fallbackTexture);
        Take(_whiteTexture);
        Take(_blackTexture);
        Take(_flatNormalTexture);
        (_defaultReflectCube, _defaultReflectCubeTried, _whiteCube) = (null, false, null);
        (_fallbackMaterial, _fallbackTexture, _whiteTexture, _blackTexture, _flatNormalTexture) = (null, null, null, null, null);
        ClearPredecodedImages();
    }

    // -------------------------------------------------------------------------------------------------
    //  VRAM census (`r_vram_census`, perf 2026-08-02)
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Inventory the resident texture cache: estimated GPU bytes per <see cref="TexCategory"/>
    /// plus the top offenders by size. Built to answer "where do 3.4 GB go?" with names instead of guesses —
    /// the 2026-08-02 re-measure showed <c>gl_texturecompression 1</c> moving total VRAM by ~0 (3459→3491 MB)
    /// even though the compressor demonstrably ran, so the bulk must live outside the compressible classes.
    /// Estimation: format bits-per-pixel × W×H, ×4/3 when mipmapped — close enough to rank, not exact
    /// (the driver pads). Godot's own <c>vram</c> counter additionally includes mesh/render-target buffers,
    /// so census-total &lt; monitor-total is expected; the DELTA is the non-texture share.
    /// </summary>
    public string VramCensus(int top = 25)
    {
        var perCat = new Dictionary<TexCategory, (long Bytes, int Count)>();
        var rows = new List<(string Path, long Bytes, string Fmt)>();
        var seenIds = new HashSet<ulong>();
        long total = 0;
        int dedupedAliases;
        lock (_textureCacheGate)
        {
            dedupedAliases = _textureAliases.DeduplicatedAliasCount;
            foreach (var kv in _textureCache)
            {
                if (kv.Value is not Texture2D t || !GodotObject.IsInstanceValid(t))
                    continue;
                if (!seenIds.Add(t.GetInstanceId()))
                    continue;
                long bytes = EstimateTextureBytes(t, out string fmt);
                total += bytes;
                var cat = TextureCategories.Classify(kv.Key);
                perCat.TryGetValue(cat, out (long Bytes, int Count) agg);
                perCat[cat] = (agg.Bytes + bytes, agg.Count + 1);
                rows.Add((kv.Key, bytes, fmt));
            }
        }

        rows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        var sb = new System.Text.StringBuilder();
        string aliasNote = dedupedAliases > 0 ? $", {dedupedAliases} deduped aliases" : "";
        sb.AppendLine($"[vram census] {rows.Count} resident textures{aliasNote}, est {total / (1024.0 * 1024.0):F0} MB "
            + "(textures only; Godot's vram monitor adds mesh/render-target buffers)");
        // The engine's own totals, whoever holds the resource: what the list below does not explain is held elsewhere.
        const double mb = 1024.0 * 1024.0;
        sb.AppendLine($"  engine: textures {Performance.GetMonitor(Performance.Monitor.RenderTextureMemUsed) / mb:F0} MB, "
            + $"buffers {Performance.GetMonitor(Performance.Monitor.RenderBufferMemUsed) / mb:F0} MB, "
            + $"all {Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed) / mb:F0} MB; "
            + $"{Performance.GetMonitor(Performance.Monitor.ObjectResourceCount):F0} resources, {Performance.GetMonitor(Performance.Monitor.ObjectNodeCount):F0} nodes");
        sb.AppendLine($"  {CompressionStats()}");
        foreach (var kv in perCat.OrderByDescending(k => k.Value.Bytes))
            sb.AppendLine($"  {kv.Key,-16} {kv.Value.Bytes / (1024.0 * 1024.0),8:F1} MB in {kv.Value.Count} textures");
        sb.AppendLine($"  top {Math.Min(top, rows.Count)}:");
        foreach ((string path, long bytes, string fmt) in rows.Take(top))
            sb.AppendLine($"    {bytes / (1024.0 * 1024.0),7:F1} MB  {fmt,-12} {path}");
        return sb.ToString();
    }

    /// <summary>
    /// One line for a memory report: the resident textures' estimated GPU bytes grouped by the first
    /// <paramref name="depth"/> directories of their path (the texture cache directory's own prefix dropped),
    /// largest first. A diagnostic, like <see cref="VramCensus"/>; it changes nothing.
    /// </summary>
    public string TextureGroups(int depth = 2, int top = 14)
    {
        var groups = new Dictionary<string, (long Bytes, int Count)>(StringComparer.Ordinal);
        long total = 0;
        int count = 0;
        string cachePrefix = Formats.Vfs.VirtualFileSystem.DdsCacheDir + "/";
        var seenIds = new HashSet<ulong>();
        lock (_textureCacheGate)
        {
            foreach (var kv in _textureCache)
            {
                if (kv.Value is not Texture2D t || !GodotObject.IsInstanceValid(t))
                    continue;
                if (!seenIds.Add(t.GetInstanceId()))
                    continue;
                long bytes = EstimateTextureBytes(t, out _);
                string path = kv.Key.StartsWith(cachePrefix, StringComparison.OrdinalIgnoreCase) ? kv.Key[cachePrefix.Length..] : kv.Key;
                int cut = -1;
                for (int i = 0; i < depth; i++)
                {
                    int next = path.IndexOf('/', cut + 1);
                    if (next < 0) break;
                    cut = next;
                }
                string group = cut > 0 ? path[..cut] : "(root)";
                groups.TryGetValue(group, out (long Bytes, int Count) agg);
                groups[group] = (agg.Bytes + bytes, agg.Count + 1);
                total += bytes;
                count++;
            }
        }
        var sb = new System.Text.StringBuilder();
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"textures resident {count}, est {total / (1024.0 * 1024.0):F0} MB:");
        foreach (var kv in groups.OrderByDescending(k => k.Value.Bytes).Take(top))
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" {kv.Key} {kv.Value.Bytes / (1024.0 * 1024.0):F0} MB x{kv.Value.Count};");
        return sb.ToString();
    }

    /// <summary>
    /// Estimated GPU bytes for a cached texture (format bpp × pixels, ×4/3 for mips).
    ///
    /// <para>Reads format and mip-ness from <see cref="_texMeta"/> — recorded at upload — rather than from the
    /// texture itself. <c>Texture2D.GetImage()</c> would answer both questions directly, but it is a
    /// <c>texture_2d_get</c> on the RenderingServer: under a THREADED renderer that blocks the main thread
    /// until the render thread drains, and Godot logs "causing RenderingServer synchronizations on every
    /// frame" once per texture, so a 25-row census printed 25 warnings and stalled as many times.
    /// <c>GetWidth</c>/<c>GetHeight</c> stay — those are cached on the Texture2D and never reach the server.</para>
    /// </summary>
    private static long EstimateTextureBytes(Texture2D t, out string fmt)
    {
        long w = t.GetWidth(), h = t.GetHeight();
        TexMeta meta;
        bool known;
        lock (_texMetaGate)
            known = _texMeta.TryGetValue(t.GetInstanceId(), out meta);

        // Unknown means a texture that did not come from UploadImage (an engine singleton, a Godot-side
        // resource). Assume the uncompressed worst case exactly as this did before, and mark the row `?` so a
        // guessed size is never read as a measured one.
        fmt = known ? meta.Format.ToString().ToLowerInvariant() : "rgba8?";
        bool mips = !known || meta.Mipmaps;
        double bpp = known ? BitsPerPixel(meta.Format) : 32;

        long bytes = (long)(w * h * bpp / 8.0);
        return mips ? bytes * 4 / 3 : bytes;
    }

    /// <summary>Bits per pixel of a GPU image format; the BC classes are their block size spread over the
    /// block's pixels. Close enough to rank, not exact — the driver pads.</summary>
    private static double BitsPerPixel(Image.Format f) => f switch
    {
        Image.Format.Dxt1 => 4,                            // BC1
        Image.Format.Dxt3 or Image.Format.Dxt5 => 8,       // BC2/BC3
        Image.Format.RgtcR => 4,                           // BC4
        Image.Format.RgtcRg => 8,                          // BC5
        Image.Format.BptcRgba => 8,                        // BC7
        Image.Format.BptcRgbf or Image.Format.BptcRgbfu => 8,
        Image.Format.Rgb8 => 24,
        Image.Format.L8 or Image.Format.R8 => 8,
        Image.Format.La8 or Image.Format.Rg8 => 16,
        Image.Format.Rf => 32,
        Image.Format.Rgbaf => 128,
        Image.Format.Rgbah => 64,
        _ => 32,                                           // uncompressed RGBA8 and anything unlisted
    };

    // -------------------------------------------------------------------------------------------------
    //  Shader dictionary
    // -------------------------------------------------------------------------------------------------

    private static IReadOnlyDictionary<string, ShaderDef> LoadShaders(VirtualFileSystem vfs)
    {
        // Enumerate every scripts/*.shader in sorted order (first definition wins). Read and parse all
        // scripts in parallel across CPU cores (VFS pk3 reads are lock-free), then merge in exact sorted
        // order so precedence is 100% deterministic.
        var paths = SortedShaderPaths(vfs);
        var texts = new string[paths.Count];
        int loadedScripts = 0;
        if (paths.Count >= 8)
        {
            System.Threading.Tasks.Parallel.For(0, paths.Count, i =>
            {
                try
                {
                    texts[i] = vfs.ReadText(paths[i]);
                    System.Threading.Interlocked.Increment(ref loadedScripts);
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"[AssetSystem] failed to read shader script '{paths[i]}': {ex.Message}");
                    texts[i] = string.Empty;
                }
            });
        }
        else
        {
            for (int i = 0; i < paths.Count; i++)
            {
                try
                {
                    texts[i] = vfs.ReadText(paths[i]);
                    loadedScripts++;
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"[AssetSystem] failed to read shader script '{paths[i]}': {ex.Message}");
                    texts[i] = string.Empty;
                }
            }
        }

        IReadOnlyDictionary<string, ShaderDef> dict;
        try
        {
            int firstMod = paths.FindIndex(vfs.IsModPackFile);
            if (firstMod < 0) dict = Q3ShaderParser.ParseFiles(texts);
            else
            {
                var merged = new Dictionary<string, ShaderDef>(Q3ShaderParser.ParseFiles(texts.Take(firstMod)), StringComparer.OrdinalIgnoreCase);
                foreach (var (name, shader) in Q3ShaderParser.ParseFiles(texts.Skip(firstMod)))
                    if (!vfs.HasBaseImage(name)) merged.TryAdd(name, shader);
                dict = merged;
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] shader parse failed: {ex.Message}");
            dict = new Dictionary<string, ShaderDef>(StringComparer.OrdinalIgnoreCase);
        }

        GD.Print($"[AssetSystem] loaded {dict.Count} shaders from {loadedScripts} scripts.");
        return dict;
    }

    private static List<string> SortedShaderPaths(VirtualFileSystem vfs)
    {
        // Sort by name so precedence is deterministic across runs (Find()'s mount-union order is stable
        // but name-sorting matches how a player would expect scripts/ to be read).
        var list = new List<string>();
        foreach (string p in vfs.Find("scripts/", "shader"))
            list.Add(p);
        // The first definition of a shader wins, so a mod pack's scripts go last whatever they are called.
        return list.OrderBy(vfs.IsModPackFile).ThenBy(p => p, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Look up the parsed <see cref="ShaderDef"/> for <paramref name="name"/> (extension stripped,
    /// case-insensitive), or null if there is no shader by that name. Builders use this to read a
    /// surface's <c>surfaceparm</c>s without compiling a material.
    /// </summary>
    public ShaderDef? GetShader(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        string key = StripShaderExtension(name);
        return _shaders.TryGetValue(key, out ShaderDef? def) ? def : null;
    }

    /// <summary>Resolve a shader name straight to its <see cref="SurfaceFlags.SurfaceInfo"/> (solid if unknown).</summary>
    public SurfaceFlags.SurfaceInfo GetSurfaceInfo(string name) => SurfaceFlags.Resolve(GetShader(name));

    // -------------------------------------------------------------------------------------------------
    //  Material resolution
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Resolve <paramref name="nameOrTexture"/> to a Godot <see cref="Material"/>. If a shader of that
    /// name exists it is compiled (<see cref="ShaderCompiler"/>); otherwise a plain
    /// <see cref="StandardMaterial3D"/> is built from the texture of that name, wiring the
    /// <c>_norm</c>/<c>_gloss</c>/<c>_glow</c> channel-suffix companions when present. The result is
    /// cached by name and is <b>never null</b> — if nothing resolves, a magenta checkerboard fallback is
    /// returned so a missing asset is loud but non-fatal.
    /// </summary>
    public Material ResolveMaterial(string nameOrTexture) => ResolveMaterial(nameOrTexture, forModel: false);

    private volatile System.Collections.Concurrent.ConcurrentDictionary<string, SkinFile?> _modelSkinCache =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Load and parse the model's <c>_N.skin</c> sidecar (e.g. <c>player.iqm_0.skin</c>): per-mesh material
    /// overrides for the requested skin variant. Returns null when there is no matching skin file.
    /// Cached per (normalized modelKey, skinIndex) so entity spawns never re-read PK3 text on the main thread;
    /// rotated atomically on <see cref="ReloadShaders"/> and never caches transient read/parse exceptions.
    /// </summary>
    internal SkinFile? LoadModelSkin(string modelKey, int skinIndex)
    {
        // DP convention: "<modelname>_<index>.skin" (the index after the full filename, including extension).
        string sidecar = $"{AssetPaths.Normalize(modelKey)}_{skinIndex}.skin";
        var cache = _modelSkinCache;
        if (cache.TryGetValue(sidecar, out SkinFile? cached))
            return cached;

        SkinFile? parsed = null;
        if (_vfs.Exists(sidecar))
        {
            try
            {
                parsed = SkinFile.Parse(_vfs.ReadText(sidecar));
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[AssetSystem] skin '{sidecar}' failed: {ex.Message}");
                return null;
            }
        }
        cache.TryAdd(sidecar, parsed);
        return parsed;
    }

    /// <summary>
    /// Resolve a material for MODEL geometry (players, weapons, items, gibs, props) rather than world
    /// surfaces. Identical to <see cref="ResolveMaterial(string)"/> except that the plain-texture fallback
    /// compiles to <see cref="PlayerSkinShader"/> instead of a <see cref="StandardMaterial3D"/>.
    ///
    /// <para><b>Why models need their own entry point (F1-B).</b> DarkPlaces lights every model from the BSP
    /// light grid. In this port only the skin shader can sample that grid, and the skin shader was only built
    /// for skins carrying <c>_shirt</c>/<c>_pants</c>/<c>_reflect</c> companions — which player models have and
    /// a health pickup does not. So before this, an item on the floor could not be grid-lit no matter what the
    /// renderer pushed at it: its material had nowhere to put the light. Routing model geometry here gives
    /// every model a material that <i>can</i> be grid-lit; whether it <i>is</i> stays a per-instance decision
    /// (<c>grid_lit</c>).</para>
    ///
    /// <para>World surfaces deliberately keep the old path: they are lit by their baked lightmap through
    /// <see cref="LightmapShader"/>, and a non-lightmapped world face has no reason to grow a model shader.
    /// Q3-shader-driven materials (blendFunc, tcMod, animmap) also still compile through
    /// <see cref="ShaderCompiler"/> in both modes — those carry render state a skin material cannot express.</para>
    /// </summary>
    public Material ResolveModelMaterial(string nameOrTexture) => ResolveMaterial(nameOrTexture, forModel: true);

    private Material ResolveMaterial(string nameOrTexture, bool forModel)
    {
        if (string.IsNullOrEmpty(nameOrTexture))
            return FallbackMaterial();

        string key = StripShaderExtension(nameOrTexture);
        // Model and world resolutions of the same name can differ (see ResolveModelMaterial), so they cannot
        // share a cache slot. The suffix keeps one dictionary rather than two parallel ones + two gates; the
        // leading space makes it unambiguous against a real asset name. Only the CACHE key carries it - every
        // lookup below (the shader table, the texture loads) uses the clean name.
        string cacheKey = forModel ? key + " model" : key;
        // A material the level's own geometry asked for (see ForgetUnreferencedMaterials).
        if (t_worldScope)
            _worldScope.TagMaterial(cacheKey);
        lock (_materialCacheGate)
            if (_materialCache.TryGetValue(cacheKey, out Material? cached))
                return cached;

        int generation = _assetGeneration;
        Material result;
        try
        {
            // Compile OUTSIDE the lock so a slow shader build never blocks another material's lookup.
            if (_shaders.TryGetValue(key, out ShaderDef? def))
            {
                result = ShaderCompiler.Compile(def, this, forModel) ?? BuildPlainMaterial(key, forModel || DarkPlacesRules);
            }
            else
            {
                // (A legacy session has no use for the sunlit standard material: whatever reaches this with a
                // plain texture is drawn by the skin shader, which lights it as DarkPlaces does.)
                result = BuildPlainMaterial(key, forModel || DarkPlacesRules);
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] material '{key}' failed to compile: {ex.Message}");
            result = FallbackMaterial();
        }

        lock (_materialCacheGate)
        {
            // Re-check before publishing, the way WarmTextureOffThread does under the upload gate. Without
            // it, two threads resolving one key both compile and both publish, and the loser's Material has
            // already been RETURNED to a caller — so the cache and a live mesh hold different ShaderMaterial
            // instances for one name, which is a duplicate pipeline compile on first draw and a break of the
            // documented "materials and textures are cached and shared" contract. Reachable since the menu
            // warm began resolving materials on a worker while a match resolves the same names on the main
            // thread, over the same AssetSystem.
            if (_materialCache.TryGetValue(cacheKey, out Material? raced))
                return raced;
            if (generation == _assetGeneration) _materialCache[cacheKey] = result;
        }
        return result;
    }

    /// <summary>
    /// MAIN-THREAD, call once before any worker touches <see cref="ResolveMaterial"/> or
    /// <see cref="WarmTextureOffThread"/>: force the lazily-built shared singletons (white/black/checkerboard
    /// textures and the fallback material) into existence.
    ///
    /// <para>Those four are plain <c>??=</c> lazy fields, so two workers hitting a missing texture at the same
    /// moment would each build one and the loser would leak a GPU resource. Rather than lock every accessor on
    /// a path that is otherwise single-threaded, the menu warm simply constructs them up front — after which
    /// the accessors only ever READ an already-set field, which is safe from any thread.</para>
    /// </summary>
    public void PrimeSharedSingletons()
    {
        WhiteTexture();
        BlackTexture();
        FlatNormalTexture();
        FallbackTexture();
        FallbackMaterial();
        // The generated shaders reachable from ResolveMaterial on a worker (TryBuildSkinMaterial finds the
        // _shirt/_pants masks on any stock player model). Their accessors are individually locked now, which
        // is what actually makes them safe; priming here is belt-and-braces so the FIRST construction — the
        // expensive one, and the one that compiles GLSL — still lands on the main thread where the renderer
        // is unquestioned. Priming ALONE was not enough and is the reason this list was wrong before: it
        // covered the four singletons AssetSystem owns and silently missed the three it merely reaches.
        _ = PlayerSkinShader.Shader;
        _ = LightmapShader.Shader;
        _ = LightmapShader.MaskedShader;
        _ = LightmapShader.TranslucentShader;
        _ = Md3MorphShader.Shader;
        _ = WhiteCubemap();
        // Prime Godot's static StringName tables for Animation/AnimationLibrary/NodePath on the main thread
        // before any worker builds a weapon/prop animation library (avoids StringName init race at exit).
        using var primeAnim = new Animation();
        using var primeLib = new AnimationLibrary();
        primeLib.AddAnimation("prime", primeAnim);
        using var primePath = new NodePath("Skeleton3D:prime");
    }

    /// <summary>
    /// Resolve the dedicated autosprite-deform <see cref="ShaderMaterial"/> for a shader name whose def
    /// carries <c>deformVertexes autosprite</c>/<c>autosprite2</c> — the faithful GPU deform the MD3
    /// builder pairs with baked <c>CUSTOM0/1</c> quad frames (<c>AutospriteQuads</c>). Opt-in and cached
    /// separately from <see cref="ResolveMaterial"/>: only the model path calls this, so BSP surfaces keep
    /// the old billboard approximation untouched. Returns null (cached) when the name has no shader, no
    /// autosprite deform, or no usable image — callers fall back to <see cref="ResolveMaterial"/>.
    /// </summary>
    public ShaderMaterial? ResolveAutospriteMaterial(string nameOrTexture)
    {
        int generation = _assetGeneration;
        if (string.IsNullOrEmpty(nameOrTexture))
            return null;

        string key = StripShaderExtension(nameOrTexture);
        // Gated like its two siblings. This one had NO lock at all while _materialCache and _textureCache
        // gained theirs, which was survivable only for as long as nothing off-thread reached it — and the
        // menu warm now resolves materials on a worker. A plain Dictionary read concurrent with a resize is
        // undefined, so the failure would be a corrupted lookup rather than a clean race.
        lock (_autospriteCacheGate)
            if (_autospriteCache.TryGetValue(key, out ShaderMaterial? cached))
                return cached;

        ShaderMaterial? result = null;
        try
        {
            // Compiled OUTSIDE the lock, matching ResolveMaterial: a slow shader build must not block
            // another name's lookup.
            if (_shaders.TryGetValue(key, out ShaderDef? def))
                result = ShaderCompiler.CompileAutosprite(def, this);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] autosprite material '{key}' failed to compile: {ex.Message}");
        }

        lock (_autospriteCacheGate)
        {
            if (_autospriteCache.TryGetValue(key, out ShaderMaterial? raced))
                return raced;
            if (generation == _assetGeneration) _autospriteCache[key] = result;
        }
        return result;
    }

    /// <summary>
    /// Build a <see cref="StandardMaterial3D"/> directly from a texture base name (no shader). Wires the
    /// standard Xonotic channel-suffix companions: <c>_norm</c>→normal map, <c>_gloss</c>→roughness
    /// (inverted: gloss is the opposite of roughness), <c>_glow</c>→emission. Falls back to the magenta
    /// material if even the base albedo is missing.
    /// </summary>
    private Material BuildPlainMaterial(string textureBase, bool forModel = false)
    {
        Texture2D? albedo = LoadTexture(textureBase);
        if (albedo == null)
            return FallbackMaterial();

        // A texture with team-colorable (_shirt/_pants) or reflective (_reflect) masks must compile to the
        // dedicated skin shader — StandardMaterial3D cannot express the tinted additive masks. This covers
        // the (extensionless, shaderless) model skins Xonotic loads straight by texture name.
        //
        // MODEL geometry takes that shader unconditionally (forModel, F1-B): it is the only material here that
        // can sample the map's baked light grid, and DarkPlaces lights every model from the grid. A plain
        // pickup skin has no masks, so without this it would be stuck on StandardMaterial3D and could not be
        // grid-lit however hard the renderer tried. With no masks bound they contribute nothing (the shader
        // defaults them to black), so the rendered result is the same material minus that limitation.
        ShaderMaterial? skin = TryBuildSkinMaterial(textureBase, albedo, alwaysBuild: forModel);
        if (skin != null)
            return skin;

        var mat = new StandardMaterial3D
        {
            ResourceName = textureBase,
            AlbedoTexture = albedo,
            // Q3 content is authored for nearest-ish but Godot's default trilinear looks right with mips.
            // Anisotropic keeps it crisp at grazing angles (floors/ramps) — cap set in project.godot.
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic,
        };

        WireCompanions(mat, textureBase);
        return mat;
    }

    /// <summary>
    /// Attach the <c>_norm</c>/<c>_gloss</c>/<c>_glow</c>/<c>_reflect</c> companion textures to a
    /// StandardMaterial3D built from <paramref name="baseName"/>, if those sibling images exist. Shared
    /// by the plain-texture path and the compiler's single-stage path.
    /// </summary>
    internal void WireCompanions(StandardMaterial3D mat, string baseName)
    {
        // A Q3 shader stage often names its map WITH an extension (`map textures/foo/bar.tga`), and the
        // compiler passes that through verbatim (ShaderCompiler.CompanionBase). Naively appending a suffix
        // then yields `bar.tga_norm`, which never resolves — so strip the extension first (mirrors LoadGlow /
        // DP's Image_StripImageExtension). Without this the _norm/_gloss/_glow/_reflect companions silently
        // fail to load for any shadered surface or model whose stage map name carries an extension.
        baseName = AssetPaths.StripImageExtension(baseName);

        Texture2D? norm = LoadNonFlatNormal(baseName);
        if (norm != null)
        {
            mat.NormalEnabled = true;
            mat.NormalTexture = norm;
        }

        Texture2D? gloss = LoadTexture(baseName + "_gloss");
        if (gloss != null)
        {
            // A gloss map is the inverse of roughness. Feed it as the roughness texture but invert the
            // sense by pulling roughness toward 0 where gloss is high — Godot multiplies the texture by
            // the scalar Roughness, so we sample the (grayscale) gloss and let the scalar bias it. Using
            // the green channel matches DP's gloss convention; a low base roughness keeps speculars tight.
            mat.RoughnessTexture = gloss;
            mat.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Grayscale;
            mat.Roughness = 1.0f;
        }

        Texture2D? glow = LoadNonBlackCompanion(baseName, "_glow");
        if (glow != null)
        {
            // DP adds the _glow companion FULLBRIGHT on top of the lit surface (shader_glsl.h
            // `color.rgb += Texture_Glow * Color_Glow`, Color_Glow≈1). The glow image is a MASK — mostly
            // black, only the emissive bits bright — so only those bits light up. Godot's default emission
            // operator is ADD: EMISSION = (Emission + glowTex) * EmissionEnergyMultiplier. The base Emission
            // color must therefore be BLACK, not White — White adds (1,1,1) over the WHOLE surface and blows
            // the model out solid white (the weapon-viewmodel regression). Black yields EMISSION = glowTex,
            // matching DP (and PlayerSkinShader's `EMISSION = texture(glow_tex, UV).rgb`).
            mat.EmissionEnabled = true;
            mat.EmissionTexture = glow;
            mat.Emission = Colors.Black;
            mat.EmissionEnergyMultiplier = 1.0f;
        }

        // _reflect: a reflection mask (DP Texture_ReflectMask). StandardMaterial3D can't add a masked
        // cubemap, so map it onto the metallic channel — Godot reflects the scene environment/probes off
        // the bright areas, which is the closest StandardMaterial3D analogue (the full masked-cubemap term
        // is in PlayerSkinShader for the shirt/pants skin path). Roughness is biased low so the reflection
        // reads (gloss above may already have set the roughness texture; the scalar keeps speculars tight).
        Texture2D? reflect = LoadTexture(baseName + "_reflect");
        if (reflect != null)
        {
            mat.MetallicTexture = reflect;
            mat.MetallicTextureChannel = BaseMaterial3D.TextureChannel.Grayscale;
            mat.Metallic = 1.0f;
            mat.MetallicSpecular = 0.8f;
            if (gloss == null)
                mat.Roughness = 0.25f;
        }
    }

    /// <summary>
    /// Build a Darkplaces "skin" material (<see cref="PlayerSkinShader"/>) when <paramref name="baseName"/>
    /// has any of the team-colorable / reflective companion masks — <c>_shirt</c>, <c>_pants</c>, or
    /// <c>_reflect</c>. Returns null when none of those siblings exist (the caller then builds the ordinary
    /// <see cref="StandardMaterial3D"/>). The diffuse and the <c>_norm</c>/<c>_gloss</c>/<c>_glow</c>/
    /// <c>_reflect</c> companions are bound as uniforms so the skin keeps its normal/gloss/glow; the shirt and
    /// pants colors default to black (no contribution) until a caller drives them from the player colormap.
    /// </summary>
    internal ShaderMaterial? TryBuildSkinMaterial(string baseName, Texture2D? albedo, bool alwaysBuild = false)
    {
        if (string.IsNullOrEmpty(baseName))
            return null;

        // Same extension hazard as WireCompanions: the stage map name may carry an extension, so strip it
        // before appending the _shirt/_pants/_reflect/_norm/_gloss/_glow suffixes (else they never resolve
        // and a team-colorable/reflective skin silently degrades to a plain StandardMaterial3D).
        baseName = AssetPaths.StripImageExtension(baseName);

        Texture2D? shirt = LoadTexture(baseName + "_shirt");
        Texture2D? pants = LoadTexture(baseName + "_pants");
        Texture2D? reflect = LoadTexture(baseName + "_reflect");
        // alwaysBuild (model geometry, F1-B): build the skin material even with no masks, so the model has a
        // shader that CAN be grid-lit. Unbound masks default to black and add nothing, so this costs a branch
        // the GPU takes uniformly, not a look change.
        if (!alwaysBuild && shirt == null && pants == null && reflect == null)
            return null; // not a team-colorable / reflective skin, and not model geometry -> ordinary material

        var mat = PlayerSkinShader.CreateMaterial(baseName + "/skin");
        var paramList = new List<(StringName, Variant)>(14);
        void SetSkinParam(StringName param, Variant value)
        {
            mat.SetShaderParameter(param, value);
            paramList.Add((param, value));
        }

        SetSkinParam(PlayerSkinShader.AlbedoUniform, albedo ?? WhiteTexture());

        if (shirt != null)
        {
            SetSkinParam(PlayerSkinShader.ShirtMaskUniform, shirt);
            SetSkinParam("has_shirt", true);
        }
        if (pants != null)
        {
            SetSkinParam(PlayerSkinShader.PantsMaskUniform, pants);
            SetSkinParam("has_pants", true);
        }

        if (reflect != null)
        {
            SetSkinParam(PlayerSkinShader.ReflectMaskUniform, reflect);
            SetSkinParam(HasReflectUniform, true);
            SetSkinParam(PlayerSkinShader.ReflectStrengthUniform, 1.0f);
            // dpreflectcube — DELIBERATELY NOT BOUND (playtest r8): DP applies the reflect cubemap only inside
            // its RTLIGHT shader permutations (USEREFLECTCUBE), and stock Xonotic runs with realtime world
            // lighting OFF — so in practice the term is nearly invisible in Base. The always-on EMISSION add we
            // shipped first mirrored the sky at full strength on every reflect-masked panel: bright sky-colored
            // patches that read as HOLES through the gun + chrome ("too shiny / seeing through geometry",
            // r8 screenshots). The shader's no-cubemap fallback (a restrained metal sheen that never kills the
            // diffuse) is the faithful default look; revisit binding the cube only with a real rtlight pass.
        }

        Texture2D? norm = LoadNonFlatNormal(baseName);
        if (norm != null)
        {
            SetSkinParam(NormalTexUniform, norm);
            SetSkinParam(HasNormalUniform, true);
            if (IsRgTexture(norm))
                SetSkinParam(NormRgUniform, true); // BC5 two-channel — shader reconstructs Z
        }
        Texture2D? gloss = LoadNonBlackCompanion(baseName, "_gloss");
        if (gloss != null)
        {
            SetSkinParam(GlossTexUniform, gloss);
            SetSkinParam(HasGlossUniform, true);
        }
        Texture2D? glow = LoadNonBlackCompanion(baseName, "_glow");
        if (glow != null)
        {
            SetSkinParam(PlayerSkinShader.GlowUniform, glow);
            SetSkinParam(HasGlowUniform, true);
        }
        if (ForgeSkinShader.Owns(baseName))
            ForgeSkinShader.Bind(baseName, _vfs, LoadTexture(baseName + "_orm"), SetSkinParam);
        _skinMaterialParams.AddOrUpdate(mat, paramList.ToArray());

        // Shirt/pants/colormod/glowmod are per-entity *instance* uniforms (see PlayerSkinShader): the masks
        // are bound here, but the colors are driven per model instance by the player/view renderer
        // (ModelTint). They default to no team tint / white colormod when unset, so there is nothing to set
        // on the shared, cached material.
        PlayerSkinShader.FinalizeMaterial(mat);
        return mat;
    }

    // --- dpreflectcube (playtest #36) ----------------------------------------------------------------
    private Cubemap? _defaultReflectCube;
    private bool _defaultReflectCubeTried;

    /// <summary>
    /// The `cubemaps/default/sky` environment cubemap every shipped weapon shader names via
    /// <c>dpreflectcube</c> (scripts/weapons.shader) — six faces loaded in DP box order (+X −X +Y −Y +Z −Z,
    /// r_sky.c's <c>px/nx/py/ny/pz/nz</c> convention, no flips), QUAKE axes; the skin shader converts its
    /// sample direction Godot→Quake to match. Built once and cached (null-cached on a miss so a data set
    /// without the faces never re-probes).
    /// (A note here used to say DarkPlaces evaluates dpreflectcube only in its realtime-light permutations.
    /// It does not: USEREFLECTCUBE is set in the lightmap, light-grid and light-direction modes as well,
    /// whenever the texture has a <c>_reflect</c> mask (gl_rmain.c R_SetupShader_Surface), and the term is
    /// added to the texel BEFORE it is lit - not on top as an emission, which is what read as sky-mirror
    /// holes on the guns in playtest r8. The skin shader's DarkPlaces branch and, for surfaces of the level,
    /// <see cref="ResolveReflect"/> do it that way.)
    /// </summary>
    internal Cubemap? DefaultReflectCubemap()
    {
        if (_defaultReflectCubeTried)
            return _defaultReflectCube;
        _defaultReflectCubeTried = true;

        string[] suffixes = { "px", "nx", "py", "ny", "pz", "nz" }; // DP box order = GL cubemap layer order
        var faces = new Godot.Collections.Array<Image>();
        foreach (string s in suffixes)
        {
            Image? img = LoadImage("cubemaps/default/sky" + s);
            if (img is null)
            {
                VortexArena.Common.Diagnostics.Log.Info("[AssetSystem] cubemaps/default/sky*: face missing — weapon reflection falls back to the mild sheen.");
                return null;
            }
            // All layers of a layered texture must share one format/size; the shipped faces are uniform PNGs,
            // but normalize the format defensively (a DDS/TGA override could differ).
            if (img.GetFormat() != Image.Format.Rgba8)
                img.Convert(Image.Format.Rgba8);
            img.GenerateMipmaps();
            faces.Add(img);
        }
        var cube = new Cubemap();
        cube.CreateFromImagesKept(faces);
        _defaultReflectCube = cube;
        return cube;
    }

    private readonly Dictionary<string, Cubemap?> _reflectCubes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A <c>dpreflectcube</c> cube map by name, as DarkPlaces resolves it (gl_rmain.c R_LoadCubemap): the name
    /// plus a face suffix with no separator, the first suffix group that has any image - <c>px nx py ny pz nz</c>,
    /// then <c>posx negx posy negy posz negz</c> (neither flipped), then the sky-box set <c>rt lf ft bk up dn</c>
    /// with DarkPlaces' flips. Faces are in Quake axes, +X -X +Y -Y +Z -Z; a missing face is black. Null (and
    /// cached as such) when no face exists: DarkPlaces then binds its white cube and the mask alone is added,
    /// which the callers reproduce by leaving the term out only when there is no mask either.
    /// </summary>
    public Cubemap? LoadReflectCubemap(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        _worldScope.TagCube(name);
        lock (_reflectCubes)
        {
            if (_reflectCubes.TryGetValue(name, out Cubemap? cached)) return cached;
            Cubemap? cube = BuildReflectCubemap(name);
            _reflectCubes[name] = cube;
            return cube;
        }
    }

    // suffix, flipx, flipy, flipdiagonal (gl_rmain.c suffix[3][6])
    private static readonly (string Suffix, bool FlipX, bool FlipY, bool FlipDiagonal)[][] s_cubeSuffixes =
    {
        new[] { ("px", false, false, false), ("nx", false, false, false), ("py", false, false, false), ("ny", false, false, false), ("pz", false, false, false), ("nz", false, false, false) },
        new[] { ("posx", false, false, false), ("negx", false, false, false), ("posy", false, false, false), ("negy", false, false, false), ("posz", false, false, false), ("negz", false, false, false) },
        new[] { ("rt", true, false, true), ("lf", false, true, true), ("ft", true, true, false), ("bk", false, false, false), ("up", true, false, true), ("dn", true, false, true) },
    };

    private Cubemap? BuildReflectCubemap(string name)
    {
        foreach ((string Suffix, bool FlipX, bool FlipY, bool FlipDiagonal)[] group in s_cubeSuffixes)
        {
            Image?[] faces = new Image?[6];
            void DecodeFace(int i)
            {
                Image? img = LoadImage(name + group[i].Suffix);
                if (img is null || img.GetWidth() != img.GetHeight()) return;
                if (img.IsCompressed()) img.Decompress();
                if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
                // Image_CopyMux order: the diagonal swap first, then the two mirrors.
                if (group[i].FlipDiagonal) { img.Rotate90(ClockDirection.Clockwise); img.FlipX(); }
                if (group[i].FlipX) img.FlipX();
                if (group[i].FlipY) img.FlipY();
                img.GenerateMipmaps();
                faces[i] = img;
            }
            if (LoadImageCache is null)
                System.Threading.Tasks.Parallel.For(0, 6, DecodeFace);
            else
                for (int i = 0; i < 6; i++) DecodeFace(i);

            int size = 0;
            for (int i = 0; i < 6; i++)
            {
                if (faces[i] is not { } f) continue;
                if (size == 0) size = f.GetWidth();
                else if (f.GetWidth() != size) faces[i] = null;
            }
            if (size == 0) continue;
            var layers = new Godot.Collections.Array<Image>();
            for (int i = 0; i < 6; i++)
            {
                Image? face = faces[i];
                if (face is null)
                {
                    face = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
                    face.GenerateMipmaps();
                }
                layers.Add(face);
            }
            var cube = new Cubemap();
            cube.CreateFromImagesKept(layers);
            return cube;
        }
        VortexArena.Common.Diagnostics.Log.Info($"[AssetSystem] dpreflectcube '{name}': no face image found.");
        return null;
    }

    /// <summary>
    /// The reflection term of a surface of the level drawn by DarkPlaces' rules (shader_glsl.h USEREFLECTCUBE:
    /// <c>diffusetex += reflectmask * reflectcube</c>): the texture's <c>_reflect</c> companion and the cube map
    /// the shader names with <c>dpreflectcube</c>. DarkPlaces enables the term only when the mask image exists
    /// (gl_rmain.c: t->reflectmasktexture); without a named or loadable cube the mask is added against white.
    /// </summary>
    public (Texture2D? Mask, Cubemap? Cube) ResolveReflect(ShaderDef? def, string diffuseImage)
    {
        if (!DarkPlacesRules || string.IsNullOrEmpty(diffuseImage)) return (null, null);
        Texture2D? mask = LoadTexture(AssetPaths.StripImageExtension(diffuseImage) + "_reflect");
        if (mask is null) return (null, null);
        return (mask, LoadReflectCubemap(def?.Dp.ReflectCube) ?? WhiteCubemap());
    }

    private Cubemap? _whiteCube;
    private Cubemap WhiteCubemap()
    {
        if (_whiteCube is not null) return _whiteCube;
        var layers = new Godot.Collections.Array<Image>();
        for (int i = 0; i < 6; i++)
        {
            Image face = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
            face.Fill(Colors.White);
            layers.Add(face);
        }
        _whiteCube = new Cubemap();
        _whiteCube.CreateFromImagesKept(layers);
        return _whiteCube;
    }

    /// <summary>
    /// The lightmap-modulate material (see <see cref="LightmapShader"/>): albedo sampled with UV,
    /// multiplied by <paramref name="lightmap"/> sampled with UV2. <paramref name="albedo"/> may be null.
    /// </summary>
    public ShaderMaterial MakeLightmapMaterial(Texture2D? albedo, Texture2D lightmap)
        => LightmapShader.MakeMaterial(albedo, lightmap);

    /// <summary>Diffuse-stage params for a lightmapped surface: base texture (may be null), alpha-test cutoff
    /// (0 = opaque), a static UV scale, the self-illumination (<c>_glow</c>) companion if present (null
    /// otherwise), and whether the diffuse stage alpha-blends (Q3 <c>blendFunc blend</c> → render translucent,
    /// e.g. <c>trak5x/misc-glass</c>). See <see cref="ResolveLightmapDiffuse"/>.</summary>
    public readonly record struct LightmapDiffuse(
        Texture2D? Texture, float AlphaCutoff, Vector2 UvScale, Texture2D? Glow, bool Translucent,
        Texture2D? Normal, Texture2D? Gloss)
    {
        /// <summary>The <c>_reflect</c> mask and the <c>dpreflectcube</c> cube map (DarkPlaces' rules only; see
        /// <see cref="ResolveReflect"/>). Both null when the surface has no reflection term.</summary>
        public Texture2D? ReflectMask { get; init; }
        public Cubemap? ReflectCube { get; init; }
    }

    /// <summary>
    /// The render parameters a lightmapped surface needs from its shader's <i>diffuse</i> stage: the base
    /// color texture, its alpha-test cutoff (0 = none), and any static <c>tcMod scale</c> on the UV. The BSP
    /// lightmap path resolves albedo through this rather than a bare <see cref="LoadTexture"/> of the shader
    /// name, because a Q3 shader's diffuse image lives in a <i>stage</i> — e.g. a
    /// <c>{ map $lightmap } { map textures/… }</c> shader's color is the second stage, not a file named after
    /// the shader (loading the name there yields null → an untextured white surface). Resolution:
    /// <list type="bullet">
    ///   <item>No shader by this name → the name IS the texture (plain world brush): load it directly.</item>
    ///   <item>Shader present → the first non-detail, non-<c>$lightmap</c>, non-<c>$white</c> stage with a real
    ///   image is the diffuse; its <c>alphaFunc</c> cutoff and lone static <c>tcMod scale</c> come along.</item>
    ///   <item>Shader with no such stage (global-only / pure <c>$lightmap</c>) → fall back to the name.</item>
    /// </list>
    /// Mirrors <see cref="ShaderCompiler"/>'s stage selection so a lightmapped surface shows the same diffuse
    /// the non-lightmapped (ResolveMaterial) path would.
    /// </summary>
    public LightmapDiffuse ResolveLightmapDiffuse(string shaderName)
    {
        if (string.IsNullOrEmpty(shaderName))
            return new LightmapDiffuse(null, 0f, Vector2.One, null, false, null, null);

        ShaderDef? def = GetShader(shaderName);
        if (def is null)
        {
            (Texture2D? plainMask, Cubemap? plainCube) = ResolveReflect(null, shaderName);
            return new LightmapDiffuse(LoadTexture(shaderName), 0f, Vector2.One, LoadGlow(shaderName), false,
                LoadNorm(shaderName), LoadGloss(shaderName)) { ReflectMask = plainMask, ReflectCube = plainCube };
        }

        foreach (ShaderStage stage in def.Stages)
        {
            if (stage.Detail || stage.IsLightmap || stage.IsWhiteImage)
                continue;
            string image = !string.IsNullOrEmpty(stage.MapTexture) ? stage.MapTexture
                : (stage.AnimMap is { Frames.Length: > 0 } ? stage.AnimMap.Frames[0] : string.Empty);
            if (string.IsNullOrEmpty(image) || image == "-" || image.StartsWith('$'))
                continue;
            // DP auto-loads a "<diffuse>_glow" self-illumination companion (the world equivalent of the
            // _norm/_gloss siblings) and adds it fullbright; light fixtures rely on it (e.g.
            // textures/exx/light/light_u201_glow). Match that so lightmapped lights glow instead of reading dark.
            // A diffuse stage with blendFunc blend (GL_SRC_ALPHA GL_ONE_MINUS_SRC_ALPHA) is an alpha-blended
            // surface (glass): flag it translucent so the lightmap path renders it see-through, not opaque.
            (Texture2D? mask, Cubemap? cube) = ResolveReflect(def, image);
            return new LightmapDiffuse(LoadTexture(image), DiffuseAlphaCutoff(stage), DiffuseUvScale(stage),
                LoadGlow(image), stage.BlendMode == BlendMode.Blend, LoadNorm(image), LoadGloss(image)) { ReflectMask = mask, ReflectCube = cube };
        }

        // Global-only / $lightmap-only shader: best-effort the shader name as a texture (usually null → white).
        return new LightmapDiffuse(LoadTexture(shaderName), 0f, Vector2.One, LoadGlow(shaderName), false,
            LoadNorm(shaderName), LoadGloss(shaderName));
    }

    /// <summary>Load the <c>_glow</c> self-illumination companion for a diffuse image. The extension MUST be
    /// stripped first: a shader stage often names its map WITH an extension (<c>map foo.tga</c>), and naively
    /// appending the suffix yields <c>foo.tga_glow</c>, which never resolves. Mirrors DP's companion lookup.
    /// Returns null if the texture is provably all-black RGB (saves a per-pixel sampler fetch with zero visual change).</summary>
    private Texture2D? LoadGlow(string image)
        => LoadNonBlackCompanion(AssetPaths.StripImageExtension(image), "_glow");

    /// <summary>Load the <c>_norm</c> (tangentspace normal) companion for a diffuse image; the extension is
    /// stripped first (same hazard as <see cref="LoadGlow"/>). Null when the surface ships no normal map or the
    /// normal map is provably uniform flat (0,0,1).</summary>
    private Texture2D? LoadNorm(string image)
        => LoadNonFlatNormal(AssetPaths.StripImageExtension(image));

    /// <summary>Load the <c>_gloss</c> (specular) companion for a diffuse image; the extension is stripped
    /// first (see <see cref="LoadNorm"/>). Null when the surface ships no gloss map or is provably all-black RGB.</summary>
    private Texture2D? LoadGloss(string image)
        => LoadNonBlackCompanion(AssetPaths.StripImageExtension(image), "_gloss");

    private const byte TexFlagAllBlackRgb = 1;
    private const byte TexFlagFlatNormal  = 2;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _textureContentFlags = new(StringComparer.OrdinalIgnoreCase);

    private Texture2D? LoadNonBlackCompanion(string strippedBase, string suffix)
    {
        string path = strippedBase + suffix;
        Texture2D? tex = LoadTexture(path);
        if (tex is null) return null;
        string? vpath = _vfs.ResolveImage(path);
        if (vpath is not null && _textureContentFlags.TryGetValue(vpath, out byte flags) && (flags & TexFlagAllBlackRgb) != 0)
            return null;
        return tex;
    }

    private Texture2D? LoadNonFlatNormal(string strippedBase)
    {
        string path = strippedBase + "_norm";
        Texture2D? tex = LoadTexture(path);
        if (tex is null) return null;
        string? vpath = _vfs.ResolveImage(path);
        if (vpath is not null && _textureContentFlags.TryGetValue(vpath, out byte flags) && (flags & TexFlagFlatNormal) != 0)
            return null;
        return tex;
    }

    private byte InspectCompanionContent(string vpath, Image image, int generation)
    {
        if (image.IsEmpty())
            return 0;
        bool wantBlack = vpath.Contains("_gloss.", StringComparison.OrdinalIgnoreCase)
                      || vpath.Contains("_glow.", StringComparison.OrdinalIgnoreCase);
        bool wantFlatNorm = vpath.Contains("_norm.", StringComparison.OrdinalIgnoreCase);
        if (!wantBlack && !wantFlatNorm)
            return 0;
        if (_textureContentFlags.TryGetValue(vpath, out byte existing))
            return existing;

        Image.Format fmt = image.GetFormat();
        byte flags = 0;

        if (image.IsCompressed())
        {
            if (wantBlack && fmt is Image.Format.Dxt1 or Image.Format.Dxt5)
            {
                byte[] data = image.GetData();
                if (CompanionContentCheck.IsAllBlackBc1OrBc3(data, image.GetWidth(), image.GetHeight(), fmt == Image.Format.Dxt5))
                    flags |= TexFlagAllBlackRgb;
            }
            if (wantFlatNorm && fmt == Image.Format.RgtcRg)
            {
                byte[] data = image.GetData();
                if (CompanionContentCheck.IsFlatNormalBc5(data, image.GetWidth(), image.GetHeight()))
                    flags |= TexFlagFlatNormal;
            }
        }
        else
        {
            int stride = fmt switch
            {
                Image.Format.Rgb8 => 3,
                Image.Format.Rgba8 => 4,
                Image.Format.Rg8 => 2,
                Image.Format.L8 => 1,
                _ => 0,
            };
            if (stride == 0)
                return 0;

            byte[] data = image.GetData();
            int mip0Pixels = image.GetWidth() * image.GetHeight();
            int mip0Bytes = mip0Pixels * stride;
            if (mip0Bytes <= 0 || data.Length < mip0Bytes)
                return 0;

            if (wantBlack && CompanionContentCheck.IsAllBlackRgb(data, mip0Bytes, stride))
                flags |= TexFlagAllBlackRgb;
            if (wantFlatNorm && CompanionContentCheck.IsFlatNormal(data, mip0Bytes, stride))
                flags |= TexFlagFlatNormal;
        }

        lock (_textureCacheGate)
            if (generation == _assetGeneration) _textureContentFlags[vpath] = flags;
        return flags;
    }

    // 1x1 compressed blocks so inert companions (all-black _glow/_gloss or flat _norm) still bank a
    // 136/144-byte DDS cache file on disk. Without this, generated Forge character textures (ForgeBuiltins)
    // missed dds1/ on every subsequent launch and repainted entire 2048x2048 sheets just to rediscover a
    // 1x1 black _glow. On reload, DdsDecoder reads 136 bytes and InspectCompanionContent still short-circuits
    // to the 1x1 shared singleton (zero GPU VRAM).
    private static readonly byte[] s_blackDxt1Block = new byte[8];
    private static readonly byte[] s_flatNormalBc5Block =
    {
        128, 128, 0, 0, 0, 0, 0, 0,
        128, 128, 0, 0, 0, 0, 0, 0,
    };

    private bool TryGetInertCompanionSingleton(string vpath, byte companionFlags, out Texture2D replacement)
    {
        if ((companionFlags & TexFlagAllBlackRgb) != 0)
        {
            SaveInertCompanionDdsCache(vpath, companionFlags);
            replacement = BlackTexture();
            return true;
        }
        if ((companionFlags & TexFlagFlatNormal) != 0)
        {
            SaveInertCompanionDdsCache(vpath, companionFlags);
            replacement = FlatNormalTexture();
            return true;
        }
        replacement = null!;
        return false;
    }

    private void SaveInertCompanionDdsCache(string vpath, byte companionFlags)
    {
        if (!DdsSave || TextureCompression <= 0)
            return;
        if (vpath.StartsWith("dds/", StringComparison.OrdinalIgnoreCase)
            || vpath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            return;
        if (!TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            return;
        if (!_vfs.BaseExists(vpath))
            return;
        if ((companionFlags & TexFlagAllBlackRgb) != 0)
        {
            SaveDdsCacheRaw(vpath, width: 1, height: 1, mips: 1,
                fourCc: DdsWriter.FourCcDxt1, dxgi: 0,
                rawPixels: s_blackDxt1Block, deferredImage: null,
                blockBytes: 8, cacheRoot: DdsCacheRoot);
        }
        else if ((companionFlags & TexFlagFlatNormal) != 0)
        {
            SaveDdsCacheRaw(vpath, width: 1, height: 1, mips: 1,
                fourCc: DdsWriter.FourCcBc5, dxgi: 0,
                rawPixels: s_flatNormalBc5Block, deferredImage: null,
                blockBytes: 16, cacheRoot: DdsCacheRoot);
        }
    }

    private System.Threading.Tasks.TaskCompletionSource<bool>? RegisterDdsSource(
        string vpath, ContentDedupKey? contentKey, string? cacheRoot)
    {
        if (!DdsSave || contentKey is not { } ck)
            return null;
        if (!TryBuildDdsCachePath(vpath, cacheRoot, out _, out string full))
            return null;
        var ready = new System.Threading.Tasks.TaskCompletionSource<bool>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        return _ddsSourcesByContent.TryAdd(ck, new DdsSourceRef(full, ready)) ? ready : null;
    }

    private void SaveDedupAliasDdsCache(string vpath, ContentDedupKey? contentKey)
    {
        if (!DdsSave || TextureCompression <= 0 || contentKey is not { } ck)
            return;
        if (!TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            return;
        if (!_vfs.BaseExists(vpath))
            return;
        if (!_ddsSourcesByContent.TryGetValue(ck, out DdsSourceRef source))
            return;
        if (!TryBuildDdsCachePath(vpath, DdsCacheRoot, out string dir, out string full))
            return;
        if (string.Equals(source.FullPath, full, StringComparison.Ordinal))
            return;
        if (source.Ready.Task.IsCompleted)
        {
            if (source.Ready.Task.IsCompletedSuccessfully && source.Ready.Task.Result)
                EnqueueDdsCopyJob(dir, full, source.FullPath, alreadyCounted: false);
            return;
        }
        System.Threading.Interlocked.Increment(ref _pendingDdsSaves);
        _ = source.Ready.Task.ContinueWith(t =>
        {
            try
            {
                if (t.IsCompletedSuccessfully && t.Result)
                    EnqueueDdsCopyJob(dir, full, source.FullPath, alreadyCounted: true);
                else
                    System.Threading.Interlocked.Decrement(ref _pendingDdsSaves);
            }
            catch
            {
                System.Threading.Interlocked.Decrement(ref _pendingDdsSaves);
            }
        }, System.Threading.Tasks.TaskScheduler.Default);
    }

    private bool TryFindContentDedupLocked(ContentDedupKey key, out Texture2D existing)
    {
        if (_textureAliases.TryResolveContent(key, out ulong id)
            && _texturesById.TryGetValue(id, out Texture2D? tex)
            && GodotObject.IsInstanceValid(tex))
        {
            existing = tex;
            return true;
        }
        existing = null!;
        return false;
    }

    private bool TryFindContentDedup(ContentDedupKey key, out Texture2D existing)
    {
        lock (_textureCacheGate)
            return TryFindContentDedupLocked(key, out existing);
    }

    private bool PublishTextureLocked(string vpath, Texture2D? tex, ContentDedupKey? contentKey, int generation, bool onlyIfAbsent = false)
    {
        if (generation != _assetGeneration)
            return false;
        if (onlyIfAbsent && _textureCache.ContainsKey(vpath))
            return false;
        _textureCache[vpath] = tex;
        if (tex is not null && !IsSharedSingleton(tex) && GodotObject.IsInstanceValid(tex))
        {
            ulong id = tex.GetInstanceId();
            _texturesById[id] = tex;
            _textureAliases.Register(vpath, id, contentKey);
        }
        return true;
    }

    /// <summary>The Godot alpha-scissor cutoff for a stage's Q3 <c>alphaFunc</c> (GE128→0.5, GT0→~0, else 0.5);
    /// 0 when the stage has no alpha test. Mirrors <see cref="ShaderCompiler"/>'s mapping.</summary>
    private float DiffuseAlphaCutoff(ShaderStage stage)
    {
        if (string.IsNullOrEmpty(stage.AlphaFunc))
            return 0f;
        // DarkPlaces has one alpha test, at one half, whichever alphaFunc the shader names.
        if (DarkPlacesRules)
            return 0.5f;
        string f = stage.AlphaFunc!.ToUpperInvariant();
        if (f.Contains("128")) return 0.5f;
        if (f.Contains("GT0") || f.Contains("GE0")) return 0.004f;
        return 0.5f;
    }

    /// <summary>A lone static <c>tcMod scale</c> on the stage as a UV multiply (DP Q3TCMOD_SCALE), or (1,1).
    /// A scale that co-occurs with an animated tcMod belongs to the animated-shader path, so it is ignored
    /// here to avoid a double-apply (the lightmap path can't animate).</summary>
    private static Vector2 DiffuseUvScale(ShaderStage stage)
    {
        Vector2 scale = Vector2.One;
        bool hasScale = false, hasAnimated = false;
        foreach (TcMod m in stage.TcMods)
        {
            switch (m.Type)
            {
                case TcModType.Scale: scale = new Vector2(m.P(0), m.P(1)); hasScale = true; break;
                case TcModType.Scroll:
                case TcModType.Rotate:
                case TcModType.Stretch:
                case TcModType.Turb: hasAnimated = true; break;
            }
        }
        return (hasScale && !hasAnimated) ? scale : Vector2.One;
    }

    // -------------------------------------------------------------------------------------------------
    //  Texture loading
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Resolve and load a texture by extension-agnostic base name (e.g.
    /// <c>"textures/exomorph/exo_floor"</c>). Uses <see cref="VirtualFileSystem.ResolveImage"/> for the
    /// DP extension-search/<c>override/</c> precedence, then decodes the bytes: <c>.tga</c> via the
    /// built-in <see cref="TgaDecoder"/> (uncompressed + RLE, 24/32/16/8-bit), <c>.png</c>/<c>.jpg</c>
    /// via Godot's buffer loaders. Returns null if nothing resolves or the bytes fail to decode. Cached
    /// by resolved vpath so repeated requests (and the same image under several names) share one texture.
    /// </summary>
    public Texture2D? LoadTexture(string baseNameNoExt)
    {
        int generation = _assetGeneration;
        if (string.IsNullOrEmpty(baseNameNoExt))
            return null;

        // Special engine images.
        if (string.Equals(baseNameNoExt, "$whiteimage", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(baseNameNoExt, "$white", StringComparison.OrdinalIgnoreCase))
            return WhiteTexture();

        string? vpath = _vfs.ResolveImage(baseNameNoExt);
        if (vpath == null)
            return null;

        // A texture the level's own geometry asked for (see ForgetUnreferencedTextures).
        if (t_worldScope)
            TagWorldTexture(vpath);

        lock (_textureCacheGate)
        {
            if (_textureCache.TryGetValue(vpath, out Texture2D? cached))
            {
                if (cached is null || GodotObject.IsInstanceValid(cached))
                    return cached;
                _textureCache.Remove(vpath);
                if (_textureAliases.Remove(vpath, out ulong deadId, out bool isLast) && isLast)
                    _texturesById.Remove(deadId);
            }
        }

        // The upload gate is taken HERE too, not only by the off-thread warm. It used to be the warm's
        // alone, which made "one upload in flight" true worker-vs-worker and false against the main thread —
        // and the warm deliberately keeps running into a match (Shell sets ProcessMode.Always) over the same
        // shared AssetSystem, warming exactly the set the match precaches. Both sides would miss the cache,
        // both would upload, and both would publish: one 25-45 ms upload wasted, one Texture2D orphaned
        // while a already-built Material still referenced it, and the driver-ingest burst the gate exists to
        // prevent happening anyway. The decode is still outside the gate, so a slow decode blocks nobody.
        // Decode, mip and compress OUTSIDE the gate — a slow texture must never block another uploader.
        Image? image = PrepareImage(vpath, generation, out ContentDedupKey? contentKey, out Texture2D? shortCircuitTex);
        if (shortCircuitTex is not null)
        {
            lock (_textureCacheGate)
            {
                if (_textureCache.TryGetValue(vpath, out Texture2D? raced)
                    && (raced is null || GodotObject.IsInstanceValid(raced)))
                    return raced;
                PublishTextureLocked(vpath, shortCircuitTex, IsSharedSingleton(shortCircuitTex) ? null : contentKey, generation);
            }
            return shortCircuitTex;
        }
        bool handedToEngine = false;
        try
        {
            lock (_uploadGate)
            {
                // Re-check under the gate: whoever held it may have been uploading this very vpath or an identical file.
                lock (_textureCacheGate)
                {
                    if (_textureCache.TryGetValue(vpath, out Texture2D? raced))
                        return raced;
                    if (contentKey is { } ck && TryFindContentDedupLocked(ck, out Texture2D deduped))
                    {
                        PublishTextureLocked(vpath, deduped, ck, generation);
                        SaveDedupAliasDdsCache(vpath, ck);
                        return deduped;
                    }
                }

                // Once handed to ImageTexture.CreateFromImage under thread_model=2, the separate render
                // thread holds a Ref<Image> asynchronously; do not synchronously Dispose() on the caller
                // thread (racing Godot's lock-free C# RefCounted handle swap). Let GC unref it safely.
                handedToEngine = image is not null;
                Texture2D? tex = image is null ? null : UploadImage(vpath, image);
                lock (_textureCacheGate)
                    PublishTextureLocked(vpath, tex, contentKey, generation); // cache even null to avoid re-probing a known-bad image
                if (tex is not null && image is not null)
                    TryStashMegaBatchImage(tex, image, duplicate: false);
                return tex;
            }
        }
        finally
        {
            if (!handedToEngine)
                image?.Dispose();
        }
    }

    /// <summary>
    /// The menu warm's upload half, called from a <c>BackgroundAssetStreamer</c> WORKER — resolve, decode and
    /// GPU-upload one texture into the shared cache entirely off the main thread, so a warm costs the menu
    /// frame nothing at all.
    ///
    /// <para><b>Why this is a separate entry point rather than "LoadTexture is now thread-safe".</b> Godot 4's
    /// <see cref="RenderingServer"/> is command-buffered and tolerates resource creation from a thread, but
    /// that is a property of the ENGINE BUILD, not a contract this codebase should assume everywhere: the
    /// live in-match paths keep uploading on the main thread, where the behaviour is unquestioned. This one
    /// caller is safe to experiment through because a failure here is harmless by construction — the menu warm
    /// is best-effort prefetch, so a texture that fails to warm is simply loaded normally by the match that
    /// needs it. Any exception is swallowed with a one-line note rather than propagated.</para>
    ///
    /// <para>Skips <c>$</c>-prefixed engine images (<c>$whiteimage</c> and friends) — those lazily construct
    /// shared singletons and must stay on the main thread.</para>
    /// </summary>
    public void WarmTextureOffThread(string baseNameNoExt)
    {
        int generation = _assetGeneration;
        if (string.IsNullOrEmpty(baseNameNoExt) || baseNameNoExt[0] == '$')
            return;
        try
        {
            string? vpath = _vfs.ResolveImage(baseNameNoExt);   // ConcurrentDictionary-cached (thread-safe)
            if (vpath is null)
                return;
            lock (_textureCacheGate)
                if (_textureCache.ContainsKey(vpath))
                    return;

            // Decode in PARALLEL (this is CPU work and the lane has several workers). PredecodeTexture opens
            // its own `stream.predecode` scope, so wrapping the call in a second one of the same name
            // double-counted the warm's dominant worker cost — Prof accumulates by NAME, so every capture
            // read ~2x here and the scope became its own parent in the hitch tree.
            PredecodeTexture(baseNameNoExt);

            // Consume the predecode and finish the CPU work — mips and, when enabled, the block compress —
            // still OUTSIDE the gate. Taking the image out of _predecodedImages here also means a lost race
            // below simply drops a local: the parked image can no longer be stranded, which it was when the
            // early-out returned while it was still in the dictionary (nothing drains it after the vpath is
            // cached, so it survived to the next map change — ~21 MB for a 2048² chain, per lost race).
            Image? image = PrepareImage(vpath, generation, out ContentDedupKey? contentKey, out Texture2D? shortCircuitTex);
            if (shortCircuitTex is not null)
            {
                lock (_textureCacheGate)
                    PublishTextureLocked(vpath, shortCircuitTex, IsSharedSingleton(shortCircuitTex) ? null : contentKey, generation, onlyIfAbsent: true);
                return;
            }
            if (image is null)
                return;

            // ...but upload SERIALLY. There is one GPU, and letting every worker push a 25-45 ms texture
            // create at it concurrently saturated the driver's ingest path: the main thread then blocked in
            // present (frames of 13-25 ms whose cost was ~all `rest`, with proc/rcpu/gpu all near zero) even
            // though it was doing no work of its own. One upload in flight turns that burst into a trickle.
            // Everything above is done by the time we take the gate, so waiting here is cheap — and now the
            // gate really does hold nothing but the upload, which is what its comment always claimed.
            bool handedToEngine = false;
            try
            {
                lock (_uploadGate)
                {
                    lock (_textureCacheGate)
                    {
                        if (_textureCache.ContainsKey(vpath))
                            return;                     // another uploader won; `image` is disposed in finally
                        if (contentKey is { } ck && TryFindContentDedupLocked(ck, out Texture2D deduped))
                        {
                            PublishTextureLocked(vpath, deduped, ck, generation, onlyIfAbsent: true);
                            SaveDedupAliasDdsCache(vpath, ck);
                            return;
                        }
                    }
                    handedToEngine = true;
                    Texture2D? tex;
                    using (VortexArena.Common.Diagnostics.Prof.Sample("stream.upload"))
                        tex = UploadImage(vpath, image);
                    lock (_textureCacheGate)
                        PublishTextureLocked(vpath, tex, contentKey, generation, onlyIfAbsent: true);
                    if (tex is not null)
                        TryStashMegaBatchImage(tex, image, duplicate: false);
                }
            }
            finally
            {
                if (!handedToEngine)
                    image.Dispose();
            }
        }
        catch (Exception ex)
        {
            GD.Print($"[AssetSystem] off-thread warm of '{baseNameNoExt}' failed ({ex.Message}); " +
                     "the match will load it normally.");
        }
    }

    /// <summary>Serializes off-thread GPU uploads — see <see cref="WarmTextureOffThread"/>. Held only around
    /// the upload itself, never around the decode.</summary>
    private readonly object _uploadGate = new();

    /// <summary>
    /// <see cref="WarmTextureOffThread"/> for a LOADING SCREEN: the same resolve, decode, mip and upload from a
    /// worker thread, but WITHOUT the one-upload-at-a-time gate, so as many textures go up at once as the
    /// caller has workers.
    ///
    /// <para><b>Why the gate is wrong here.</b> It exists because concurrent uploads saturate the driver's
    /// ingest and stall the frame thread in present - a real cost while frames are being shown (the menu
    /// warm, a live match), and no cost at all while the frame thread is itself blocked inside a level load
    /// behind a loading screen. There the gate only made a level's textures a single-file queue: measured on
    /// stormkeep's 272 precached models, 2,674 warm calls summed to 46 s across 8 workers and took 9.2 s of
    /// wall clock, almost all of it waiting for the gate. The renderer itself is built for this - each
    /// calling thread gets its own transfer worker and staging buffer (RenderingDevice
    /// <c>_acquire_transfer_worker</c>), which is what its own threaded resource loader relies on.</para>
    ///
    /// <para>Two workers are kept off one file by an in-flight set; a main-thread <see cref="LoadTexture"/>
    /// racing a worker for the same file can still upload it twice, in which case the first to publish wins
    /// and the other texture is dropped unreferenced. Best effort, like the gated version: a failure is
    /// noted and the texture loads the ordinary way when something needs it.</para>
    /// </summary>
    // Transient load-time CPU Image retention for WorldMegaBatch: avoids 100+ synchronous Vulkan
    // Texture2D.GetImage() GPU readbacks during map.megabatch by retaining the already-decoded/compressed
    // Image for map world textures until TryBuildPlan finishes (then deterministically disposing all of them).
    private readonly object _megaBatchImageGate = new();
    private readonly HashSet<object> _megaBatchImageLeases = new();
    private static readonly object s_legacyWorldImageLease = new();
    private Dictionary<ulong, Image>? _megaBatchImageCache;

    private sealed class WorldTextureImageLease : IDisposable
    {
        private AssetSystem? _owner;
        public WorldTextureImageLease(AssetSystem owner) => _owner = owner;
        public void Dispose()
        {
            AssetSystem? owner = System.Threading.Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseWorldTextureImageCacheLease(this);
        }
    }

    /// <summary>Acquire an owner-scoped lease keeping the load-time world texture Image cache alive until
    /// disposed; concurrent callers (e.g. menu stage + match prewarmer) never dispose each other's borrowed images.</summary>
    public IDisposable AcquireWorldTextureImageCache()
    {
        var lease = new WorldTextureImageLease(this);
        lock (_megaBatchImageGate)
        {
            _megaBatchImageLeases.Add(lease);
            _megaBatchImageCache ??= new Dictionary<ulong, Image>(128);
        }
        return lease;
    }

    public void BeginWorldTextureImageCache()
    {
        lock (_megaBatchImageGate)
        {
            _megaBatchImageLeases.Add(s_legacyWorldImageLease);
            _megaBatchImageCache ??= new Dictionary<ulong, Image>(128);
        }
    }

    public Image? TryGetMegaBatchImage(Texture2D tex)
    {
        lock (_megaBatchImageGate)
            return _megaBatchImageCache is { } cache && cache.TryGetValue(tex.GetInstanceId(), out Image? img)
                ? img
                : null;
    }

    public void EndWorldTextureImageCache() => ReleaseWorldTextureImageCacheLease(s_legacyWorldImageLease);

    private void ReleaseWorldTextureImageCacheLease(object lease)
    {
        Dictionary<ulong, Image>? old = null;
        lock (_megaBatchImageGate)
        {
            _megaBatchImageLeases.Remove(lease);
            if (_megaBatchImageLeases.Count == 0)
            {
                old = _megaBatchImageCache;
                _megaBatchImageCache = null;
            }
        }
        if (old is null) return;
        // Drop C# references without calling Dispose() synchronously: stashed entries may alias uploaded
        // originals whose Ref<Image> is released asynchronously by the separate render thread (thread_model=2).
        old.Clear();
    }

    private bool TryStashMegaBatchImage(Texture2D tex, Image image, bool duplicate)
    {
        lock (_megaBatchImageGate)
        {
            if (_megaBatchImageCache is null)
                return false;
            ulong id = tex.GetInstanceId();
            if (_megaBatchImageCache.ContainsKey(id))
                return false;
            if (!duplicate)
            {
                _megaBatchImageCache[id] = image;
                return true;
            }
        }
        // Duplicate outside the lock so other workers aren't stalled during memcpy.
        if (image.Duplicate() is not Image copy)
            return false;
        bool stored = false;
        lock (_megaBatchImageGate)
        {
            if (_megaBatchImageCache is not null && !_megaBatchImageCache.ContainsKey(tex.GetInstanceId()))
            {
                _megaBatchImageCache[tex.GetInstanceId()] = copy;
                stored = true;
            }
        }
        if (!stored)
            copy.Dispose();
        return stored;
    }

    public void WarmTextureForLoad(string baseNameNoExt, bool stashForMegaBatch = false)
    {
        int generation = _assetGeneration;
        if (string.IsNullOrEmpty(baseNameNoExt) || baseNameNoExt[0] == '$')
            return;
        string? vpath = null;
        bool mine = false;
        try
        {
            vpath = _vfs.ResolveImage(baseNameNoExt);   // ConcurrentDictionary-cached (thread-safe)
            if (vpath is null)
                return;
            lock (_textureCacheGate)
                if (_textureCache.ContainsKey(vpath))
                    return;
            mine = _loadWarmInFlight.TryAdd(vpath, 0);
            if (!mine)
                return;                             // another worker has this file in hand

            if (ForgeSkinShader.Owns(baseNameNoExt) && !VortexArena.Common.Diagnostics.Prof.IsMainThread)
                ForgeSkinShader.Prepare(_vfs);

            // Decode + mipmap + block-compress directly on this worker without touching _predecodedImages
            // (avoids back-pressure sleeps and ConcurrentDictionary churn during multi-worker load bursts).
            ContentDedupKey? contentKey = null;
            Image? image = null;
            bool alreadyPrepared = false;
            if (_predecodedImages.TryRemove(vpath, out Parked parked))
            {
                image = parked.Image;
                alreadyPrepared = parked.Prepared;
                contentKey = parked.ContentKey;
            }
            if (image is null)
            {
                image = LoadImageFromVpath(vpath, allowPremip: true, out contentKey, out Texture2D? dedupTex);
                if (dedupTex is not null)
                {
                    lock (_textureCacheGate)
                        PublishTextureLocked(vpath, dedupTex, contentKey, generation, onlyIfAbsent: true);
                    SaveDedupAliasDdsCache(vpath, contentKey);
                    return;
                }
            }
            if (image is null)
                return;
            byte companionFlags = !alreadyPrepared
                ? InspectCompanionContent(vpath, image, generation)
                : (_textureContentFlags.TryGetValue(vpath, out byte existingFlags) ? existingFlags : (byte)0);
            if (TryGetInertCompanionSingleton(vpath, companionFlags, out Texture2D inertReplacement))
            {
                image.Dispose();
                lock (_textureCacheGate)
                    PublishTextureLocked(vpath, inertReplacement, contentKey: null, generation, onlyIfAbsent: true);
                return;
            }
            bool shouldSaveDds = !alreadyPrepared && PrepareDecoded(vpath, image, DdsCacheRoot, deferDdsSave: true);

            // Throttle concurrent GPU texture uploads to 2 during load so workers don't flood
            // RenderingServer's single render-thread command queue while the main thread builds
            // world ArrayMeshes and portal SubViewports.
            bool handedOffImage = false;
            System.Threading.Tasks.TaskCompletionSource<bool>? pendingDdsSource = null;
            bool ddsSourceHandedOff = false;
            try
            {
                Texture2D? tex;
                bool published;
                Enter(_loadUploadGate);
                try
                {
                    lock (_textureCacheGate)
                    {
                        if (_textureCache.ContainsKey(vpath))
                            return;
                        if (contentKey is { } ck && TryFindContentDedupLocked(ck, out Texture2D deduped))
                        {
                            PublishTextureLocked(vpath, deduped, ck, generation, onlyIfAbsent: true);
                            SaveDedupAliasDdsCache(vpath, ck);
                            return;
                        }
                    }
                    // Register the canonical DDS cache target before publishing into _textureAliases so
                    // any subsequent worker that deduplicates against contentKey immediately finds it.
                    if (shouldSaveDds && _vfs.BaseExists(vpath))
                        pendingDdsSource = RegisterDdsSource(vpath, contentKey, DdsCacheRoot);
                    // Once handed to UploadImage/CreateFromImage under thread_model=2, do not synchronously
                    // Dispose() on the caller thread; let GC release the wrapper after the render thread drains.
                    handedOffImage = true;
                    using (VortexArena.Common.Diagnostics.Prof.Sample("stream.upload"))
                        tex = UploadImage(vpath, image);
                    lock (_textureCacheGate)
                        published = PublishTextureLocked(vpath, tex, contentKey, generation, onlyIfAbsent: true);
                }
                finally { Leave(_loadUploadGate); }

                // Defer image.GetData() + disk write onto the BelowNormal DDS writer threads so high-priority
                // load workers never spend ~1.2s copying 460 MB C++->C# during cold loads.
                if (shouldSaveDds && _vfs.BaseExists(vpath))
                {
                    if (stashForMegaBatch && published && tex is not null)
                        TryStashMegaBatchImage(tex, image, duplicate: true);
                    ddsSourceHandedOff = true;
                    SaveDdsCache(vpath, image, DdsCacheRoot, deferCopy: true, contentKey: contentKey, preRegisteredReady: pendingDdsSource);
                }
                else if (stashForMegaBatch && published && tex is not null)
                {
                    TryStashMegaBatchImage(tex, image, duplicate: false);
                }
            }
            finally
            {
                if (!ddsSourceHandedOff)
                    pendingDdsSource?.TrySetResult(false);
                if (!handedOffImage)
                    image.Dispose();
            }
        }
        catch (Exception ex)
        {
            GD.Print($"[AssetSystem] load-time warm of '{baseNameNoExt}' failed ({ex.Message}); " +
                     "it will load normally on first use.");
        }
        finally
        {
            if (mine && vpath is not null)
                _loadWarmInFlight.TryRemove(vpath, out _);
        }
    }

    /// <summary>
    /// OFF-THREAD-SAFE: exact textures that <see cref="ResolveLightmapDiffuse"/> or <see cref="ResolveMaterial"/>
    /// will probe for one BSP world surface. Unlike <see cref="EnumerateMaterialTextureNames"/>, this mirrors
    /// the first-diffuse-stage selection and skips <c>detail</c> stages and player <c>_shirt</c>/<c>_pants</c>
    /// masks, eliminating speculative over-warming on world geometry.
    /// </summary>
    public void CollectWorldSurfaceTextures(string shaderName, bool lightmapped, HashSet<string> dest)
    {
        if (string.IsNullOrEmpty(shaderName))
            return;
        string key = StripShaderExtension(shaderName);
        ShaderDef? def = GetShader(key);

        if (lightmapped && !DarkPlacesRules)
        {
            if (def is null)
            {
                AddWorldCompanions(dest, key);
                return;
            }
            foreach (ShaderStage stage in def.Stages)
            {
                if (stage.Detail || stage.IsLightmap || stage.IsWhiteImage)
                    continue;
                string image = !string.IsNullOrEmpty(stage.MapTexture) ? stage.MapTexture
                    : (stage.AnimMap is { Frames.Length: > 0 } ? stage.AnimMap.Frames[0] : string.Empty);
                if (string.IsNullOrEmpty(image) || image == "-" || image.StartsWith('$'))
                    continue;
                AddWorldCompanions(dest, image);
                return;
            }
            AddWorldCompanions(dest, key);
            return;
        }

        if (def is not null)
        {
            foreach (ShaderStage stage in def.Stages)
            {
                if (stage.Detail || stage.IsLightmap || stage.IsWhiteImage)
                    continue;
                if (!string.IsNullOrEmpty(stage.MapTexture) && stage.MapTexture != "-" && !stage.MapTexture.StartsWith('$'))
                    AddWorldCompanions(dest, stage.MapTexture);
                if (stage.AnimMap is { Frames.Length: > 0 } anim)
                    foreach (string frame in anim.Frames)
                        if (!string.IsNullOrEmpty(frame) && frame != "-" && !frame.StartsWith('$'))
                            AddWorldCompanions(dest, frame);
            }
            if (def.Stages.Count == 0)
                AddWorldCompanions(dest, key);
            return;
        }

        AddWorldCompanions(dest, key);
    }

    /// <summary>OFF-THREAD-SAFE: collect any <c>dpreflectcube</c> cubemap name referenced by a world shader.</summary>
    public void CollectWorldSurfaceReflectCube(string shaderName, HashSet<string> dest)
    {
        if (!DarkPlacesRules || string.IsNullOrEmpty(shaderName))
            return;
        string key = StripShaderExtension(shaderName);
        if (GetShader(key)?.Dp.ReflectCube is { Length: > 0 } cube)
            dest.Add(cube);
    }

    /// <summary>OFF-THREAD-SAFE: pre-resolve a non-lightmapped world material into <c>_materialCache</c>
    /// after its textures are warm, tagged under <see cref="WorldScope"/> so a later map change can forget it.</summary>
    public void WarmWorldMaterialOffThread(string shaderName)
    {
        if (string.IsNullOrEmpty(shaderName))
            return;
        bool prevScope = t_worldScope;
        t_worldScope = true;
        try
        {
            Material mat = ResolveMaterial(shaderName);
            if (mat is BaseMaterial3D bm)
                _ = bm.GetRid();
        }
        catch (Exception ex)
        {
            GD.Print($"[AssetSystem] off-thread world material warm '{shaderName}' failed ({ex.Message}); will resolve on demand.");
        }
        finally
        {
            t_worldScope = prevScope;
        }
    }

    /// <summary>OFF-THREAD-SAFE: pre-resolve a model material (or its autosprite variant when applicable)
    /// into the shared material caches after its textures are warm.</summary>
    public void WarmModelMaterialOffThread(string materialName)
    {
        if (string.IsNullOrEmpty(materialName))
            return;
        try
        {
            ShaderDef? def = GetShader(materialName);
            if (def is not null && ShaderCompiler.AutospriteAxial(def).HasValue)
            {
                if (ResolveAutospriteMaterial(materialName) is not null)
                    return; // MD3 autosprite models use the autosprite material exclusively
            }
            Material mat = ResolveModelMaterial(materialName);
            if (mat is BaseMaterial3D bm)
                _ = bm.GetRid();
        }
        catch (Exception ex)
        {
            GD.Print($"[AssetSystem] off-thread material warm '{materialName}' failed ({ex.Message}); will resolve on demand.");
        }
    }

    private static void AddWorldCompanions(HashSet<string> dest, string textureName)
    {
        string baseName = AssetPaths.StripImageExtension(textureName);
        if (!dest.Add(baseName))
            return;
        dest.Add(baseName + "_norm");
        dest.Add(baseName + "_gloss");
        dest.Add(baseName + "_glow");
        dest.Add(baseName + "_reflect");
    }

    private static readonly StringName HasReflectUniform = "has_reflect";
    private static readonly StringName NormalTexUniform = "normal_tex";
    private static readonly StringName HasNormalUniform = "has_normal";
    private static readonly StringName NormRgUniform = "norm_rg";
    private static readonly StringName GlossTexUniform = "gloss_tex";
    private static readonly StringName HasGlossUniform = "has_gloss";
    private static readonly StringName HasGlowUniform = "has_glow";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, (StringName Name, Variant Value)[]> _skinMaterialParams = new();

    /// <summary>Cached uniform snapshot for materials built by <see cref="TryBuildSkinMaterial"/> and
    /// <see cref="DpSurfaceShader"/> so <c>ShellCasings</c> and <c>ModelAnimator</c> can clone materials
    /// without <c>ShaderMaterial.Duplicate()</c> / <c>GetShaderParameter</c> render-thread flushes.</summary>
    internal static (StringName Name, Variant Value)[]? TryGetSkinParams(ShaderMaterial mat)
        => _skinMaterialParams.TryGetValue(mat, out var list) ? list : null;

    internal static void RecordShaderParams(ShaderMaterial mat, (StringName Name, Variant Value)[] snapshot)
        => _skinMaterialParams.AddOrUpdate(mat, snapshot);

    internal static void AppendShaderParam(ShaderMaterial mat, StringName name, Variant value)
    {
        if (_skinMaterialParams.TryGetValue(mat, out var existing))
        {
            var next = new (StringName Name, Variant Value)[existing.Length + 1];
            Array.Copy(existing, next, existing.Length);
            next[existing.Length] = (name, value);
            _skinMaterialParams.AddOrUpdate(mat, next);
        }
    }

    /// <summary>
    /// Fast clone of a <see cref="ShaderMaterial"/> without calling <c>Duplicate()</c> (which issues one
    /// synchronous <c>RenderingServer::material_get_param</c> round-trip per uniform). Falls back to
    /// <c>Duplicate()</c> when the source material was not built through our param-recorded factories.
    /// </summary>
    internal static ShaderMaterial CloneShaderMaterialFast(ShaderMaterial source, Shader? overrideShader = null)
    {
        if (_skinMaterialParams.TryGetValue(source, out var snapshot))
        {
            var copy = new ShaderMaterial
            {
                Shader = overrideShader ?? source.Shader,
                ResourceName = source.ResourceName,
                NextPass = source.NextPass,
            };
            for (int i = 0; i < snapshot.Length; i++)
                copy.SetShaderParameter(snapshot[i].Name, snapshot[i].Value);
            _skinMaterialParams.AddOrUpdate(copy, snapshot);
            return copy;
        }
        var dup = (ShaderMaterial)source.Duplicate();
        if (overrideShader is not null)
            dup.Shader = overrideShader;
        return dup;
    }

    /// <summary>
    /// Temporarily widen the S3TC block-compression admission gate to all logical CPUs during a loading screen
    /// (restored automatically on dispose). Never widens BC7/CVTT, which already fans out across cores internally.
    /// </summary>
    public static IDisposable BeginLoadConcurrencyBoost()
    {
        System.Threading.Interlocked.Increment(ref _loadBurstDepth);
        return new LoadBurstScope();
    }

    public static IDisposable BeginFullLoadCompressBurst()
    {
        System.Threading.Interlocked.Increment(ref _loadFullBurstDepth);
        return new LoadFullBurstScope();
    }

    private sealed class LoadBurstScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                System.Threading.Interlocked.Decrement(ref _loadBurstDepth);
        }
    }

    private sealed class LoadFullBurstScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                System.Threading.Interlocked.Decrement(ref _loadFullBurstDepth);
        }
    }

    private static int _loadBurstDepth;
    private static int _loadFullBurstDepth;
    private static System.Threading.SemaphoreSlim? _loadCompressGate;
    private static System.Threading.SemaphoreSlim? _loadCompressFullGate;

    /// <summary>Wait for any asynchronous DDS cache writes queued during load to finish hitting disk.</summary>
    public static void FlushPendingDdsSaves(int timeoutMs = 10_000)
    {
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() // capture-audit: the DDS cache flush timeout at load, no frame depends on it
            + timeoutMs * (System.Diagnostics.Stopwatch.Frequency / 1000L); // capture-audit: the DDS cache flush timeout at load, no frame depends on it
        while (System.Threading.Volatile.Read(ref _pendingDdsSaves) > 0
               && System.Diagnostics.Stopwatch.GetTimestamp() < deadline) // capture-audit: the DDS cache flush timeout at load, no frame depends on it
        {
            System.Threading.Thread.Sleep(5);
        }
    }

    private readonly record struct DdsWriteJob(
        string Dir, string FullPath, int Width, int Height, int Mips,
        string FourCc, uint Dxgi, byte[]? RawPixels, Image? DeferredImage, int BlockBytes,
        string? CopyFromPath = null, System.Threading.Tasks.TaskCompletionSource<bool>? OnComplete = null);

    private static int _pendingDdsSaves;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<DdsWriteJob> _ddsWriteQueue = new();
    private static readonly System.Threading.SemaphoreSlim _ddsWriteSignal = new(0);
    private static readonly System.Threading.SemaphoreSlim _ddsWriteSlots = new(512, 512);
    private static int _ddsWriterStarted;
    private static readonly System.Threading.SemaphoreSlim _loadUploadGate = new(2, 2);

    // A browser has one thread: nobody to keep out, and no way to wait.
    private static void Enter(System.Threading.SemaphoreSlim gate)
    {
        if (!VortexArena.Common.HostThreads.Browser) gate.Wait();
    }

    private static void Leave(System.Threading.SemaphoreSlim gate)
    {
        if (!VortexArena.Common.HostThreads.Browser) gate.Release();
    }

    private static void EnsureDdsWriterThread()
    {
        if (System.Threading.Interlocked.Exchange(ref _ddsWriterStarted, 1) != 0)
            return;
        for (int i = 0; i < 2; i++)
        {
            var t = new System.Threading.Thread(DdsWriterLoop)
            {
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.BelowNormal,
                Name = $"XG-DdsCacheWriter-{i}",
            };
            t.Start();
        }
    }

    private static void DdsWriterLoop()
    {
        while (true)
        {
            _ddsWriteSignal.Wait();
            if (!_ddsWriteQueue.TryDequeue(out DdsWriteJob job))
                continue;
            bool ok = false;
            try
            {
                if (job.CopyFromPath is { } srcPath)
                {
                    ok = CopyDdsFile(job.Dir, job.FullPath, srcPath);
                }
                else
                {
                    byte[] raw = job.RawPixels ?? job.DeferredImage!.GetData();
                    ok = WriteDdsFile(job.Dir, job.FullPath, job.Width, job.Height, job.Mips,
                        job.FourCc, job.Dxgi, raw, job.BlockBytes);
                }
            }
            catch
            {
                System.Threading.Interlocked.Increment(ref _ddsSaveFailed);
            }
            finally
            {
                job.OnComplete?.TrySetResult(ok);
                // Do not synchronously Dispose() job.DeferredImage: it may alias an uploaded original whose
                // Ref<Image> is still being released on the separate render thread (thread_model=2).
                System.Threading.Interlocked.Decrement(ref _pendingDdsSaves);
                _ddsWriteSlots.Release();
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loadWarmInFlight =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Run <paramref name="build"/> holding the upload gate. For callers that construct Godot GPU resources
    /// OUTSIDE <see cref="LoadTexture"/> — notably the menu warm's material wave, where
    /// <c>ShaderCompiler.Compile</c> builds a <c>Shader</c>/<c>ShaderMaterial</c> and any texture its stage
    /// list did not pre-warm falls through to a fresh upload. Those went through no gate at all, so the
    /// serialisation the warm's texture half is careful about did not cover its material half, and the
    /// driver-ingest saturation the gate exists to prevent could still happen on gameplay frames (the warm
    /// keeps running into a match by design).
    ///
    /// <para>Kept as an explicit method rather than exposing the lock object, so the gate cannot be taken
    /// somewhere that then does slow CPU work under it — the mistake this file has already made once.</para>
    /// </summary>
    public T WithUploadGate<T>(Func<T> build)
    {
        lock (_uploadGate)
            return build();
    }

    /// <summary>
    /// Resolve and decode a texture by extension-agnostic base name to a raw <see cref="Image"/> (no GPU
    /// upload, not cached). Used by callers that need direct pixel access — e.g. the skybox loader, which
    /// reorients each cube face on the CPU before uploading. Returns null if nothing resolves or the bytes
    /// fail to decode.
    /// </summary>
    public Image? LoadImage(string baseNameNoExt)
    {
        if (string.IsNullOrEmpty(baseNameNoExt))
            return null;
        string? vpath = _vfs.ResolveImage(baseNameNoExt);
        if (vpath == null)
            return null;
        if (LoadImageCache is not { } cache)
            return LoadImageFromVpath(vpath);
        // Callers convert and blit the image they are given, so each gets a copy of the kept one.
        if (!cache.TryGetValue(vpath, out Image? kept))
        {
            kept = LoadImageFromVpath(vpath);
            if (kept is null)
                return null;
            cache[vpath] = kept;
        }
        return (Image)kept.Duplicate();
    }

    /// <summary>
    /// Main-thread only, and null by default (nothing is kept; the native game never sets it). While an owner
    /// has a dictionary here, <see cref="LoadImage"/> decodes each file once and hands out copies. For a
    /// caller that builds many small things from the same few large images in turn - legacy compatibility
    /// mode builds each of a map's doors and platforms as its own mesh, and every one of them re-decoded the
    /// map's lightmap pages (two 2048 x 2048 JPEGs, ~80 ms a door, in the middle of play). The owner clears
    /// the dictionary when it is done; the images are plain memory until then.
    /// </summary>
    public Dictionary<string, Image>? LoadImageCache { get; set; }

    /// <summary>
    /// OFF-THREAD-SAFE. A small preview image for a material — the editor's texture browser (backlog T6).
    /// Its <c>qer_editorimage</c>, else its diffuse stage, else its name (see
    /// <see cref="ShaderPreview.ImageName"/>), decoded, decompressed and scaled to
    /// <paramref name="size"/>² RGBA8. NOT cached and NOT uploaded — the caller owns both.
    ///
    /// Deliberately not <see cref="LoadTexture"/>: that is the WORLD's texture cache and it never evicts, so
    /// browsing a ~2000-entry shader list through it would permanently retain every diffuse in the game —
    /// 512²-1024² apiece, gigabytes — plus a multi-second synchronous decode on the frame the dialog opens.
    /// Deliberately not <see cref="PredecodeTexture"/> either: that parks a FULL-resolution image that only a
    /// matching <see cref="LoadTexture"/> drains, so a browse would leak one per thumbnail.
    ///
    /// Off-thread safety is the chain <see cref="PredecodeTexture"/> already runs on a worker: a
    /// concurrent-dictionary VFS resolve, a <c>[ThreadStatic]</c>-scratch decode, and pure-CPU image work.
    /// </summary>
    public Image? LoadThumbnailImage(string materialName, int size)
    {
        string? name = ShaderPreview.ImageName(materialName, GetShader(materialName));
        if (string.IsNullOrEmpty(name) || size < 1)
            return null;

        Image? img = LoadImage(name);
        if (img is null || img.IsEmpty())
            return null;

        try
        {
            // A full-chain DXT .dds passes through this loader still COMPRESSED, and Image.Resize refuses a
            // compressed format — so decompress, and drop the mip chain that came with it, before scaling.
            if (img.IsCompressed() && img.Decompress() != Error.Ok)
                return null;
            if (img.HasMipmaps())
                img.ClearMipmaps();
            if (img.GetWidth() != size || img.GetHeight() != size)
                img.Resize(size, size, Image.Interpolation.Bilinear);
            if (img.GetFormat() != Image.Format.Rgba8)
                img.Convert(Image.Format.Rgba8);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] thumbnail for '{materialName}' failed: {ex.Message}");
            return null;
        }
        return img;
    }

    // -------------------------------------------------------------------------------------------------
    //  (§12.3-1) Decoded-image handoff — the off-thread half of a texture load. A model build's dominant
    //  cost was the SYNCHRONOUS texture pipeline (VFS read + TGA/DDS decode + GPU upload, ~395 ms of a
    //  ~750 ms player-model build, measured). The read+decode half is pure C# plus thread-tolerant Image
    //  creation (§5: "decode into an Image off-thread is what Godot's own threaded loader does"), so a
    //  worker pre-decodes into this handoff and the main-thread LoadTexture consumes it — leaving only
    //  the ImageTexture.CreateFromImage upload on the main thread.
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// A parked predecode: the decoded image, plus whether the worker already ran the FULL CPU prep
    /// (<see cref="MaybePicmip"/> → <see cref="EnsureMipmaps"/> → <see cref="MaybeCompress"/>).
    ///
    /// <para>The flag is carried rather than re-derived because <see cref="MaybePicmip"/> is not idempotent —
    /// running it twice halves the image twice — so "has this been prepared?" cannot be read off the image
    /// itself. (Compression can: a compressed image is visibly compressed. Picmip cannot.)</para>
    /// </summary>
    private readonly record struct Parked(Image Image, bool Prepared, ContentDedupKey? ContentKey = null);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Parked> _predecodedImages =
        new(StringComparer.Ordinal);

    /// <summary>
    /// OFF-THREAD-SAFE: resolve + decode one texture into the handoff so the next main-thread
    /// <see cref="LoadTexture"/> of the same name skips the read+decode. Idempotent; a miss is a no-op.
    /// (Worst case — the texture was already GPU-cached — the entry sits unused until consumed or
    /// <see cref="ClearPredecodedImages"/>.)
    ///
    /// <para>With <see cref="CompressOffThread"/> set this also runs picmip and the block compression here, so
    /// the whole CPU half of a texture load happens on the worker and the main thread is left with the upload
    /// alone. That is the difference between an encode that can use the lane's width and one that cannot: the
    /// main-thread <see cref="LoadTexture"/> is a single thread by definition, so encoding there is serial
    /// however many workers exist and whatever the CPU budget says.</para>
    /// </summary>
    /// <summary>True when <paramref name="baseNameNoExt"/> already resolves to a cached (or known-missing) entry
    /// in <see cref="_textureCache"/> so callers can skip redundant off-thread predecode jobs.</summary>
    public bool IsTextureCached(string baseNameNoExt)
    {
        if (string.IsNullOrEmpty(baseNameNoExt) || baseNameNoExt[0] == '$')
            return true;
        string? vpath = _vfs.ResolveImage(baseNameNoExt);
        if (vpath is null)
            return true;
        lock (_textureCacheGate)
            return _textureCache.ContainsKey(vpath);
    }

    public void PredecodeTexture(string baseNameNoExt, bool allowSlowEncoder = false)
    {
        int generation = _assetGeneration;
        if (string.IsNullOrEmpty(baseNameNoExt) || baseNameNoExt[0] == '$')
            return;
        // (perf 2026-07-03) Named scope: the worker-side read+decode was the biggest UNATTRIBUTED allocator in
        // the profiler (a 190 MB join-window frame carried no top-alloc scope) — per-thread Prof accumulators
        // make worker scopes cheap, and the alloc column now names this path in hitch trees.
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("stream.predecode");
        string? vpath = _vfs.ResolveImage(baseNameNoExt);   // ConcurrentDictionary-cached (thread-safe)
        if (vpath is null || _predecodedImages.ContainsKey(vpath))
            return;
        // Skip disk read + RGBA decode when this texture is already GPU-cached (or known absent). Without this,
        // live player joins re-decoded 8+ MB of already-cached textures on the worker lane and triggered Gen-2 GC.
        lock (_textureCacheGate)
            if (_textureCache.ContainsKey(vpath))
                return;

        // Back-pressure for the load pre-pass (see PredecodeParkCap). Workers decode much faster than the main
        // thread consumes, so without this the pre-pass would try to hold a whole map's pixels in RAM at once.
        // Never applied on the main thread: main is the DRAIN, so blocking it here would deadlock the cap.
        int cap = PredecodeParkCap;
        if (cap > 0 && !VortexArena.Common.Diagnostics.Prof.IsMainThread)
        {
            // Bounded rather than a true wait/notify: the consumer side is two call sites plus a Clear(), and a
            // missed wake would strand a worker for the rest of the load. A 20 s ceiling makes the worst case
            // "the pre-pass gave up and the main thread loads it the old way", which is merely slow.
            for (int spins = 0; _predecodedImages.Count >= cap && spins < 20_000; spins++)
            {
                // Main has stopped consuming images and is joining this worker.
                if (VortexArena.Game.Client.BackgroundAssetStreamer.IsShuttingDown)
                    return;
                System.Threading.Thread.Sleep(1);
            }
        }

        if (ForgeSkinShader.Owns(baseNameNoExt) && !VortexArena.Common.Diagnostics.Prof.IsMainThread)
            ForgeSkinShader.Prepare(_vfs);

        Image? img = LoadImageFromVpath(vpath, allowPremip: true, out ContentDedupKey? contentKey, out Texture2D? dedupTex);
        if (dedupTex is not null)
        {
            lock (_textureCacheGate)
                PublishTextureLocked(vpath, dedupTex, contentKey, generation, onlyIfAbsent: true);
            SaveDedupAliasDdsCache(vpath, contentKey);
            return;
        }
        if (img is null)
            return;
        byte companionFlags = InspectCompanionContent(vpath, img, generation);
        if (TryGetInertCompanionSingleton(vpath, companionFlags, out Texture2D inertReplacement))
        {
            img.Dispose();
            lock (_textureCacheGate)
                PublishTextureLocked(vpath, inertReplacement, contentKey: null, generation, onlyIfAbsent: true);
            return;
        }
        // Skip the encoder probe (which boots Betsy's background RenderingDevice in Godot 4.4+)
        // when the image is already block-compressed or compression is disabled.
        bool prepared = img.IsCompressed() || TextureCompression <= 0 || EncodeOffThread;
        if (prepared)
        {
            PrepareDecoded(vpath, img, DdsCacheRoot, contentKey: contentKey);  // picmip + mips + block compress, all on the WORKER
        }
        else if (allowSlowEncoder && CompressOffThread && !VortexArena.Common.Diagnostics.Prof.IsMainThread)
        {
            // Mid-match / live-streamed player models under gl_texturecompression 2 (BC7): encode with the
            // pure-managed Bc7Mode6Encoder on this BelowNormal worker instead of deferring to the frame thread
            // (which froze live gameplay for 8-17 s) or calling Godot's CVTT (which saturates WorkerThreadPool
            // and stalls rendered frames by 0.6-2.1 s each).
            MaybePicmip(vpath, img);
            EnsureMipmaps(vpath, img);
            if (TryCompressManagedBc7(vpath, img, DdsCacheRoot, contentKey: contentKey) is { } compressed)
            {
                img.Dispose();
                img = compressed;
                prepared = true;
            }
            else if (img.IsCompressed() || img.IsEmpty() || !img.HasMipmaps()
                || !TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            {
                prepared = true;
            }
        }
        else
        {
            EnsureMipmaps(vpath, img);   // on the WORKER — the main-thread upload then includes mips for free
        }
        bool added;
        lock (_textureCacheGate)
            added = generation == _assetGeneration && _predecodedImages.TryAdd(vpath, new Parked(img, prepared, contentKey));
        if (!added)
            img.Dispose();
    }

    /// <summary>
    /// Block-compress an already-picmipped, mipmapped image to BC7 on the calling worker thread using
    /// <see cref="Bc7Mode6Encoder"/> (no Godot <c>WorkerThreadPool</c> contention), bank it in the DDS cache,
    /// and record the timing in the session compression counters. Returns null when the image is ineligible.
    /// </summary>
    private Image? TryCompressManagedBc7(string vpath, Image source, string? cacheRoot, ContentDedupKey? contentKey = null)
    {
        if (TextureCompression <= 0 || source.IsCompressed() || source.IsEmpty() || !source.HasMipmaps())
            return null;
        if (!TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            return null;
        if (VortexArena.Game.Client.BackgroundAssetStreamer.IsShuttingDown)
            return null;

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: BC7 texture compression telemetry counter
        try
        {
            using var _ = VortexArena.Common.Diagnostics.Prof.Sample("tex.compress");
            if (source.GetFormat() != Image.Format.Rgba8)
                source.Convert(Image.Format.Rgba8);
            int width = source.GetWidth();
            int height = source.GetHeight();
            int levels = source.GetMipmapCount() + 1;
            byte[] rgba = source.GetData();
            if (rgba.Length < Bc7Mode6Encoder.ChainRgbaBytes(width, height, levels))
                return null;
            byte[]? blocks = Bc7Mode6Encoder.EncodeChain(rgba, width, height, levels,
                () => VortexArena.Game.Client.BackgroundAssetStreamer.IsShuttingDown);
            if (blocks is null)
                return null;
            Image compressed = Image.CreateFromData(width, height, true, Image.Format.BptcRgba, blocks);
            if (compressed.IsEmpty())
            {
                compressed.Dispose();
                return null;
            }
            System.Threading.Interlocked.Increment(ref _compressOk);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: BC7 texture compression telemetry counter
            long micros = (t1 - t0) * 1_000_000L / System.Diagnostics.Stopwatch.Frequency; // capture-audit: BC7 texture compression telemetry counter
            System.Threading.Interlocked.Add(ref _compressMicros, micros);
            if (VortexArena.Common.Diagnostics.Prof.IsMainThread)
                System.Threading.Interlocked.Add(ref _compressMicrosMain, micros);
            lock (_compressWallGate)
            {
                if (_compressWallFirst == 0 || t0 < _compressWallFirst) _compressWallFirst = t0;
                if (t1 > _compressWallLast) _compressWallLast = t1;
            }
            if (DdsSave)
                SaveDdsCache(vpath, compressed, cacheRoot, contentKey: contentKey);
            return compressed;
        }
        catch (Exception ex)
        {
            GD.Print($"[AssetSystem] managed BC7 compression skipped for '{vpath}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// (§12.8) Generate mipmaps on a decoded texture image. DP mipmaps every world/model texture (its GL
    /// texture default), but the port uploaded level-0-only images while every material samples with a
    /// <c>*_mipmap_anisotropic</c> filter — so distant/oblique surfaces aliased and shimmered (WORSE than DP)
    /// and minified sampling thrashed the texture cache. Generating mips is therefore BOTH a fidelity fix and
    /// a GPU win. Lightmap pages (<c>lm_NNNN</c>) are excluded — DP samples lightmaps unmipped; keep them
    /// byte-exact. No-op when mips already exist (DDS files can carry them) or the format can't (compressed).
    /// </summary>
    private static void EnsureMipmaps(string vpath, Image image)
    {
        // A decode that failed under memory pressure (Godot's alloc_static returning null on a full disk / OOM)
        // can hand back a non-null Image whose pixel buffer never allocated; Godot's NATIVE GenerateMipmaps then
        // dereferences that empty buffer and hard-SIGSEGVs the whole process (observed: a 100%-full disk → pagefile
        // exhaustion → alloc_static null → segfault here). Skip an empty image — this also covers a truncated /
        // corrupt asset that decoded to nothing. NOTE: this cannot save an OOM that fails INSIDE GenerateMipmaps'
        // own mip-chain allocation; a native segfault is uncatchable from managed code — freeing memory/disk is the
        // only remedy for that.
        if (image.IsEmpty())
        {
            GD.PrintErr($"[AssetSystem] '{vpath}': image has no pixel data (decode likely failed — low memory/disk?); skipping mipmaps.");
            return;
        }
        if (image.HasMipmaps() || image.IsCompressed())
            return;
        int slash = vpath.LastIndexOf('/');
        string file = slash >= 0 ? vpath[(slash + 1)..] : vpath;
        if (file.StartsWith("lm_", StringComparison.OrdinalIgnoreCase))
            return; // lightmap/deluxe page — sampled unmipped, exactly like DP
        if (image.GenerateMipmaps() != Error.Ok)
            GD.Print($"[AssetSystem] mipmap generation skipped for '{vpath}' (unsupported format)");
    }

    /// <summary>
    /// OFF-THREAD-SAFE: pre-decode every texture a material build will probe. For a plain texture material:
    /// the base + the channel-suffix companions (<c>_norm/_gloss/_glow/_reflect</c> + the skin-shader masks
    /// <c>_shirt/_pants</c>). For a Q3 <em>shader</em> material (the path the first staged-build measurement
    /// missed — a 434 ms main-thread decode): every stage's <c>map</c>/<c>animMap</c> frame, each with the
    /// same companion probes (mirroring ShaderCompiler's CompanionBase wiring). Misses are cheap (the VFS
    /// resolve cache short-circuits them); <c>_shaders</c> is immutable after construction, so reading it
    /// from the worker is safe.
    /// </summary>
    public void PredecodeMaterialTextures(string materialName)
    {
        foreach (string name in EnumerateMaterialTextureNames(materialName))
            PredecodeTexture(name);
    }

    /// <summary>
    /// OFF-THREAD-SAFE: every texture base-name a material build will probe (the base/stage maps + the
    /// channel-suffix companions). The single source for both the worker-side predecode and the per-texture
    /// upload staging (§12.6) — names that don't resolve are cheap no-ops downstream.
    /// </summary>
    public List<string> EnumerateMaterialTextureNames(string materialName)
    {
        var names = new List<string>(8);
        if (string.IsNullOrEmpty(materialName))
            return names;
        string key = StripShaderExtension(materialName);

        if (_shaders.TryGetValue(key, out ShaderDef? def))
        {
            foreach (ShaderStage stage in def.Stages)
            {
                if (!stage.IsLightmap && !stage.IsWhiteImage && !string.IsNullOrEmpty(stage.MapTexture))
                    AddWithCompanions(names, stage.MapTexture);
                if (stage.AnimMap is { Frames.Length: > 0 } anim)
                    foreach (string frame in anim.Frames)
                        AddWithCompanions(names, frame);
            }
            if (def.Stages.Count == 0)
                AddWithCompanions(names, key);
            return names;
        }

        AddWithCompanions(names, key);
        return names;
    }

    private static void AddWithCompanions(List<string> names, string textureName)
    {
        string baseName = AssetPaths.StripImageExtension(textureName);
        if (names.Contains(baseName))
            return;
        names.Add(baseName);
        names.Add(baseName + "_norm");
        names.Add(baseName + "_gloss");
        names.Add(baseName + "_glow");
        names.Add(baseName + "_reflect");
        names.Add(baseName + "_shirt");
        names.Add(baseName + "_pants");
        if (ForgeSkinShader.Owns(baseName))
            names.Add(baseName + "_orm");
    }

    /// <summary>
    /// Compress an about-to-be-uploaded image to a block format when <see cref="TextureCompression"/> asks for
    /// it, cutting its VRAM ~4× (RGBA8 → DXT5/BC7) or ~8× (opaque → DXT1). No-op when the setting is off, when
    /// the image already arrived compressed (the DDS pass-through path — recompressing would be lossy for
    /// nothing), or when it has no mip chain: Godot compresses the whole chain at once, and an unmipped
    /// compressed texture would alias badly on a minified world surface.
    ///
    /// <para>Lightmap pages are excluded for the same reason <see cref="EnsureMipmaps"/> excludes them — DP
    /// samples them unmipped and byte-exact, and block artefacts in a lightmap show up as visible blotching
    /// across large flat surfaces.</para>
    ///
    /// <para>Cost: this is real CPU per texture (BPTC especially — it is the "Good" setting because it is the
    /// slow one). On the menu warm that lands on a worker and is free; on a cold in-match load it is on
    /// whichever thread asked. Failures are non-fatal — the uncompressed image simply uploads as before.</para>
    /// </summary>
    // Compression engagement counters (drained into the session census — a build where the feature silently
    // no-ops must name itself). _s3tcAvailable: -1 unprobed, 0 absent (template build), 1 present (editor).
    private static int _compressOk, _compressFellBack, _compressFailed;
    // Wall time spent inside MaybeCompress, summed across every worker that ran one. Interlocked because the
    // asset streamer compresses on several threads at once; the sum is therefore CPU-time-across-threads, not
    // elapsed - which is the honest number to report for a parallel stage, and is labelled as such.
    private static long _compressMicros;
    // ...of which was paid ON THE FRAME THREAD. A thread-time total alone cannot distinguish "eight threads for
    // one second" from "one thread for eight seconds", and those have opposite fixes, so the split is recorded
    // rather than inferred. See CompressionTimeReport.
    private static long _compressMicrosMain;
    // First encode start and last encode end, as Stopwatch ticks, so the report can state the WALL span the
    // encodes occupied. thread-time / wall-span is the parallelism actually achieved: 1.0 means strictly serial
    // no matter how many threads were nominally available.
    private static long _compressWallFirst, _compressWallLast;
    private static readonly object _compressWallGate = new();
    private static int _ddsSaved, _ddsSaveFailed;

    /// <summary>
    /// DarkPlaces <c>r_texture_dds_save</c>: after compressing a texture, write it to
    /// <c>&lt;userdir&gt;/data/dds/&lt;name&gt;.dds</c> so the next launch loads the blocks instead of
    /// re-encoding them. Set by ClientSettings; a plain static for the same worker-thread reason as
    /// <see cref="TextureCompression"/>.
    /// </summary>
    public static bool DdsSave { get; set; } = true;

    /// <summary>(P6) <c>r_texture_dds_debug</c>: name every texture that reaches the encoder and say whether a
    /// cache file for it already exists on disk — the two ways a texture can re-encode (never cached vs cached
    /// but not readable back) are indistinguishable in the summary line.</summary>
    public static bool DdsDebug { get; set; }

    /// <summary>
    /// <c>r_texturecompression_offthread</c>: run the CPU half of a texture load — picmip, mipmaps and the
    /// block compression — on the asset streamer's worker lane rather than on the frame thread.
    ///
    /// <para><b>Why this exists.</b> A map load pre-decodes each texture on a worker and then calls
    /// <c>LoadTexture</c> on the main thread, and <em>that</em> is where compression sat. So the encode was
    /// serial by construction: one thread, one texture at a time, no matter how wide the worker lane was or
    /// what <see cref="CompressCpuBudget"/> allowed. It is also why the budget knob measured as a no-op — you
    /// cannot cap the concurrency of something that has none.</para>
    ///
    /// <para>Off-thread encoding is not new ground: the menu warm has always compressed on a worker
    /// (<see cref="WarmTextureOffThread"/> → <c>PrepareImage</c>), so the thread-safety of
    /// <c>Image.Compress</c> and of the DDS cache write is already exercised in production. This puts the map
    /// load on the same path.</para>
    ///
    /// <para>The frame-thread path remains for anything that reaches <c>LoadTexture</c> without a predecode —
    /// a lazy mid-match load, an editor probe — which is exactly where the old behaviour's hitch lived.</para>
    ///
    /// <para><b>Never applies to BC7</b> (see <see cref="EncodeOffThread"/>): the pre-pass warms every texture
    /// a material COULD probe, ~45% more than the build consumes, and speculative work is only free when it is
    /// free. S3TC costs ~0.01 CPU-seconds per megapixel and eight workers absorb the waste; BC7 costs ~2.3 and
    /// already saturates the machine on its own, so the same waste is ~420 ms of pure added wall-clock each.</para>
    /// </summary>
    public static bool CompressOffThread { get; set; } = true;

    /// <summary>Whether the worker predecode should do the block compression as well as the decode: only when
    /// the caller asked for it AND the cheap codec (S3TC, not BC7) will run it. See
    /// <see cref="UsesBptcEncoder"/>.</summary>
    private static bool EncodeOffThread => CompressOffThread && !UsesBptcEncoder();

    /// <summary>
    /// <c>r_streamer_prepass</c>: how many decoded images the load pre-pass may leave parked in the handoff at
    /// once. 0 disables the pre-pass entirely; a positive value is both the switch and the depth.
    ///
    /// <para>It is a depth rather than a plain on/off because a parked image is a full mip chain in RAM and the
    /// workers decode far faster than the main thread consumes: stormkeep's texture set is ~3 GB uncompressed
    /// (~950 MB compressed) by the VRAM census, so an unbounded pre-pass would try to hold the entire map's
    /// pixels at once. <see cref="PredecodeTexture"/> makes a worker wait here rather than park past the cap —
    /// back-pressure, with the main thread as the drain.</para>
    /// </summary>
    public static int PredecodeParkCap { get; set; }

    /// <summary>How many images are parked in the predecode handoff right now (diagnostics + back-pressure).</summary>
    public int PredecodeParkedCount => _predecodedImages.Count;

    /// <summary>
    /// Share of the machine texture compression may claim, 0..1 (<c>r_texturecompression_cpubudget</c>).
    /// Same contract as the editor bake's <c>EditorLightBake.CpuBudget</c>, and for the same reason: this is
    /// the other job here that can make a desktop unusable while it runs, and "how much of my computer does
    /// this get" belongs to whoever is sitting at it.
    ///
    /// <para><b>What it caps.</b> How many textures encode CONCURRENTLY on the CPU codec (S3TC/etcpak). It is
    /// live now that <c>r_streamer_prepass</c> feeds the encode from the worker lane; before that it measured
    /// as an exact no-op (budget 1.0 vs 0.25: 20,711 ms vs 20,821 ms), because compression ran on the frame
    /// thread and one thread has no concurrency to cap.</para>
    ///
    /// <para>It has little to say about BC7, which never reaches the worker lane in the first place (see
    /// <see cref="EncodeOffThread"/>) and already fans out across ~13 of 24 cores inside CVTT. Throttling
    /// callers of an already-parallel encoder measured SLOWER, not safer — see <see cref="UsesBptcEncoder"/>.</para>
    /// </summary>
    public static float CompressCpuBudget
    {
        get => _compressCpuBudget;
        set
        {
            float v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _compressCpuBudget) < 0.001f)
                return;
            _compressCpuBudget = v;
            _compressGate?.Dispose();
            _compressGate = new System.Threading.SemaphoreSlim(BudgetWidth, BudgetWidth);
        }
    }

    private static float _compressCpuBudget = 0.75f;

    /// <summary>Concurrent encodes for the current budget: at least one, never more than the machine has.</summary>
    private static int BudgetWidth =>
        Math.Clamp((int)MathF.Round(System.Environment.ProcessorCount * _compressCpuBudget), 1,
            System.Environment.ProcessorCount);

    /// <summary>
    /// Admission gate for encodes. A semaphore rather than a dedicated thread pool because the callers are
    /// already threads we do not own — the asset streamer's workers, which arrive here mid-decode. Throttling
    /// them where they are keeps the budget honest without a second scheduler and without moving the work off
    /// the thread that is holding the decoded image.
    /// </summary>
    private static System.Threading.SemaphoreSlim? _compressGate;
    // BC7/CVTT internally fans out across Godot's WorkerThreadPool (~13 cores); admitting >1 concurrent
    // CVTT call oversubscribes the machine and slows wall-clock encodes down. Serialize BC7 encodes strictly.
    private static readonly System.Threading.SemaphoreSlim _bptcCompressGate = new(1, 1);

    /// <summary>
    /// True when this texture will be encoded as <b>BPTC/BC7</b> rather than S3TC: either BC7 was asked for, or
    /// S3TC was and this build has no S3TC encoder so it falls back to BC7.
    ///
    /// <para><b>What makes BC7 different, measured.</b> Godot routes BPTC to CVTT — a CPU encoder dispatched
    /// across <c>WorkerThreadPool.get_thread_count()</c> threads — and it costs about <b>2.3 CPU-seconds per
    /// megapixel</b> against S3TC/etcpak's <b>0.01</b>, roughly 190x, for +9.8 dB (<c>texcompress_bench</c>).
    /// During a cold BC7 load this process burns <b>13.4 of 24 cores</b> continuously and drops to ~2 the
    /// instant the encode ends. So BC7 is not slow because it is serialised — it is already using most of the
    /// machine — it is slow because the work is genuinely enormous.</para>
    ///
    /// <para>Which is exactly why it must not be given speculative work. Three cold stormkeep loads:</para>
    /// <list type="bullet">
    ///   <item>encode on the frame thread, 287 textures — <b>120,595 ms</b></item>
    ///   <item>pre-pass, 8 workers, 411 textures — <b>144,351 ms</b> (oversubscription, not parallelism)</item>
    ///   <item>the same with encodes admitted one at a time, 415 textures — <b>180,758 ms</b> (starves it)</item>
    ///   <item>pre-pass with the encode kept on main, 287 textures — <b>115,256 ms</b></item>
    /// </list>
    /// <para>The pre-pass warms every companion and stage a material could probe, ~45% more textures than the
    /// build consumes. An 8-wide etcpak absorbs that; BC7 cannot. See <see cref="CompressOffThread"/>.</para>
    ///
    /// <para><b>Historical note:</b> this was called <c>UsesBetsy</c> and documented as "Godot routes BPTC to
    /// Betsy, one RenderingDevice on one thread". That was wrong — Betsy implements BC1/3/4/5/6H and ETC, not
    /// BC7 — and the CPU trace above is what disproved it. The behaviour it selects was right either way.</para>
    /// </summary>
    private static bool UsesBptcEncoder() => TextureCompression >= 2 || !S3tcEncoderAvailable();

    private static int _s3tcAvailable = -1, _bptcAvailable = -1;
    private static bool _noEncoderWarned;

    /// <summary>
    /// One-line engagement summary for the session census.
    ///
    /// <para>Reports the encoder probe's CACHED result and never forces one. That distinction is load-bearing:
    /// <see cref="ProbeEncoder"/> calls <c>Image.Compress</c>, and in Godot 4.4+ that routes to the Betsy GPU
    /// compressor, which spins up a background thread owning its own <see cref="RenderingDevice"/>. Godot then
    /// finalizes that device off the render thread at exit ("This function (finalize) can only be called from
    /// the render thread", plus two leaked <c>Object</c> instances — Betsy's compressor is a bare <c>Object</c>).
    /// A census that probed eagerly booted all of that in runs that never compressed a single texture, including
    /// every <c>gl_texturecompression 0</c> run. Verified: headless (no RenderingDevice, so no Betsy) never
    /// leaks.</para>
    /// </summary>
    public static string CompressionStats()
    {
        string s3tc = _s3tcAvailable switch
        {
            1 => "yes",
            0 => "NO (template lacks etcpak encoders; BC7 fallback)",
            _ => "unprobed (nothing compressed this session)",
        };
        return $"compression: mode {TextureCompression}, s3tc {s3tc}"
             + $", ok {_compressOk}, bc7-fallback {_compressFellBack}, failed {_compressFailed}";
    }

    /// <summary>Probe once whether this build can encode S3TC (see the fallback note in MaybeCompress).</summary>
    private static bool S3tcEncoderAvailable()
    {
        if (_s3tcAvailable < 0)
            _s3tcAvailable = ProbeEncoder(Image.CompressMode.S3Tc);
        return _s3tcAvailable == 1;
    }

    /// <summary>Probe once whether this build can encode BPTC/BC7 (cvtt is template-excluded unless built
    /// with <c>cvtt_export_templates=yes</c>).</summary>
    private static bool BptcEncoderAvailable()
    {
        if (_bptcAvailable < 0)
            _bptcAvailable = ProbeEncoder(Image.CompressMode.Bptc);
        return _bptcAvailable == 1;
    }

    private static int ProbeEncoder(Image.CompressMode mode)
    {
        var probe = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
        probe.Fill(Colors.White);
        int ok = probe.Compress(mode, Image.CompressSource.Generic) == Error.Ok ? 1 : 0;
        probe.Dispose();
        return ok;
    }

    private bool MaybeCompress(string vpath, Image image, string? cacheRoot = null, bool deferDdsSave = false, ContentDedupKey? contentKey = null)
    {
        // Cheap pre-check before taking the gate: the great majority of calls bail immediately (compression
        // off, already compressed, category disabled), and queueing those behind the budget would serialise
        // work that costs nothing.
        if (TextureCompression <= 0 || image.IsCompressed() || image.IsEmpty() || !image.HasMipmaps())
            return false;
        if (!TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            return false;

        // All S3TC formats (DXT1, DXT5, and BC5 normals) encode via CPU etcpak (_compress_bc). Cap concurrent
        // AVX2 etcpak encodes to physical core count (~half logical CPUs on SMT, 3 on 6 vCPUs) so two AVX2
        // encodes never contend on a shared FPU while remaining workers decode PNGs/mipmaps/DDS concurrently.
        // BC7/CVTT already saturates Godot's WorkerThreadPool internally, so admit strictly one encode at a time.
        System.Threading.SemaphoreSlim gate;
        bool bptc = UsesBptcEncoder();
        if (bptc)
        {
            gate = _bptcCompressGate;
        }
        else if (System.Threading.Volatile.Read(ref _loadFullBurstDepth) > 0)
        {
            int burstWidth = Math.Clamp((System.Environment.ProcessorCount + 1) / 2, 2, 4);
            gate = _loadCompressFullGate ??= new System.Threading.SemaphoreSlim(burstWidth, burstWidth);
        }
        else if (System.Threading.Volatile.Read(ref _loadBurstDepth) > 0)
        {
            int setupWidth = Math.Clamp(System.Environment.ProcessorCount / 2, 2, 3);
            gate = _loadCompressGate ??= new System.Threading.SemaphoreSlim(setupWidth, setupWidth);
        }
        else
        {
            gate = _compressGate ??= new System.Threading.SemaphoreSlim(BudgetWidth, BudgetWidth);
        }
        Enter(gate);
        bool shouldSaveDds = false;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: BC7 texture compression telemetry counter // capture-audit: texture-encode timing for the load report
        try { shouldSaveDds = MaybeCompressCore(vpath, image, cacheRoot); }
        finally
        {
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: texture-encode timing for the load report
            long micros = (t1 - t0) * 1_000_000L / System.Diagnostics.Stopwatch.Frequency; // capture-audit: texture-encode timing for the load report
            System.Threading.Interlocked.Add(ref _compressMicros, micros);
            if (VortexArena.Common.Diagnostics.Prof.IsMainThread)
                System.Threading.Interlocked.Add(ref _compressMicrosMain, micros);
            // A short lock rather than a CAS pair: two long writes per encode, against an encode that costs
            // milliseconds, is not measurable — and min/max of two independent Interlocked fields is racy.
            lock (_compressWallGate)
            {
                if (_compressWallFirst == 0 || t0 < _compressWallFirst) _compressWallFirst = t0;
                if (t1 > _compressWallLast) _compressWallLast = t1;
            }
            Leave(gate);
        }
        if (deferDdsSave)
            return shouldSaveDds;
        // Queue DDS cache persistence AFTER releasing the compression gate so disk I/O / GetData never
        // blocks another worker from entering etcpak.
        if (shouldSaveDds)
            SaveDdsCache(vpath, image, cacheRoot, contentKey: contentKey);
        return false;
    }

    /// <summary>
    /// One line naming what texture compression cost this session, for the load timeline.
    ///
    /// <para>It exists because the cost was INVISIBLE: gl_texturecompression turns ~290 textures into a
    /// multi-thread encode on every launch, and nothing in the loading stages said so - the time simply
    /// appeared inside precache.weapons and render.setup, which are named after something else entirely.
    /// Measured on this box: mode 2 (BC7) adds ~100 s to a map load, mode 1 (S3TC) ~4 s.</para>
    ///
    /// <para>The line reports thread-time, the WALL span the encodes occupied, and how much of the thread-time
    /// was paid on the frame thread — because a bare thread-time total cannot distinguish "eight threads for one
    /// second" from "one thread for eight seconds", and those two have opposite fixes. <c>Nx parallel</c> is
    /// thread-time over wall span: 1.0 means strictly serial however many workers existed.</para>
    /// </summary>
    public static string CompressionTimeReport()
    {
        int n = _compressOk + _compressFellBack + _compressFailed;
        if (n == 0)
            return TextureCompression > 0
                ? $"textures.compress: nothing compressed (gl_texturecompression {TextureCompression}, no eligible textures)"
                : "textures.compress: off (gl_texturecompression 0)";
        double ms = System.Threading.Interlocked.Read(ref _compressMicros) / 1000.0;
        double mainMs = System.Threading.Interlocked.Read(ref _compressMicrosMain) / 1000.0;
        long first, last;
        lock (_compressWallGate) { first = _compressWallFirst; last = _compressWallLast; }
        double wallMs = first == 0 ? 0.0
            : (last - first) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; // capture-audit: texture-encode timing for the load report
        string what = TextureCompression >= 2 ? "BC7/BPTC, high quality" : "S3TC/DXT, fast";
        string cache = _ddsSaved > 0
            ? $"; cached {_ddsSaved} to {Formats.Vfs.VirtualFileSystem.DdsCacheDir}/ - next launch skips this"
            : (DdsSave ? "" : "; dds cache OFF (r_texture_dds_save 0)");
        if (_ddsSaveFailed > 0)
            cache += $" ({_ddsSaveFailed} cache writes failed)";
        string shape = wallMs > 1.0
            ? $" in {wallMs:0} ms wall ({ms / wallMs:0.00}x parallel, {mainMs * 100.0 / Math.Max(ms, 0.001):0}% on the frame thread)"
            : "";
        return $"textures.compress: {ms:0} ms of thread-time over {n} textures{shape} "
             + $"(gl_texturecompression {TextureCompression} - {what}){cache}";
    }

    /// <summary>
    /// Before 2026-11-20 a JPEG's "_alpha" companion was ignored (see <see cref="WithAlphaCompanion"/>), so a
    /// texture like models/sprites/minigame_busy or Pyria's hair was encoded opaque and banked that way; the
    /// cache outranks the source, so it would stay opaque. Once per cache directory this deletes the banked
    /// copy of every JPEG that has a companion and leaves a marker. Call it BEFORE the root is mounted: a
    /// mount indexes the files it finds, and a file deleted under a live index fails to read.
    /// </summary>
    public static void DropOpaqueJpegAlphaCacheEntries(VirtualFileSystem data, string root)
    {
        const string Marker = ".jpeg-alpha-companions-1";
        try
        {
            if (!System.IO.Directory.Exists(root)) return;
            List<string>? stems = null;
            foreach (string dir in System.IO.Directory.GetDirectories(root, "dds*"))
            {
                string name = System.IO.Path.GetFileName(dir);
                if (name.Length < 4 || !name[3..].All(char.IsAsciiDigit)) continue;
                string marker = System.IO.Path.Combine(dir, Marker);
                if (System.IO.File.Exists(marker)) continue;
                stems ??= data.Find("", "jpg").Concat(data.Find("", "jpeg"))
                    .Where(k => k.EndsWith("_alpha.jpg", StringComparison.Ordinal) || k.EndsWith("_alpha.jpeg", StringComparison.Ordinal))
                    .Select(k => k[..k.LastIndexOf("_alpha.", StringComparison.Ordinal)])
                    .ToList();
                int dropped = 0;
                foreach (string stem in stems)
                {
                    string banked = System.IO.Path.Combine(dir, stem.Replace('/', System.IO.Path.DirectorySeparatorChar)) + ".dds";
                    if (!System.IO.File.Exists(banked)) continue;
                    System.IO.File.Delete(banked);
                    dropped++;
                }
                System.IO.File.WriteAllText(marker, "JPEG textures with an _alpha companion are banked with their alpha from here on.\n");
                if (dropped > 0) GD.Print($"[AssetSystem] dropped {dropped} opaque cached textures that have a JPEG alpha companion ({dir}).");
            }
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            GD.PrintErr($"[AssetSystem] texture cache cleanup in '{root}' failed: {e.Message}");
        }
    }

    /// <summary>
    /// Persist a just-compressed image as DDS beside the user gamedir's <c>dds/</c> tree, which the VFS mounts
    /// and (with r_texture_dds_load) prefers on the next run.
    ///
    /// <para>Writes to the USER gamedir, never into mounted content: a cache must not mutate a shipped pk3dir,
    /// and the user dir is already the highest-priority mount, so what we write is what gets found. Failures
    /// are counted and swallowed — a read-only disk or a full one should cost the cache, not the load.</para>
    /// </summary>
    private void SaveDdsCache(string vpath, Image image, string? cacheRoot = null, bool deferCopy = false,
        ContentDedupKey? contentKey = null, System.Threading.Tasks.TaskCompletionSource<bool>? preRegisteredReady = null)
    {
        // Delayed compression can finish after unmount. Require a positive base source.
        if (!_vfs.BaseExists(vpath))
        {
            preRegisteredReady?.TrySetResult(false);
            if (deferCopy) image.Dispose();
            return;
        }
        string? fourCc = null;
        uint dxgi = 0;
        int blockBytes;
        switch (image.GetFormat())
        {
            case Image.Format.Dxt1: fourCc = DdsWriter.FourCcDxt1; blockBytes = 8; break;
            case Image.Format.Dxt3: fourCc = DdsWriter.FourCcDxt3; blockBytes = 16; break;
            case Image.Format.Dxt5: fourCc = DdsWriter.FourCcDxt5; blockBytes = 16; break;
            case Image.Format.RgtcR: fourCc = DdsWriter.FourCcBc4; blockBytes = 8; break;
            case Image.Format.RgtcRg: fourCc = DdsWriter.FourCcBc5; blockBytes = 16; break;
            case Image.Format.BptcRgba: fourCc = DdsWriter.Dx10; dxgi = DdsWriter.DxgiBc7Unorm; blockBytes = 16; break;
            default:
                preRegisteredReady?.TrySetResult(false);
                return;   // not a block format we can express; nothing to cache
        }

        int width = image.GetWidth();
        int height = image.GetHeight();
        int mips = Math.Max(1, image.GetMipmapCount() + 1);
        byte[]? rawPixels = deferCopy ? null : image.GetData();
        System.Threading.Tasks.TaskCompletionSource<bool>? ready = preRegisteredReady ?? RegisterDdsSource(vpath, contentKey, cacheRoot);
        SaveDdsCacheRaw(vpath, width, height, mips, fourCc, dxgi, rawPixels, deferCopy ? image : null, blockBytes, cacheRoot, ready);
    }

    private static bool TryBuildDdsCachePath(string vpath, string? cacheRoot, out string dir, out string full)
    {
        dir = string.Empty;
        full = string.Empty;
        // (P6) Never cache a texture that CAME from the cache. The vpath here is where the bytes were found,
        // so a texture loaded from dds/textures/foo.dds stems to "dds/textures/foo" and would be written to
        // dds/dds/textures/foo.dds — a path nothing ever reads.
        if (vpath.StartsWith("dds/", StringComparison.OrdinalIgnoreCase)
            || vpath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            return false;

        // (P7) Into the MODE-TAGGED directory the resolver probes, not the shared dds/ tree — so a cache
        // banked at gl_texturecompression 1 cannot silently satisfy a player who has since set 2, and so
        // our writes never shadow the game's own shipped dds/ files.
        string cacheDir = Formats.Vfs.VirtualFileSystem.DdsCacheDir;
        if (cacheDir.Length == 0)
            return false;
        string stem = AssetPaths.StripImageExtension(AssetPaths.Normalize(vpath));
        string rel = System.IO.Path.Combine(cacheDir, stem.Replace('/', System.IO.Path.DirectorySeparatorChar)) + ".dds";
        full = System.IO.Path.Combine(cacheRoot ?? UserPaths.GameDir, rel);
        string? d = System.IO.Path.GetDirectoryName(full);
        if (d is null)
            return false;
        dir = d;
        return true;
    }

    private static void SaveDdsCacheRaw(string vpath, int width, int height, int mips,
        string fourCc, uint dxgi, byte[]? rawPixels, Image? deferredImage, int blockBytes,
        string? cacheRoot = null, System.Threading.Tasks.TaskCompletionSource<bool>? onComplete = null)
    {
        try
        {
            if (!TryBuildDdsCachePath(vpath, cacheRoot, out string dir, out string full))
            {
                onComplete?.TrySetResult(false);
                return;
            }

            if (VortexArena.Common.HostThreads.Browser)
            {
                onComplete?.TrySetResult(false); // no cache directory worth filling
                return;
            }
            if (!VortexArena.Common.HostThreads.Single && _ddsWriteSlots.Wait(0))
            {
                EnsureDdsWriterThread();
                System.Threading.Interlocked.Increment(ref _pendingDdsSaves);
                _ddsWriteQueue.Enqueue(new DdsWriteJob(dir, full, width, height, mips, fourCc, dxgi, rawPixels, deferredImage, blockBytes, null, onComplete));
                _ddsWriteSignal.Release();
            }
            else
            {
                // Bounded in-flight cap reached — write inline to keep memory bounded.
                byte[] raw = rawPixels ?? deferredImage!.GetData();
                bool ok = WriteDdsFile(dir, full, width, height, mips, fourCc, dxgi, raw, blockBytes);
                onComplete?.TrySetResult(ok);
            }
        }
        catch
        {
            onComplete?.TrySetResult(false);
            System.Threading.Interlocked.Increment(ref _ddsSaveFailed);
        }
    }

    private static void EnqueueDdsCopyJob(string dir, string full, string copyFromPath, bool alreadyCounted)
    {
        try
        {
            if (!VortexArena.Common.HostThreads.Single && _ddsWriteSlots.Wait(0))
            {
                EnsureDdsWriterThread();
                if (!alreadyCounted)
                    System.Threading.Interlocked.Increment(ref _pendingDdsSaves);
                _ddsWriteQueue.Enqueue(new DdsWriteJob(dir, full, 0, 0, 0, string.Empty, 0, null, null, 0, copyFromPath, null));
                _ddsWriteSignal.Release();
            }
            else
            {
                CopyDdsFile(dir, full, copyFromPath);
                if (alreadyCounted)
                    System.Threading.Interlocked.Decrement(ref _pendingDdsSaves);
            }
        }
        catch
        {
            if (alreadyCounted)
                System.Threading.Interlocked.Decrement(ref _pendingDdsSaves);
            System.Threading.Interlocked.Increment(ref _ddsSaveFailed);
        }
    }

    private static bool CopyDdsFile(string dir, string full, string copyFromPath)
    {
        try
        {
            if (!System.IO.File.Exists(copyFromPath))
                return false;
            System.IO.Directory.CreateDirectory(dir);
            string tmp = $"{full}.{System.Environment.CurrentManagedThreadId}.tmp";
            System.IO.File.Copy(copyFromPath, tmp, overwrite: true);
            System.IO.File.Move(tmp, full, overwrite: true);
            System.Threading.Interlocked.Increment(ref _ddsSaved);
            return true;
        }
        catch
        {
            System.Threading.Interlocked.Increment(ref _ddsSaveFailed);
            return false;
        }
    }

    private static bool WriteDdsFile(string dir, string full, int width, int height, int mips,
        string fourCc, uint dxgi, byte[] rawPixels, int blockBytes)
    {
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            Span<byte> header = stackalloc byte[DdsWriter.MaxHeaderBytes];
            int headerLen = DdsWriter.WriteHeader(header, width, height, mips, fourCc, dxgi, blockBytes);
            string tmp = $"{full}.{System.Environment.CurrentManagedThreadId}.tmp";
            using (var fs = new System.IO.FileStream(tmp, System.IO.FileMode.Create, System.IO.FileAccess.Write,
                       System.IO.FileShare.None, bufferSize: 65536))
            {
                fs.Write(header[..headerLen]);
                fs.Write(rawPixels, 0, rawPixels.Length);
            }
            System.IO.File.Move(tmp, full, overwrite: true);
            System.Threading.Interlocked.Increment(ref _ddsSaved);
            return true;
        }
        catch
        {
            System.Threading.Interlocked.Increment(ref _ddsSaveFailed);
            return false;
        }
    }

    private static bool MaybeCompressCore(string vpath, Image image, string? cacheRoot = null)
    {
        int mode = TextureCompression;
        if (mode <= 0 || image.IsCompressed() || image.IsEmpty() || !image.HasMipmaps())
            return false;
        // Which gl_texturecompression_* gate this texture answers to. Note the lightmap exclusion that used to
        // be hardcoded here is now the Q3BspLightmaps bucket, which DP and Xonotic both default to 0 — so the
        // behaviour is unchanged, but it is a setting rather than a rule. It stays safe even if a player turns
        // it on: EnsureMipmaps skips lm_ pages, and the !HasMipmaps() guard above already refuses those.
        if (!TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
            return false;

        // ALWAYS Generic, including for _norm — see TexCategory.Normal. CompressSource.Normal would be the
        // quality-correct hint (it weights the channels for a tangent-space normal instead of for perceptual
        // colour), but Godot implements it by declaring the image RG-only: image.cpp's
        // detect_used_channels(COMPRESS_SOURCE_NORMAL) returns USED_CHANNELS_RG unconditionally, which routes
        // to a two-channel BC5/RGTC_RG texture whose BLUE SAMPLES AS 0. Every shader here unpacks a normal as
        // `texture(normal_tex, uv).rgb * 2.0 - 1.0` and uses `.z` (LightmapShader, PlayerSkinShader ×2), so
        // that gives z = -1 and inverts the lighting — the exact failure DdsDecoder's remarks cite as the
        // reason BC5 is CPU-decoded to RGBA8 with Z reconstructed rather than passed through. Generic keeps a
        // real blue channel (DXT1 opaque / DXT5 with alpha / BC7), so a compressed _norm stays correct, just
        // lower quality than BC5 would be. Switching to CompressSource.Normal requires teaching those three
        // shaders to reconstruct Z first (the notes' option E).
        Image.CompressMode target = mode >= 2 ? Image.CompressMode.Bptc : Image.CompressMode.S3Tc;

        // (BC5 normals 2026-08-02) The Normal category now takes the industry path when the S3TC/RGTC
        // encoder exists: CompressFromChannels(UsedChannels.Rg) routes to two-channel BC5 (each channel
        // independently block-coded — far better normal gradients than any color codec), and the consuming
        // shaders reconstruct Z behind `norm_rg` (set from the IsRgTexture registry at bind time). The July
        // failure mode — BC5 with shaders that read .z directly — is exactly what that flag closes. Without
        // the encoder (unpatched template) normals fall through with everything else to BC7-Generic, which
        // keeps a real blue channel and needs no flag.
        bool normalMap = TextureCategories.Classify(vpath) == TexCategory.Normal
                         && target == Image.CompressMode.S3Tc && S3tcEncoderAvailable();

        // (2026-08-02) S3TC availability is a BUILD property, not a given: Godot's etcpak module registers the
        // BC/ETC ENCODERS under `#ifdef TOOLS_ENABLED` (modules/etcpak/register_types.cpp, verified at
        // 4.6.3-stable), so export templates ship decode-only and every S3Tc compress fails — the release runs
        // printed 250 "skipped" lines while the editor compressed the same set fine. cvtt (BPTC) registers
        // UNconditionally, so templates CAN encode BC7. Probe once and route S3Tc→Bptc when the S3TC encoder
        // is absent: on today's template that trades 4 bpp DXT1 for 8 bpp BC7 on opaque color (half the
        // saving, higher quality) and keeps the feature real instead of a silent no-op. The proper fix is the
        // engine patch restoring etcpak's encoders in templates (tools/engine-patches/), after which the probe
        // passes and this fallback goes quiet. Counters feed the session census (see CompressionStats).
        if (target == Image.CompressMode.S3Tc && !S3tcEncoderAvailable())
        {
            target = Image.CompressMode.Bptc;
            System.Threading.Interlocked.Increment(ref _compressFellBack);
        }
        // No encoder at all (vortex1 template: etcpak encoders are TOOLS_ENABLED-gated AND the cvtt module
        // is excluded from templates unless built with `cvtt_export_templates=yes` — both verified against
        // 4.6.3-stable). One loud line, then uploads stay uncompressed; the census still reports the counts.
        if (target == Image.CompressMode.Bptc && !BptcEncoderAvailable())
        {
            if (!_noEncoderWarned)
            {
                _noEncoderWarned = true;
                GD.PrintErr("[AssetSystem] gl_texturecompression is ON but this build has NO block-compression "
                    + "encoder (template built without etcpak encode + cvtt_export_templates) — textures upload "
                    + "uncompressed. See tools/engine-patches/README.md.");
            }
            System.Threading.Interlocked.Increment(ref _compressFailed);
            return false;
        }
        try
        {
            // TEMP DIAGNOSTIC (P6): name every texture we are about to encode, and say whether a cache file for
            // it already exists. A texture that re-encodes on EVERY launch despite a cached dds is a broken
            // round trip, not a cold cache — and the two look identical in the summary line.
            if (DdsDebug)
            {
                string stem = AssetPaths.StripImageExtension(AssetPaths.Normalize(vpath));
                string cached = System.IO.Path.Combine(UserPaths.GameDir,
                    Formats.Vfs.VirtualFileSystem.DdsCacheDir,
                    stem.Replace('/', System.IO.Path.DirectorySeparatorChar) + ".dds");
                bool onDisk = System.IO.File.Exists(cached);
                GD.Print($"[dds-debug] encoding '{vpath}' {image.GetWidth()}x{image.GetHeight()} "
                       + $"mips={image.GetMipmapCount()} fmt={image.GetFormat()} "
                       + $"cachefile={(onDisk ? $"PRESENT ({new System.IO.FileInfo(cached).Length}b)" : "absent")}");
            }

            // Scoped so the cost of this setting is attributable rather than folded into whatever frame the
            // texture happened to load on — the whole question of "is CPU compression too slow" is answerable
            // from a capture only if it has its own line.
            using var _ = VortexArena.Common.Diagnostics.Prof.Sample("tex.compress");

            // (G3) Declare the channel set instead of letting Godot infer it from the pixels.
            //
            // Image.Compress runs detect_used_channels(), which reports what the CONTENT happens to use — so a
            // greyscale glow or gloss map came back USED_CHANNELS_R and routed to RGTC_R/BC4, a ONE-CHANNEL
            // format. The shaders do not read these as one channel: glow_tex is sampled `.rgb` (PlayerSkinShader
            // 278/396) and BC4 gives (R,0,0), so a grey glow rendered RED; gloss_tex is sampled `.g` (:360) and
            // gives 0, so `rough = 1.0 - 0` made the surface fully matte, with `.a` (:273) pinning specular
            // power at max. Only mode 1 was affected — measured, dds1/ holds 3 BC4 + 39 BC5 files while dds2/ is
            // 293/293 BC7 — and it reached players through effects-low.cfg and effects-omg.cfg, which are the
            // two presets that set gl_texturecompression 1.
            //
            // This is also what DarkPlaces does, and the reason it never had this bug. Its whole compressed
            // vocabulary is RGB or RGBA (gl_textures.c:129-152: DXT1/DXT1A/DXT3/DXT5 plus sRGB variants, with
            // no RGTC/BC4/BC5 anywhere), and the choice is one line — gl_textures.c:283, `TEXF_ALPHA ? DXT5 :
            // DXT1`. Format follows the texture's declared ROLE and flags, never a scan of its pixels.
            //
            // Costs no VRAM: BC4 and DXT1 are both 8 bytes per 4x4 block. The narrower format bought nothing.
            // Normal maps keep the deliberate BC5 path (see above) — that one is read back through `norm_rg`.
            Error rc;
            if (normalMap)
            {
                rc = image.CompressFromChannels(target, Image.UsedChannels.Rg);
            }
            else
            {
                Image.Format fmt = image.GetFormat();
                Image.UsedChannels channels;
                if (fmt is Image.Format.Rgb8 or Image.Format.R8 or Image.Format.Rg8 or Image.Format.L8)
                    channels = Image.UsedChannels.Rgb;
                else if (_knownAlphaState.TryGetValue(image, out BoxedAlpha? alphaInfo))
                    channels = alphaInfo.HasAlpha ? Image.UsedChannels.Rgba : Image.UsedChannels.Rgb;
                else
                    channels = image.DetectAlpha() == Image.AlphaMode.None
                        ? Image.UsedChannels.Rgb
                        : Image.UsedChannels.Rgba;
                rc = image.CompressFromChannels(target, channels);
            }
            if (rc != Error.Ok)
            {
                System.Threading.Interlocked.Increment(ref _compressFailed);
                GD.Print($"[AssetSystem] texture compression skipped for '{vpath}' (unsupported source format).");
                return false;
            }
            else
            {
                System.Threading.Interlocked.Increment(ref _compressOk);
                // r_texture_dds_save: caller banks the result after releasing the compression gate.
                return DdsSave;
            }
        }
        catch (Exception ex)
        {
            System.Threading.Interlocked.Increment(ref _compressFailed);
            GD.Print($"[AssetSystem] texture compression failed for '{vpath}': {ex.Message}; uploading uncompressed.");
            return false;
        }
    }

    /// <summary>
    /// Bitmask of the enabled <see cref="TexCategory"/> buckets, mirrored out of the cvar store by
    /// <c>ClientSettings.ApplyTextureCompression</c> for the same reason <see cref="TextureCompression"/> is:
    /// the texture path runs on the streamer's worker threads, where reading the cvar store concurrently with
    /// a console write is not safe. One <c>int</c> rather than eleven <c>bool</c>s so a worker reads the whole
    /// set in one atomic load and can never observe a half-applied change.
    ///
    /// <para>Initialised to DP's defaults so the field is correct even before <c>ClientSettings</c> pushes it
    /// (a test or tool that builds an <see cref="AssetSystem"/> without the menu stack gets stock behaviour,
    /// not "everything off").</para>
    /// </summary>
    public static int TextureCompressionCategories { get; set; } = TextureCategories.DefaultMask;

    /// <summary>Drop any unconsumed predecoded images (map change — don't hold decoded pixels for a world
    /// that's gone).</summary>
    public void ClearPredecodedImages() => _predecodedImages.Clear();

    /// <summary>
    /// <c>gl_texturecompression</c>, mirrored here as a plain field so the texture path never does a cvar
    /// lookup (it runs on worker threads, where the cvar store is not safe to read concurrently with a console
    /// write). 0 = off, 1 = "Fast" (S3TC — DXT1/DXT5), 2 = "Good" (BPTC — BC7, same size, better quality but a
    /// much slower compress). Pushed by <c>ClientSettings</c> at boot and on change.
    ///
    /// <para>Defaults to 0. Compression is a QUALITY TRADE (it is lossy, on top of whatever the source already
    /// lost) and it costs real CPU per texture, so it stays opt-in rather than becoming a silent default —
    /// exactly what the menu's existing "Texture compression: None / Fast / Good" slider is for. That slider
    /// has been in the UI all along bound to this cvar name, but nothing read it until now.</para>
    /// </summary>
    public static int TextureCompression { get; set; }

    /// <summary>
    /// (F9 wiring) <c>gl_picmip</c>: drop this many mip levels from every CONTENT texture before upload -
    /// halve the resolution N times, DP's classic texture-memory knob. 0 (the default) touches nothing.
    /// Plain static for the same worker-thread reason as <see cref="TextureCompression"/>; pushed by
    /// <c>ClientSettings</c> and clamped there (the menu's "Lowest" writes the Xonotic joke value 1337, and
    /// its "Good"/"Best" write negatives that meant upscale offsets in Base - both clamp into [0,4]).
    /// Applies to textures DECODED AFTER the change, so in practice: next map load.
    /// </summary>
    public static int Picmip { get; set; }

    /// <summary>
    /// Decode and PREPARE the pixels for <paramref name="vpath"/> — everything that is pure CPU work.
    /// Deliberately separate from <see cref="UploadImage"/> so callers can do this OUTSIDE the upload gate:
    /// mipmap generation and especially <see cref="MaybeCompress"/> (BPTC is the "Good" setting because it
    /// is the slow one) used to run inside it, so one worker's compress blocked every other worker's upload
    /// and the gate stopped being what its own comment claims — "held around the upload itself, never around
    /// the decode".
    /// </summary>
    private Image? PrepareImage(string vpath, int generation)
        => PrepareImage(vpath, generation, out _, out _);

    private Image? PrepareImage(string vpath, int generation, out ContentDedupKey? contentKey, out Texture2D? shortCircuitTex)
    {
        contentKey = null;
        shortCircuitTex = null;
        // Consume the off-thread predecode when one is parked for this vpath (removed so memory is freed).
        if (_predecodedImages.TryRemove(vpath, out Parked parked))
        {
            contentKey = parked.ContentKey;
            byte companionFlags = parked.Prepared
                ? (_textureContentFlags.TryGetValue(vpath, out byte existingFlags) ? existingFlags : (byte)0)
                : InspectCompanionContent(vpath, parked.Image, generation);
            if (TryGetInertCompanionSingleton(vpath, companionFlags, out Texture2D inertParked))
            {
                parked.Image.Dispose();
                shortCircuitTex = inertParked;
                return null;
            }
            // Already fully prepped on the worker — running the prep again would halve a picmipped image a
            // second time (MaybePicmip is not idempotent), so this early-out is load-bearing, not an optimisation.
            if (parked.Prepared)
                return parked.Image;
            PrepareOrDefer(vpath, parked.Image, generation, alreadyInspected: true, contentKey: contentKey);
            return parked.Image;
        }
        Image? image = LoadImageFromVpath(vpath, allowPremip: true, out contentKey, out Texture2D? dedupTex);
        if (dedupTex is not null)
        {
            SaveDedupAliasDdsCache(vpath, contentKey);
            shortCircuitTex = dedupTex;
            return null;
        }
        if (image == null)
            return null;
        byte flags = InspectCompanionContent(vpath, image, generation);
        if (TryGetInertCompanionSingleton(vpath, flags, out Texture2D inert))
        {
            image.Dispose();
            shortCircuitTex = inert;
            return null;
        }
        PrepareOrDefer(vpath, image, generation, alreadyInspected: true, contentKey: contentKey);
        return image;
    }

    /// <summary>
    /// Off by default (null), and then nothing here changes. An owner that sets it is asking for this: a
    /// texture whose block compression would be slow where it is being loaded - the BC7 encoder on any
    /// thread, any encoder on the frame thread - is uploaded uncompressed (shrunk and mipped as usual), and
    /// its path is handed to the callback instead, from whatever thread loaded it. The owner compresses it
    /// later with <see cref="CompressToCache"/>. Legacy compatibility mode sets it: there a first visit to a
    /// server otherwise holds frames for seconds while BC7 runs (measured: 3 to 17 s per frame).
    /// </summary>
    public Action<string>? DeferCompression { get; set; }

    private void PrepareOrDefer(string vpath, Image image, int generation, bool alreadyInspected = false, ContentDedupKey? contentKey = null)
    {
        if (!alreadyInspected)
            InspectCompanionContent(vpath, image, generation);
        if (DeferCompression is { } defer && TextureCompression > 0 && !image.IsCompressed() && !image.IsEmpty()
            && (VortexArena.Common.Diagnostics.Prof.IsMainThread || UsesBptcEncoder()))
        {
            MaybePicmip(vpath, image);
            EnsureMipmaps(vpath, image);
            if (!image.IsCompressed() && !image.IsEmpty() && image.HasMipmaps()
                && TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
                defer(vpath);
            return;
        }
        PrepareDecoded(vpath, image, DdsCacheRoot, contentKey: contentKey);
    }

    /// <summary>
    /// Decode <paramref name="vpath"/> again, block-compress it and bank the result in the texture cache
    /// (r_texture_dds_save), uploading nothing: the other half of <see cref="DeferCompression"/>. Safe off
    /// the frame thread. True if a compressed image was produced.
    /// </summary>
    public bool CompressToCache(string vpath)
    {
        Image? image = LoadImageFromVpath(vpath, allowPremip: true);
        if (image is null)
            return false;
        try
        {
            PrepareDecoded(vpath, image, DdsCacheRoot);
            return image.IsCompressed();
        }
        finally { image.Dispose(); }
    }

    // ---- compressing a texture that is already on screen (legacy compatibility mode, LegacyTextureBank) ----

    /// <summary>True when the engine would use its slow encoder (BC7) for a texture loaded now.</summary>
    public static bool SlowEncoder => TextureCompression > 0 && UsesBptcEncoder();

    /// <summary>
    /// <paramref name="vpath"/> as it was uploaded when its compression was deferred: decoded, shrunk by
    /// gl_picmip, with its mip chain, uncompressed. Null if it cannot be decoded or would not be compressed.
    /// Safe off the frame thread.
    /// </summary>
    public Image? DecodeForCompression(string vpath)
    {
        Image? image = LoadImageFromVpath(vpath, allowPremip: true);
        if (image is null)
            return null;
        MaybePicmip(vpath, image);
        EnsureMipmaps(vpath, image);
        if (image.IsCompressed() || image.IsEmpty() || !image.HasMipmaps()
            || !TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath)))
        {
            image.Dispose();
            return null;
        }
        return image;
    }

    /// <summary>
    /// <see cref="CompressToCache"/> that hands the compressed image back instead of dropping it (null if the
    /// engine's encoder produced none). Safe off the frame thread.
    /// </summary>
    public Image? CompressForCache(string vpath)
    {
        Image? image = LoadImageFromVpath(vpath, allowPremip: true);
        if (image is null)
            return null;
        PrepareDecoded(vpath, image, DdsCacheRoot);
        if (image.IsCompressed())
            return image;
        image.Dispose();
        return null;
    }

    /// <summary>Banks an image that was block-compressed outside the engine's encoder in this system's texture
    /// cache (r_texture_dds_save), as <see cref="CompressToCache"/> banks its own. Safe off the frame thread.</summary>
    public void BankCompressed(string vpath, Image compressed)
    {
        if (DdsSave)
            SaveDdsCache(vpath, compressed, DdsCacheRoot);
    }

    /// <summary>
    /// Replaces the pixels of the texture this system holds for <paramref name="vpath"/> with those of
    /// <paramref name="replacement"/> - a renderer texture of the same picture, block-compressed, made with
    /// RenderingServer.Texture2DCreate on whatever thread encoded it (handing the image to the renderer is
    /// the slow part: 2 to 9 ms for a large texture, which is why it is not done here). Every material that
    /// shows the texture goes on showing it, from a quarter of the memory. Frame thread; one queued command.
    /// The replacement is consumed. False, with the replacement untouched, if the texture is not held, is
    /// another size, or is of a kind whose users would have to be told (a two-channel normal map: see
    /// IsRgTexture).
    /// </summary>
    public bool ReplaceTexture(string vpath, Rid replacement, Image.Format format, bool mipmaps, int width, int height)
    {
        Texture2D? held;
        lock (_textureCacheGate)
            _textureCache.TryGetValue(vpath, out held);
        if (held is not ImageTexture texture || !GodotObject.IsInstanceValid(texture))
            return false;
        if (format == Image.Format.RgtcRg || width != texture.GetWidth() || height != texture.GetHeight())
            return false;
        RenderingServer.TextureReplace(texture.GetRid(), replacement);
        lock (_texMetaGate)
            _texMeta[texture.GetInstanceId()] = new TexMeta(format, mipmaps);
        return true;
    }

    /// <summary>
    /// The CPU half of a texture load, in the order the three steps require: shrink, then build the mip chain
    /// from the shrunk image, then block-compress the whole chain. Runs on the frame thread from
    /// <see cref="PrepareImage"/>, or on a streamer worker from <see cref="PredecodeTexture"/> when
    /// <see cref="CompressOffThread"/> is set. <b>Not idempotent</b> — see <see cref="Parked"/>.
    /// </summary>
    private bool PrepareDecoded(string vpath, Image image, string? cacheRoot = null, bool deferDdsSave = false, ContentDedupKey? contentKey = null)
    {
        MaybePicmip(vpath, image);     // gl_picmip: halve the resolution N times before mips/compression
        EnsureMipmaps(vpath, image);   // mip chain must exist before block compression
        return MaybeCompress(vpath, image, cacheRoot, deferDdsSave, contentKey);   // gl_texturecompression: shrink RGBA8 to BC before it reaches VRAM
    }

    /// <summary>
    /// Where THIS asset system banks the textures it block-compresses (r_texture_dds_save), as
    /// <c>&lt;root&gt;/&lt;DdsCacheDir&gt;/&lt;stem&gt;.dds</c>. Null - the default, and what the native game uses - is the
    /// player's own game directory, which the native file system mounts and so reads back on the next launch.
    ///
    /// <para>An asset system over OTHER game data needs its own root, for two reasons. Its file system does
    /// not mount the player's game directory, so what it wrote there was never read back: every launch
    /// re-encoded every texture and wrote it again (measured in legacy compatibility mode: 545 files and
    /// 605 MB rewritten per level load, 39 CPU-seconds of encoding). And the cache is keyed by a texture's
    /// name alone, so a different game's <c>textures/foo</c> written into the player's directory is what the
    /// native game would then load for its own <c>textures/foo</c>. The owner must also mount the root on its
    /// file system, or nothing written here is found again.</para>
    /// </summary>
    public string? DdsCacheRoot { get; set; }

    // (BC5 normals 2026-08-02; widened to format+mips 2026-08-03) What each uploaded texture actually became
    // on the GPU, keyed by instance id. Filled at upload — the one place every cached texture passes through —
    // and id-keyed so it never keeps a freed texture alive.
    //
    // Two readers, and the point of the registry is that neither has to ask the RenderingServer:
    //   * bind sites: an RGTC_RG (BC5) normal map samples blue as 0, so the material must set `norm_rg` and
    //     let the shader reconstruct Z (IsRgTexture).
    //   * the VRAM census: bits-per-pixel and the ×4/3 mip factor (EstimateTextureBytes).
    // The census used to read those back with Texture2D.GetImage(), which is a synchronous round trip to the
    // render thread — see EstimateTextureBytes for what that costs under the threaded renderer. Both facts are
    // free here: they are properties of the Image we are holding anyway.
    private readonly record struct TexMeta(Image.Format Format, bool Mipmaps, sbyte AlphaState = 0, bool HasAvgColor = false, Color AvgColor = default);
    private static readonly Dictionary<ulong, TexMeta> _texMeta = new();
    private static readonly object _texMetaGate = new();

    /// <summary>Return cached average RGB color computed in CPU RAM before upload (avoids GPU→CPU
    /// <c>Texture2D.GetImage()</c> round-trips in editor light bakes and surface lights).</summary>
    internal static bool TryGetAverageColor(Texture2D? t, out Color avgColor)
    {
        avgColor = default;
        if (t is null || !GodotObject.IsInstanceValid(t))
            return false;
        lock (_texMetaGate)
        {
            if (_texMeta.TryGetValue(t.GetInstanceId(), out TexMeta m) && m.HasAvgColor)
            {
                avgColor = m.AvgColor;
                return true;
            }
        }
        return false;
    }

    private sealed class BoxedColor
    {
        public readonly Color Value;
        public BoxedColor(Color value) => Value = value;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, BoxedColor> _knownAvgColor = new();

    internal static void RecordKnownAverageColor(Image? image, Color color)
    {
        if (image is null)
            return;
        _knownAvgColor.AddOrUpdate(image, new BoxedColor(color));
    }

    /// <summary>Compute the exact mip-0 average RGB of a DXT1/DXT3/DXT5 image directly from its BC1 color
    /// blocks without decompression, heap allocation, GPU readbacks, or relying on lower/authored mipmaps.</summary>
    internal static bool TryDecodeBc1Mip0Average(
        byte[] data, int offset, int byteLength, int width, int height, Image.Format fmt, out Color avgColor)
    {
        avgColor = default;
        if (width <= 0 || height <= 0 || offset < 0)
            return false;
        if (fmt is not (Image.Format.Dxt1 or Image.Format.Dxt3 or Image.Format.Dxt5))
            return false;
        int blockStride = fmt == Image.Format.Dxt1 ? 8 : 16;
        int colorOffset = fmt == Image.Format.Dxt1 ? 0 : 8;
        long bw = (width + 3L) >> 2;
        long bh = (height + 3L) >> 2;
        long mip0Bytes = bw * bh * blockStride;
        if (byteLength > data.Length || offset + mip0Bytes > byteLength)
            return false;

        double sumR = 0.0, sumG = 0.0, sumB = 0.0;
        const double inv31 = 1.0 / 31.0;
        const double inv63 = 1.0 / 63.0;
        const double third = 1.0 / 3.0;

        int pos = offset;
        for (int by = 0; by < bh; by++)
        {
            int validH = Math.Min(4, height - (by << 2));
            for (int bx = 0; bx < bw; bx++)
            {
                int validW = Math.Min(4, width - (bx << 2));
                int off = pos + colorOffset;
                pos += blockStride;

                ushort c0 = (ushort)(data[off] | (data[off + 1] << 8));
                ushort c1 = (ushort)(data[off + 2] | (data[off + 3] << 8));
                uint idx = (uint)(data[off + 4] | (data[off + 5] << 8) | (data[off + 6] << 16) | (data[off + 7] << 24));

                double r0 = ((c0 >> 11) & 31) * inv31;
                double g0 = ((c0 >> 5) & 63) * inv63;
                double b0 = (c0 & 31) * inv31;
                double r1 = ((c1 >> 11) & 31) * inv31;
                double g1 = ((c1 >> 5) & 63) * inv63;
                double b1 = (c1 & 31) * inv31;

                bool fourColor = fmt != Image.Format.Dxt1 || c0 > c1;
                double r2, g2, b2, r3, g3, b3;
                if (fourColor)
                {
                    r2 = (2.0 * r0 + r1) * third; g2 = (2.0 * g0 + g1) * third; b2 = (2.0 * b0 + b1) * third;
                    r3 = (r0 + 2.0 * r1) * third; g3 = (g0 + 2.0 * g1) * third; b3 = (b0 + 2.0 * b1) * third;
                }
                else
                {
                    r2 = (r0 + r1) * 0.5; g2 = (g0 + g1) * 0.5; b2 = (b0 + b1) * 0.5;
                    r3 = 0.0; g3 = 0.0; b3 = 0.0;
                }

                int n0 = 0, n1 = 0, n2 = 0, n3 = 0;
                if (validW == 4 && validH == 4)
                {
                    for (int k = 0; k < 16; k++)
                    {
                        switch (idx & 3u)
                        {
                            case 0: n0++; break;
                            case 1: n1++; break;
                            case 2: n2++; break;
                            default: n3++; break;
                        }
                        idx >>= 2;
                    }
                }
                else
                {
                    for (int py = 0; py < validH; py++)
                    {
                        for (int px = 0; px < validW; px++)
                        {
                            switch ((idx >> ((py * 4 + px) * 2)) & 3u)
                            {
                                case 0: n0++; break;
                                case 1: n1++; break;
                                case 2: n2++; break;
                                default: n3++; break;
                            }
                        }
                    }
                }

                sumR += n0 * r0 + n1 * r1 + n2 * r2 + n3 * r3;
                sumG += n0 * g0 + n1 * g1 + n2 * g2 + n3 * g3;
                sumB += n0 * b0 + n1 * b1 + n2 * b2 + n3 * b3;
            }
        }

        double invPixels = 1.0 / ((double)width * height);
        avgColor = new Color((float)(sumR * invPixels), (float)(sumG * invPixels), (float)(sumB * invPixels));
        return true;
    }

    private static bool TrySampleAverageColorCpu(Image image, out Color avgColor)
    {
        if (_knownAvgColor.TryGetValue(image, out BoxedColor? known))
        {
            avgColor = known.Value;
            return true;
        }
        avgColor = default;
        int w = image.GetWidth(), h = image.GetHeight();
        if (w <= 0 || h <= 0)
            return false;
        Image.Format fmt = image.GetFormat();
        if (image.IsCompressed())
        {
            if (fmt is Image.Format.Dxt1 or Image.Format.Dxt3 or Image.Format.Dxt5)
            {
                byte[] raw = image.GetData();
                return TryDecodeBc1Mip0Average(raw, 0, raw.Length, w, h, fmt, out avgColor);
            }
            return false;
        }
        // Exact full-image mip-0 average in pure C# for standard 8-bit uncompressed formats (zero high-contrast
        // aliasing and zero per-pixel Godot C++ interop overhead).
        long pixelCount = (long)w * h;
        if (fmt is Image.Format.Rgba8 or Image.Format.Rgb8 or Image.Format.L8 or Image.Format.La8 or Image.Format.R8 or Image.Format.Rg8)
        {
            byte[] raw = image.GetData();
            int bpp = fmt switch
            {
                Image.Format.Rgba8 => 4,
                Image.Format.Rgb8 => 3,
                Image.Format.La8 or Image.Format.Rg8 => 2,
                _ => 1,
            };
            long mip0Bytes = pixelCount * bpp;
            if (mip0Bytes <= raw.Length)
            {
                long sr = 0, sg = 0, sb = 0;
                if (fmt is Image.Format.Rgba8 or Image.Format.Rgb8)
                {
                    for (int i = 0; i < mip0Bytes; i += bpp)
                    {
                        sr += raw[i];
                        sg += raw[i + 1];
                        sb += raw[i + 2];
                    }
                }
                else if (fmt is Image.Format.L8 or Image.Format.La8)
                {
                    for (int i = 0; i < mip0Bytes; i += bpp)
                        sr += raw[i];
                    sg = sr;
                    sb = sr;
                }
                else if (fmt == Image.Format.Rg8)
                {
                    for (int i = 0; i < mip0Bytes; i += 2)
                    {
                        sr += raw[i];
                        sg += raw[i + 1];
                    }
                }
                else // R8
                {
                    for (int i = 0; i < mip0Bytes; i++)
                        sr += raw[i];
                }
                double inv = 1.0 / (255.0 * pixelCount);
                avgColor = new Color((float)(sr * inv), (float)(sg * inv), (float)(sb * inv));
                return true;
            }
        }
        // Fallback for non-8-bit uncompressed formats (e.g. float/half): match VmapMapBuilder's bilinear 4×4 average.
        if (image.Duplicate() is Image copy)
        {
            using (copy)
            {
                copy.Resize(4, 4, Image.Interpolation.Bilinear);
                float r = 0f, g = 0f, b = 0f;
                for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    Color c = copy.GetPixel(x, y);
                    r += c.R; g += c.G; b += c.B;
                }
                avgColor = new Color(r * (1f / 16f), g * (1f / 16f), b * (1f / 16f));
                return true;
            }
        }
        return false;
    }

    /// <summary>True when <paramref name="t"/> uploaded as two-channel RGTC_RG (BC5) — the consuming
    /// material must set its <c>norm_rg</c> uniform so the shader reconstructs Z.</summary>
    public static bool IsRgTexture(Texture2D? t)
    {
        if (t is null || !GodotObject.IsInstanceValid(t))
            return false;
        lock (_texMetaGate)
            return _texMeta.TryGetValue(t.GetInstanceId(), out TexMeta m) && m.Format == Image.Format.RgtcRg;
    }

    /// <summary>Return cached alpha-presence metadata recorded at upload without stalling on
    /// <c>Texture2D.GetImage()</c> GPU readbacks.</summary>
    internal static bool TryGetHasAlpha(Texture2D? t, out bool hasAlpha)
    {
        hasAlpha = false;
        if (t is null || !GodotObject.IsInstanceValid(t))
            return false;
        lock (_texMetaGate)
        {
            if (_texMeta.TryGetValue(t.GetInstanceId(), out TexMeta m) && m.AlphaState != 0)
            {
                hasAlpha = m.AlphaState == 2;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether some texel of <paramref name="t"/> may be less than fully solid. Uses what was recorded at
    /// upload; otherwise reads the picture back. A picture that arrived block-compressed (the dds cache) cannot
    /// be scanned - Godot's <c>DetectAlpha</c> answers "none" for BC7 - so every block format that can carry
    /// alpha counts as having it: blending a solid picture looks the same as drawing it solid, while drawing a
    /// transparent one solid shows its whole square.
    /// </summary>
    internal static bool MayHaveAlpha(Texture2D t)
    {
        if (TryGetHasAlpha(t, out bool known)) return known;
        return t.GetImage() is { } image && (image.IsCompressed()
            ? image.GetFormat() is not (Image.Format.Dxt1 or Image.Format.RgtcR or Image.Format.RgtcRg
                or Image.Format.BptcRgbf or Image.Format.BptcRgbfu or Image.Format.Etc or Image.Format.Etc2Rgb8)
            : image.DetectAlpha() != Image.AlphaMode.None);
    }

    /// <summary>The GPU half, and the only part that belongs inside the upload gate.</summary>
    /// <summary>
    /// Apply <see cref="Picmip"/>: shrink the decoded image by half per level. Skipped for UI/font pages and
    /// BSP lightmaps (DP's picmip never touches either - a blurred HUD is pure loss and lightmaps are already
    /// tiny), for images that arrived pre-compressed (a BC-block image cannot be resized in place), and once
    /// a dimension would fall under 16 px (past that the texture is noise).
    /// </summary>
    private static void MaybePicmip(string vpath, Image image)
    {
        int levels = Picmip;
        if (levels <= 0 || image.IsCompressed())
            return;
        TexCategory cat = TextureCategories.Classify(vpath);
        if (cat is TexCategory.TwoD or TexCategory.Q3BspLightmaps)
            return;
        int w = image.GetWidth(), h = image.GetHeight();
        while (levels-- > 0 && w >= 32 && h >= 32)
        {
            w >>= 1;
            h >>= 1;
        }
        if (w != image.GetWidth())
            image.Resize(w, h, Image.Interpolation.Bilinear);
    }

    private static Texture2D? UploadImage(string vpath, Image image)
    {
        try
        {
            var tex = ImageTexture.CreateFromImage(image);
            // Record what went up while we still have the Image in hand. Asking the texture later means
            // asking the render thread; see _texMeta.
            Image.Format fmt = image.GetFormat();
            sbyte alphaState = 0;
            if (fmt is Image.Format.Dxt1 or Image.Format.Rgb8 or Image.Format.R8 or Image.Format.Rg8
                or Image.Format.L8 or Image.Format.RgtcR or Image.Format.RgtcRg)
                alphaState = 1;
            else if (_knownAlphaState.TryGetValue(image, out BoxedAlpha? knownAlpha))
                alphaState = knownAlpha.HasAlpha ? (sbyte)2 : (sbyte)1;
            bool hasAvg = TrySampleAverageColorCpu(image, out Color avgColor);
            var meta = new TexMeta(fmt, image.HasMipmaps(), alphaState, hasAvg, avgColor);
            lock (_texMetaGate)
                _texMeta[tex.GetInstanceId()] = meta;
            return tex;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] could not create texture from '{vpath}': {ex.Message}");
            return null;
        }
    }

    private Texture2D? LoadTextureFromVpath(string vpath)
    {
        Image? image = PrepareImage(vpath, _assetGeneration);
        return image is null ? null : UploadImage(vpath, image);
    }

    // (perf 2026-07-03) Grow-only per-thread FILE buffer for the tga/dds read path: `_vfs.ReadBytes`'s fresh
    // `new byte[]` per texture (4-16 MB for an uncompressed TGA / mip-chained DDS, ~11 textures per player
    // model) was the dominant LOH churn behind the 130-430 MB single-frame allocation storms → gen2
    // collections at load/join. One retained buffer per decoding thread (streamer workers + main), bounded by
    // the largest texture file. PNG/JPG keep the exact-array path (Godot's LoadXxxFromBuffer marshals the
    // WHOLE array, and those files are small/rare in Xonotic data).
    [ThreadStatic] private static byte[]? _fileScratch;

    /// <summary>
    /// Decode one resolved vpath. Link following is NOT done here: <see cref="VirtualFileSystem"/> resolves
    /// a link to its target at mount time and <c>ResolveImage</c> hands back the final vpath, so by the time
    /// a name reaches this method it already names the entry that holds the bytes.
    ///
    /// <para>It used to be done here, by reading every image in full before decoding it just to discover it
    /// was not a 20-byte stub — a second read and a full-size unpooled allocation per texture, in front of
    /// the pooled path built to avoid exactly that. Doing it once from the zip's central directory is both
    /// cheaper and, because the mount validates the target against its OWN index, incapable of the
    /// cross-pack redirect the per-load version allowed.</para>
    /// </summary>
    private sealed class BoxedAlpha
    {
        public readonly bool HasAlpha;
        public BoxedAlpha(bool hasAlpha) => HasAlpha = hasAlpha;
    }
    private static readonly BoxedAlpha KnownOpaqueAlpha = new(false);
    private static readonly BoxedAlpha KnownNonOpaqueAlpha = new(true);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, BoxedAlpha> _knownAlphaState = new();

    private Image? LoadImageFromVpath(string vpath, bool allowPremip = false)
        => LoadImageFromVpath(vpath, allowPremip, out _, out _, enableDedup: false);

    private Image? LoadImageFromVpath(
        string vpath,
        bool allowPremip,
        out ContentDedupKey? contentKey,
        out Texture2D? dedupHit,
        bool enableDedup = true)
    {
        contentKey = null;
        dedupHit = null;
        string ext = AssetPaths.GetExtension(vpath);
        int category = (int)TextureCategories.Classify(vpath);
        int compMode = TextureCompression;
        int picmip = Picmip;

        if (ext == "dds" && _vfs.TryResolveDiskPath(vpath) is { } ddsDiskPath)
        {
            Texture2D? resolvedDedup = null;
            Image? fastDds = DdsDecoder.TryDecodePassThroughFile(
                ddsDiskPath,
                category,
                compMode,
                picmip,
                out ContentDedupKey? ddsKey,
                out bool hit,
                enableDedup ? key => TryFindContentDedup(key, out resolvedDedup) : null);
            if (hit && resolvedDedup is not null)
            {
                contentKey = ddsKey;
                dedupHit = resolvedDedup;
                return null;
            }
            if (fastDds is not null)
            {
                contentKey = ddsKey;
                return fastDds;
            }
        }
        if (ext is "tga" or "dds" or "png")
        {
            int length;
            try
            {
                length = _vfs.ReadBytesInto(vpath, ref _fileScratch);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[AssetSystem] read failed for texture '{vpath}': {ex.Message}");
                return null;
            }
            byte[] buf = _fileScratch!;
            LightmapRepair? repair = ext == "dds" ? null : FindLightmapRepair(vpath, buf.AsSpan(0, length));
            if (enableDedup && repair is null && length > 0)
            {
                ContentDedupKey key = ContentDedupKey.Compute(buf.AsSpan(0, length), category, compMode, picmip);
                contentKey = key;
                if (TryFindContentDedup(key, out Texture2D existing))
                {
                    dedupHit = existing;
                    return null;
                }
            }
            Image? decoded = ext switch
            {
                "tga" => DecodeTga(buf, length, vpath),
                "dds" => DecodeDds(buf, length, vpath),
                _ => DecodePngFast(buf, length, vpath, allowPremip),
            };
            return repair is null || decoded is null ? decoded : ApplyLightmapRepair(decoded, repair, vpath);
        }

        // Fast zero-copy path for loose JPEGs (.pk3dir / user gamedir): let Godot's native libjpeg-turbo
        // read straight from disk without C# byte[] allocation or marshaling.
        if (ext is "jpg" or "jpeg" && _vfs.TryResolveDiskPath(vpath) is { } diskPath)
            return WithAlphaCompanion(LoadViaGodotDisk(diskPath, vpath), vpath, ext);

        byte[] bytes;
        try
        {
            bytes = _vfs.ReadBytes(vpath);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] read failed for texture '{vpath}': {ex.Message}");
            return null;
        }

        if (enableDedup && bytes.Length > 0 && ext is "jpg" or "jpeg")
        {
            string companion = vpath[..^(ext.Length + 1)] + "_alpha." + ext;
            if (!_vfs.Exists(companion))
            {
                ContentDedupKey key = ContentDedupKey.Compute(bytes, category, compMode, picmip);
                contentKey = key;
                if (TryFindContentDedup(key, out Texture2D existing))
                {
                    dedupHit = existing;
                    return null;
                }
            }
        }

        return ext switch
        {
            "jpg" or "jpeg" => WithAlphaCompanion(LoadViaGodot(bytes, isPng: false, vpath), vpath, ext),
            _ => DecodeUnknown(bytes, vpath), // pcx/wal/etc.: unsupported
        };
    }

    /// <summary>
    /// The correction for a map's external lightmap page, when there is one for exactly this file (see
    /// <see cref="LightmapRepair"/>). Anything that is not a <c>maps/*/lm_*</c> page costs one string test.
    /// </summary>
    private LightmapRepair? FindLightmapRepair(string vpath, ReadOnlySpan<byte> file)
    {
        if (LightmapRepair.PathFor(vpath) is not { } path || !_vfs.Exists(path))
            return null;
        try
        {
            LightmapRepair repair = LightmapRepair.Parse(_vfs.ReadBytes(path));
            return repair.Matches(file) ? repair : null;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] lightmap repair '{path}' not used: {ex.Message}");
            return null;
        }
    }

    private static Image ApplyLightmapRepair(Image page, LightmapRepair repair, string vpath)
    {
        int channels = page.GetFormat() switch { Image.Format.Rgb8 => 3, Image.Format.Rgba8 => 4, _ => 0 };
        byte[] pixels = channels == 0 || page.HasMipmaps() ? Array.Empty<byte>() : page.GetData();
        if (!repair.Apply(pixels, page.GetWidth(), page.GetHeight(), channels))
        {
            GD.PrintErr($"[AssetSystem] lightmap repair for '{vpath}' does not fit the page; the page is used as it is.");
            return page;
        }
        page.SetData(page.GetWidth(), page.GetHeight(), false, page.GetFormat(), pixels);
        return page;
    }

    private Image? DecodePngFast(byte[] buf, int length, string vpath, bool allowPremip)
    {
        // Primary: raw-deflate + 4-row AVX2 wavefront Paeth decoder + AVX2 in-place mipmap generation into
        // exact-length pooled buffer (bypasses Godot's libpng, scalar Image::generate_mipmaps, and DetectAlpha).
        bool wantMips = false;
        if (allowPremip && Picmip <= 0)
        {
            int slash = vpath.LastIndexOf('/');
            string file = slash >= 0 ? vpath[(slash + 1)..] : vpath;
            wantMips = !file.StartsWith("lm_", StringComparison.OrdinalIgnoreCase);
        }

        // When S3TC etcpak compression will run on this texture, pre-expand RGB8/L8 to RGBA8 in-place via
        // AVX2 so FastMipmapGen uses its 2x faster RGBA8 SIMD path AND Godot's etcpak skips its scalar C++
        // Image::convert(FORMAT_RGBA8) copy across all mip levels (still encoded as opaque DXT1/BC5 via
        // _knownAlphaState = KnownOpaqueAlpha).
        bool expandForS3tc = wantMips && TextureCompression == 1
            && TextureCategories.Enabled(TextureCompressionCategories, TextureCategories.Classify(vpath))
            && S3tcEncoderAvailable();

        if (VortexArena.Formats.Images.FastPngDecoder.TryDecodeWithMipmaps(
                buf, length, wantMips, static n => RgbaDecodeBuffer.Rent(n, clear: false),
                out int w, out int h, out int ch, out bool hasMips, out int alphaState, out byte[]? pixels,
                expandOpaqueToRgba8: expandForS3tc)
            && pixels is not null)
        {
            try
            {
                Image.Format fmt = ch switch
                {
                    1 => Image.Format.L8,
                    2 => Image.Format.La8,
                    3 => Image.Format.Rgb8,
                    _ => Image.Format.Rgba8,
                };
                Image img = Image.CreateFromData(w, h, hasMips, fmt, pixels);
                if (alphaState == 1)
                    _knownAlphaState.AddOrUpdate(img, KnownOpaqueAlpha);
                else if (alphaState == 2)
                    _knownAlphaState.AddOrUpdate(img, KnownNonOpaqueAlpha);
                return img;
            }
            finally
            {
                RgbaDecodeBuffer.Return(pixels);
            }
        }

        // Fallback for exotic PNGs (16-bit, palette, tRNS, interlaced): Godot's libpng.
        if (_vfs.TryResolveDiskPath(vpath) is { } diskPath)
            return LoadViaGodotDisk(diskPath, vpath);
        var exact = new byte[length];
        Array.Copy(buf, exact, length);
        return LoadViaGodot(exact, isPng: true, vpath);
    }

    private static Image? LoadViaGodotDisk(string diskPath, string vpath)
    {
        var img = new Image();
        Error err = img.Load(diskPath);
        if (err == Error.Ok)
            return img;
        GD.PrintErr($"[AssetSystem] failed to decode image '{vpath}' from '{diskPath}' ({err}).");
        return null;
    }

    /// <summary>
    /// image.c loadimagepixelsbgra: "jpeg can't do alpha, so let's simulate it by loading another jpeg".
    /// A JPEG "name.jpg" takes its alpha from the blue channel of "name_alpha.jpg" when that exists in the
    /// same format and has the same size. Xonotic's HUD skins ship every panel background this way
    /// (gfx/hud/default/border_default.jpg + border_default_alpha.jpg): without it the translucent
    /// panel frames drew as solid dark boxes.
    /// </summary>
    private Image? WithAlphaCompanion(Image? image, string vpath, string ext)
    {
        if (image is null) return null;
        string companion = vpath[..^(ext.Length + 1)] + "_alpha." + ext;
        if (!_vfs.Exists(companion)) return image;
        // Persisted base JPEGs must never incorporate a downloaded alpha mask.
        if (_vfs.BaseExists(vpath) && !_vfs.BaseExists(companion)) return image;
        Image? mask;
        try
        {
            mask = LoadViaGodot(_vfs.ReadBytes(companion), isPng: false, companion);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetSystem] read failed for alpha companion '{companion}': {ex.Message}");
            return image;
        }
        if (mask is null) return image;
        using (mask)
        {
            if (mask.GetWidth() != image.GetWidth() || mask.GetHeight() != image.GetHeight()) return image;
            CopyAlphaFromBlue(image, mask);
        }
        return image;
    }

    /// <summary>Image_CopyAlphaFromBlueBGRA: the mask's blue channel becomes the image's alpha.</summary>
    private static void CopyAlphaFromBlue(Image image, Image mask)
    {
        if (image.GetFormat() != Image.Format.Rgba8) image.Convert(Image.Format.Rgba8);
        if (mask.GetFormat() != Image.Format.Rgba8) mask.Convert(Image.Format.Rgba8);
        byte[] pixels = image.GetData(), alpha = mask.GetData();
        for (int i = 0; i + 3 < pixels.Length && i + 3 < alpha.Length; i += 4) pixels[i + 3] = alpha[i + 2];
        image.SetData(image.GetWidth(), image.GetHeight(), false, Image.Format.Rgba8, pixels);
    }

    private static Image? DecodeTga(byte[] bytes, int length, string vpath)
    {
        // Primary: our own decoder (handles the full Xonotic TGA spread, RLE included).
        Image? img = length > 4 && bytes[0] == 'R' && bytes[1] == 'I' ? null : TgaDecoder.Decode(bytes, length);
        if (img != null)
            return img;

        // Fallback: let Godot try, in case of an exotic header our decoder rejected. Godot's buffer loader
        // marshals the whole array, so the (rare) fallback needs an exact-length copy of the pooled buffer.
        var exact = new byte[length];
        Array.Copy(bytes, exact, length);
        if (length > 12 && exact[0] == 'R' && exact[1] == 'I' && exact[2] == 'F' && exact[3] == 'F')
            return LoadViaGodot(exact, isPng: false, vpath); // WebP under the picture's own name
        var godot = new Image();
        if (godot.LoadTgaFromBuffer(exact) == Error.Ok)
            return godot;

        GD.PrintErr($"[AssetSystem] failed to decode TGA '{vpath}'.");
        return null;
    }

    private static Image? LoadViaGodot(byte[] bytes, bool isPng, string vpath)
    {
        var img = new Image();
        Error err = bytes.Length > 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            ? img.LoadWebpFromBuffer(bytes) // the browser's pack stores WebP under the picture's own name
            : isPng ? img.LoadPngFromBuffer(bytes) : img.LoadJpgFromBuffer(bytes);
        if (err == Error.Ok)
            return img;
        GD.PrintErr($"[AssetSystem] failed to decode image '{vpath}' ({err}).");
        return null;
    }

    private static Image? DecodeDds(byte[] bytes, int length, string vpath)
    {
        // Xonotic ships GPU-precompressed S3TC textures under a parallel dds/ tree; for some maps (e.g.
        // stormkeep) the .dds is the only variant present. Full-chain DXT1/3/5 files PASS THROUGH compressed
        // (no CPU decode, mips kept, S3TC on the GPU — see DdsDecoder); the rest decode to RGBA8 as before.
        Image? img = DdsDecoder.Decode(bytes, length);
        if (img != null)
            return img;
        GD.PrintErr($"[AssetSystem] failed to decode DDS '{vpath}'.");
        return null;
    }

    private static Image? DecodeUnknown(byte[] bytes, string vpath)
    {
        // PCX/WAL and other legacy formats aren't shipped by the data we mount; resolve to null so the
        // caller falls back (the resolver already preferred tga/png/jpg/dds).
        _ = bytes;
        string ext = AssetPaths.GetExtension(vpath);
        GD.PrintErr($"[AssetSystem] unsupported image format for '{vpath}' (ext '{ext}').");
        return null;
    }

    // -------------------------------------------------------------------------------------------------
    //  Fallbacks / engine images
    // -------------------------------------------------------------------------------------------------

    /// <summary>True when <paramref name="r"/> is one of this <see cref="AssetSystem"/>'s process/instance-shared
    /// 1×1 fallback singletons (white/black/checkerboard/white-cube/fallback-material) and must not be disposed by
    /// per-map teardown.</summary>
    /// <summary>True when <paramref name="r"/> is a texture currently tracked in this system's shared texture
    /// cache (for example external <c>maps/&lt;name&gt;/lm_NNNN</c> lightmap pages). Per-map teardown must not dispose
    /// cached textures directly — <see cref="ForgetUnreferencedTextures"/> evicts and disposes stale world textures
    /// once no material or cache entry references them.</summary>
    internal bool OwnsCachedTexture(Resource? r)
    {
        if (r is not Texture2D || !GodotObject.IsInstanceValid(r))
            return false;
        lock (_textureCacheGate)
            return _texturesById.ContainsKey(r.GetInstanceId());
    }

    internal bool IsSharedSingleton(Resource? r) =>
        r is not null && (ReferenceEquals(r, _whiteTexture) || ReferenceEquals(r, _blackTexture)
            || ReferenceEquals(r, _flatNormalTexture)
            || ReferenceEquals(r, _fallbackTexture) || ReferenceEquals(r, _whiteCube)
            || ReferenceEquals(r, _defaultReflectCube) || ReferenceEquals(r, _fallbackMaterial));

    /// <summary>A shared 1×1 white texture for <c>$whiteimage</c> stages and missing-albedo lightmaps.</summary>
    internal Texture2D WhiteTexture()
    {
        if (_whiteTexture != null)
            return _whiteTexture;
        var img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 255, 255, 255, 255 });
        _whiteTexture = ImageTexture.CreateFromImage(img);
        return _whiteTexture;
    }

    /// <summary>A shared 1×1 black texture — the identity for additive/EMISSION samplers (a bolt shader
    /// whose <c>_glow</c> companion is missing or provably all-black binds this so the emission term contributes nothing).</summary>
    internal Texture2D BlackTexture()
    {
        if (_blackTexture != null)
            return _blackTexture;
        var img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 0, 0, 0, 255 });
        _blackTexture = ImageTexture.CreateFromImage(img);
        return _blackTexture;
    }

    /// <summary>A shared 1×1 flat tangent-space normal <c>(128, 128, 255)</c> representing <c>(0, 0, 1)</c>
    /// for provably flat <c>_norm</c> companions so they never occupy megabytes of VRAM.</summary>
    internal Texture2D FlatNormalTexture()
    {
        if (_flatNormalTexture != null)
            return _flatNormalTexture;
        var img = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[] { 128, 128, 255, 255 });
        _flatNormalTexture = ImageTexture.CreateFromImage(img);
        return _flatNormalTexture;
    }

    /// <summary>The magenta/black checkerboard used when a texture cannot be resolved.</summary>
    internal Texture2D FallbackTexture()
    {
        if (_fallbackTexture != null)
            return _fallbackTexture;

        const int n = 16;
        var data = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            bool magenta = ((x >> 2) + (y >> 2) & 1) == 0;
            int d = (y * n + x) * 4;
            if (magenta) { data[d] = 255; data[d + 1] = 0; data[d + 2] = 255; }
            else         { data[d] = 0;   data[d + 1] = 0; data[d + 2] = 0;   }
            data[d + 3] = 255;
        }
        var img = Image.CreateFromData(n, n, false, Image.Format.Rgba8, data);
        _fallbackTexture = ImageTexture.CreateFromImage(img);
        return _fallbackTexture;
    }

    /// <summary>The shared unlit material wrapping <see cref="FallbackTexture"/> (the never-null result).</summary>
    internal Material FallbackMaterial()
    {
        return _fallbackMaterial ??= new StandardMaterial3D
        {
            ResourceName = "__missing__",
            AlbedoTexture = FallbackTexture(),
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
        };
    }

    // -------------------------------------------------------------------------------------------------
    //  Helpers
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Normalize a shader/texture name to the dictionary key: forward slashes, lower-cased, with any
    /// trailing image/script extension stripped. Mirrors the parser's case-insensitive, extensionless
    /// keys so <c>"textures/foo.tga"</c>, <c>"textures/foo"</c> and <c>"TEXTURES/FOO"</c> all collide.
    /// </summary>
    internal static string StripShaderExtension(string name)
    {
        string norm = AssetPaths.Normalize(name);
        // Strip a known image extension; also strip a ".shader" if a caller passed one.
        string ext = AssetPaths.GetExtension(norm);
        if (ext == "shader")
            return AssetPaths.StripExtension(norm);
        return AssetPaths.StripImageExtension(norm);
    }
}
