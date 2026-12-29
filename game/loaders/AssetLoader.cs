using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Dpm;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Md3;
using VortexArena.Formats.Mdl;
using VortexArena.Formats.Wavefront;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Sprites;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Loaders.Models; // IqmBuilder / DpmBuilder / Md3Builder

namespace VortexArena.Game.Loaders;

/// <summary>
/// The unified, host-side asset entry point for the Godot port: one object that owns a
/// <see cref="VirtualFileSystem"/> and an <see cref="AssetSystem"/> (the material/texture resolver) and turns
/// a virtual path into a ready Godot scene node or resource.
///
/// <para>It is the single place that knows the mapping from a file to the right importer + builder:
/// <list type="bullet">
///   <item><b>Models</b> are dispatched by their on-disk magic, NOT by extension, exactly as Darkplaces does
///         (<c>INTERQUAKEMODEL</c> → IQM, <c>DARKPLACESMODEL</c> → DPM, <c>IDP3</c> → MD3). The matching
///         sidecars are loaded through the VFS and passed to the builder: a <c>.framegroups</c> animation
///         table for every format, and a <c>_0.skin</c> material override for MD3.</item>
///   <item><b>Maps</b> go BspReader → <see cref="MapLoader.BuildMap"/> (render geometry) with collision built
///         on the side via <see cref="MapLoader.BuildCollision"/>.</item>
///   <item><b>Sprites</b> go SpriteReader → <see cref="SpriteBuilder.Build"/>.</item>
///   <item><b>Textures / materials</b> delegate straight to the owned <see cref="AssetSystem"/>.</item>
/// </list></para>
///
/// <para>The expensive part of a model/sprite load — reading the file and decoding the binary format plus
/// its sidecars — is cached per normalized vpath as a build factory; each call invokes it to produce a fresh,
/// independent scene node (Godot nodes and their script-backed state cannot be shared across two tree
/// positions, and a parsed POCO is cheap to re-build). Maps are not cached (a level is loaded once).</para>
///
/// All file reads go through the VFS, so a missing or malformed asset throws an
/// <see cref="VortexArena.Formats.AssetParseException"/> that callers can catch to skip the asset rather than crash.
/// </summary>
public sealed class AssetLoader
{
    // Model file magics (first bytes). MD3/MDL are 4-byte tags; IQM/DPM are 16-byte (NUL-padded) tags.
    private const string MagicIqm = "INTERQUAKEMODEL";
    private const string MagicDpm = "DARKPLACESMODEL";
    private const string MagicMd3 = "IDP3";
    private const string MagicMdl = "IDPO"; // Quake1 MDL (alias) — casings, gib chunk, legacy projectile props

    private readonly VirtualFileSystem _vfs;
    private readonly AssetSystem _assets;
    private readonly FontLoader _fonts;

    // We cache the *parsed* inputs (the expensive binary decode + sidecar parse), NOT the built Godot node:
    // the builders return nodes backed by C# script fields (Md3Morph, Skeleton3D-driven IQM/DPM) that
    // Node.Duplicate() would not deep-copy correctly, and Godot resources/nodes can't be shared across two
    // tree positions anyway. So each LoadModel/LoadSprite call rebuilds a fresh node from the cached parse —
    // cheap relative to re-reading and re-decoding the file. Null caches a known parse failure.
    private readonly Dictionary<string, ModelParse> _modelCache = new(StringComparer.Ordinal);
    // The model parse cache is written from the streamer's worker lane too (PrepareModel — the menu warm's
    // off-thread half), so every read/write goes through this gate. Uncontended in the common case; a
    // double-parse race is harmless (last writer wins, both entries are equivalent), exactly like
    // _skeletalParseCache below.
    private readonly object _modelCacheGate = new();
    private readonly Dictionary<string, Func<Node3D?>?> _spriteCache = new(StringComparer.Ordinal);
    private readonly List<SpriteShared> _spriteShared = new();
    // Model keys already reported as having DPM bone names renamed for Godot (BoneNames), so the notice
    // prints once per model. Concurrent because model parsing runs off the main thread in PrepareModel.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _renamedBoneNotices =
        new(StringComparer.Ordinal);
    // Per-weapon shot-origin (QC movedir, Quake model-local coords), keyed by the "v|h" vpath pair (or just v
    // when no hand rig); null caches "neither model has a shot tag".
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Numerics.Vector3?> _muzzleOffsetCache = new(StringComparer.Ordinal);
    // Per-weapon exterior muzzle origin (third-person carried weapon flash socket), keyed by "v|h".
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Numerics.Vector3?> _exteriorMuzzleCache = new(StringComparer.Ordinal);
    // Per-h_-rig first-person render bucket: true = invisible-hand (render v_ attached to "weapon" bone),
    // false = full-model (render the h_ rig itself), null = missing/unparsable. Keyed by normalized vpath.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool?> _rigBucketCache = new(StringComparer.Ordinal);
    // Resolved sample -> decoded AudioStream (or null when the sample resolves to nothing). The stream is
    // immutable and safe to share across many AudioStreamPlayer3D, so unlike models we cache the built resource.
    private readonly Dictionary<(string Path, bool Exact), AudioStream?> _soundCache = new();
    // Written from the streamer's worker lane too (WarmSoundOffThread — the menu warm decodes the whole
    // registered sound set), so every read/write takes this gate. A double-build race is harmless: the streams
    // are immutable and last writer wins.
    private readonly object _soundCacheGate = new();

    // (perf 2026-07-03) Grow-only per-thread FILE buffer for model reads — the same pooling AssetSystem's
    // texture path uses (LoadImageFromVpath). Every LoadModel/ParseSkeletalModel/LoadMd3 used to allocate a
    // fresh full-file byte[] (player IQMs ~0.5-1.2 MB, all > the 85 KB LOH threshold), which at the bot-join
    // window meant one LOH array per roster model inside a single frame. The parsed output never aliases the
    // input (every reader copies into its own arrays), so the buffer is safe to reuse across reads on the
    // same thread. Touched from the main thread and the streamer's dedicated lane workers (a small FIXED
    // thread set — see BackgroundAssetStreamer — so per-thread growth is bounded and converges).
    [ThreadStatic] private static byte[]? _fileScratch;

    /// <summary>Read a model file into the per-thread scratch and return the valid window. The span is only
    /// valid until the next read on this thread — parse it fully before reading anything else.</summary>
    private ReadOnlySpan<byte> ReadModelBytes(string key)
    {
        int length = _vfs.ReadBytesInto(key, ref _fileScratch);
        return new ReadOnlySpan<byte>(_fileScratch, 0, length);
    }

    // (hitch-fix 2026-06-14) Skeletal-IQM parse cache keyed by normalized vpath (model only — none of these
    // depend on skinIndex; the skin only selects materials, loaded separately per call). The AnimationLibrary
    // build is the 100-360 ms / ~50-100 MB worker burst behind the bot-spawn hitch storm (PERFORMANCE_REPORT
    // §13.3 backlog #1): every bot wearing the same model re-ran it. The parsed IqmData is immutable post-read and
    // the AnimationLibrary is attached verbatim (IqmBuilder.Build -> AddAnimationLibrary, no per-instance
    // mutation; bone tracks are "Skeleton3D:bone" paths identical across instances), so both are safe to share.
    // Touched from BackgroundAssetStreamer worker threads -> guarded by _skeletalCacheGate.
    private readonly Dictionary<string, (IqmData Iqm, IReadOnlyList<FrameGroup>? Groups, AnimationLibrary? Anims, string? DefaultClip)>
        _skeletalParseCache = new(StringComparer.Ordinal);
    private readonly object _skeletalCacheGate = new();

    // (2026-08-02) Built skinned GEOMETRY cache, keyed "vpath#skin" — the ArrayMesh + rest Skin every wearer
    // of a model shares (IqmBuilder.SharedSkinnedGeometry; the DP model_t contract). Measured perf-NEUTRAL on
    // the 6-bot bench (every model there builds once) — kept for N-wearer correctness and VRAM at scale:
    // forcemodels, high player counts, corpse copies, mid-match joins. Main-thread only (RenderingServer-
    // backed), so no gate: builds run on the main thread by construction (BuildSkeletalModel's contract).
    // Lifetime = this loader (same as the material/texture caches); teardown discipline lives in the
    // IsShared checks at the three mesh-dispose sites.
    private readonly Dictionary<string, IqmBuilder.SharedSkinnedGeometry> _skeletalGeometryCache =
        new(StringComparer.Ordinal);


    /// <summary>
    /// When set, <see cref="LoadModel"/> builds skeletal (IQM and DPM) models WITHOUT their animation clip library:
    /// the node still has its skeleton, mesh and an (empty) AnimationPlayer, but no clips. For a caller that
    /// poses every bone itself each frame (legacy compatibility mode, where the server's client program owns
    /// the pose) the library is pure cost - ~100-360 ms and tens of MB per player model, built and never
    /// played. Default false: the native client's models are unchanged. Set once, before the first load.
    /// </summary>
    public bool SkipModelAnimations { get; set; }

    // The one empty library every clip-less model shares (attached verbatim, never mutated).
    private AnimationLibrary? _noAnimations;

    /// <summary>The virtual filesystem this loader reads from (mounted gamedirs/pk3s).</summary>
    public VirtualFileSystem Vfs => _vfs;

    /// <summary>The material/texture resolver shared with the model/map builders.</summary>
    public AssetSystem Assets => _assets;

    // A worker can finish after an overlay has gone away. Give each set of files its own caches
    // so even a late write goes into the set the worker started with.
    private sealed class ModelCaches
    {
        // Parsed MD3 data cache for the client's per-entity ModelResolver (world items/gibs/monsters render via the
        // MD3 morph/snapshot path). Keyed by normalized vpath; null caches a miss / non-MD3 model.
        public readonly ConcurrentDictionary<string, Md3Data?> Md3 = new(StringComparer.Ordinal);
        // Shared parsed MuzzleTag.Model cache populated by BuildModelFactory and LoadMuzzleModel so weapon precache
        // never re-reads or re-parses the same v_/h_ file three times across LoadMuzzleOffset, WeaponRigIsInvisibleHand,
        // and LoadModel.
        public readonly ConcurrentDictionary<string, VortexArena.Formats.MuzzleTag.Model> MuzzleModels =
            new(StringComparer.Ordinal);
        // Per-weapon shot-origin (QC movedir, Quake model-local coords), keyed by the "v|h" vpath pair (or just v
        // when no hand rig); null caches "neither model has a shot tag".
        public readonly ConcurrentDictionary<string, System.Numerics.Vector3?> MuzzleOffsets = new(StringComparer.Ordinal);
        // Per-h_-rig first-person render bucket: true = invisible-hand (render v_ attached to "weapon" bone),
        // false = full-model (render the h_ rig itself), null = missing/unparsable. Keyed by normalized vpath.
        public readonly ConcurrentDictionary<string, bool?> RigBuckets = new(StringComparer.Ordinal);
        // Per-(model, skinIndex) prepared surface + sidecar cache so main-thread LoadSkeletalModel never re-reads
        // .skin/.txt files or re-runs IqmBuilder.PrepareMesh after LoadPrewarmer already parsed them off-thread.
        public readonly ConcurrentDictionary<string, (SkinFile? Skin, ModelInfo? Info, IqmBuilder.PreparedSurface[]? Prepared, IqmBuilder.PreparedSurface[][]? Coarser,
        Engine.Rendering.GorePartMesh[]? Severed)>
            Skins = new(StringComparer.Ordinal);
        public VortexArena.Formats.Images.QuakePalette? Palette;
        public readonly Dictionary<string, MdlShared> MdlSharedModels = new(StringComparer.Ordinal);
    }

    private volatile ModelCaches _assetGeneration = new();

    internal void InvalidateModAssets(bool shadersChanged)
    {
        _assetGeneration = new();
        PlayerSoundResolver.Invalidate(_vfs);
        lock (_soundCacheGate) _soundCache.Clear();
        lock (_modelCacheGate) _modelCache.Clear();
        lock (_skeletalCacheGate) _skeletalParseCache.Clear();
        _skeletalGeometryCache.Clear();
        _spriteCache.Clear();
        _spriteShared.Clear();
        _muzzleOffsetCache.Clear();
        _exteriorMuzzleCache.Clear();
        _rigBucketCache.Clear();
        _assets.InvalidateModAssets(shadersChanged);
    }

    /// <summary>
    /// Empties the caches that hold engine resources and adds them to <paramref name="into"/>, for the owner of a
    /// private loader that is about to free it all (see <see cref="AssetSystem.ReleaseResources"/>).
    /// </summary>
    internal void ReleaseResources(ICollection<Resource> into)
    {
        foreach (IqmBuilder.SharedSkinnedGeometry g in _skeletalGeometryCache.Values)
            foreach (Resource? r in new Resource?[] { g.Mesh, g.Skin }
                .Concat(IqmBuilder.Coarser(g.Mesh) ?? []).Concat((IqmBuilder.Severed(g.Mesh) ?? []).Select(b => b.Mesh)))
            {
                if (r is null || !GodotObject.IsInstanceValid(r)) continue;
                IqmBuilder.UnmarkShared(r);
                into.Add(r);
            }
        _skeletalGeometryCache.Clear();
        lock (_skeletalCacheGate)
        {
            foreach (var parse in _skeletalParseCache.Values)
                if (parse.Anims is not null) into.Add(parse.Anims);
            _skeletalParseCache.Clear();
        }
        if (_noAnimations is not null)
        {
            into.Add(_noAnimations);
            _noAnimations = null;
        }
        lock (_soundCacheGate)
        {
            foreach (AudioStream? s in _soundCache.Values)
                if (s is not null && GodotObject.IsInstanceValid(s))
                    into.Add(s);
            _soundCache.Clear();
        }
        ModelCaches generation = _assetGeneration;
        lock (_modelCacheGate)
        {
            foreach (MdlShared shared in generation.MdlSharedModels.Values)
                shared.ReleaseResources(into);
            generation.MdlSharedModels.Clear();
            _modelCache.Clear();
        }
        generation.Skins.Clear();
        generation.Md3.Clear();
        generation.MuzzleModels.Clear();
        generation.MuzzleOffsets.Clear();
        generation.RigBuckets.Clear();
        foreach (SpriteShared shared in _spriteShared)
            shared.ReleaseResources(into);
        _spriteShared.Clear();
        _spriteCache.Clear();
        _muzzleOffsetCache.Clear();
        _exteriorMuzzleCache.Clear();
        _rigBucketCache.Clear();
        _assets.ReleaseResources(into);
    }

    /// <summary>
    /// The Quake palette of this loader's game data, by DarkPlaces' rule (palette.c Palette_Load): the colours
    /// of <c>gfx/palette.lmp</c> or the built-in Quake palette, and a full-bright range only when
    /// <c>gfx/colormap.lmp</c> says how long it is. Xonotic's data has neither file, so there the palette is
    /// the built-in one with no full-brights; a server's packages may add them. Read once, on first use.
    /// </summary>
    public VortexArena.Formats.Images.QuakePalette QuakePalette => PaletteFor(_assetGeneration);

    private VortexArena.Formats.Images.QuakePalette PaletteFor(ModelCaches generation) => generation.Palette ??=
        VortexArena.Formats.Images.QuakePalette.Load(ReadOptional("gfx/palette.lmp"), ReadOptional("gfx/colormap.lmp"));

    private byte[]? ReadOptional(string vpath)
    {
        try
        {
            return _vfs.Exists(vpath) ? _vfs.ReadBytes(vpath) : null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The font cache/loader over the same VFS.</summary>
    public FontLoader Fonts => _fonts;

    /// <summary>
    /// Build a loader over an already-mounted <paramref name="vfs"/>. The <see cref="AssetSystem"/> is
    /// constructed over the same VFS so shader/texture resolution sees the same mounts.
    /// </summary>
    public AssetLoader(VirtualFileSystem vfs)
    {
        _vfs = vfs ?? throw new ArgumentNullException(nameof(vfs));
        // A Quake 3 shader script is drawn as DarkPlaces draws it when the native game is on DarkPlaces'
        // colour arithmetic (NativeColour; a legacy session sets this itself).
        _assets = new AssetSystem(_vfs) { DarkPlacesRules = VortexArena.Game.Client.NativeColour.Enabled };
        _fonts = new FontLoader(_vfs);
    }

    /// <summary>Build a loader over an existing <see cref="AssetSystem"/> (when the host already made one).</summary>
    public AssetLoader(VirtualFileSystem vfs, AssetSystem assets)
    {
        _vfs = vfs ?? throw new ArgumentNullException(nameof(vfs));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _fonts = new FontLoader(_vfs);
    }

    // =============================================================================================
    //  Models  (dispatch by magic)
    // =============================================================================================

    /// <summary>
    /// Load a model from the VFS at <paramref name="vpath"/>, dispatching by the file's magic (not its
    /// extension) to the right importer + Godot builder, and passing any sibling <c>.framegroups</c> /
    /// <c>_N.skin</c> sidecars. Returns an independent scene node (a duplicate of the cached template), or
    /// <c>null</c> when the file is missing or cannot be parsed.
    /// </summary>
    /// <param name="vpath">Virtual path, e.g. <c>"models/player/erebus.iqm"</c>.</param>
    /// <param name="skinIndex">Which <c>_N.skin</c> variant to apply for skinned formats (MD3). Default 0.</param>
    public Node3D? LoadModel(string vpath, int skinIndex = 0)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0)
            return null;

        // [#48] Quake SPRITE models (.spr — the chat bubble models/misc/chatbubble.spr is the stock user): route
        // through the real sprite pipeline (SpriteReader parses IDSP/IDS2 incl. the Half-Life embedded-palette
        // chatbubble; SpriteBuilder sizes the quad from the frame, picks the billboard mode from the sprite type,
        // applies the frame origin, animates multi-frame sprites, and caches). SpriteBuilder's DP external-frame
        // override still prefers the shipped `<name>.spr_0.tga` when present. This replaced a hand-rolled 16×16
        // quad that bypassed all of the above; LoadSprite returns null only when the container can't be parsed.
        if (key.EndsWith(".spr", StringComparison.OrdinalIgnoreCase))
        {
            Node3D? sprite = LoadSprite(key);
            if (sprite is not null)
                return sprite;
            // Unparseable container → fall through to the normal (placeholder) path.
        }

        // Cache key includes the skin variant (different skins build different nodes).
        string cacheKey = skinIndex == 0 ? key : $"{key}#skin{skinIndex}";
        ModelCaches generation = _assetGeneration;
        ModelParse? entry;
        lock (_modelCacheGate)
            _modelCache.TryGetValue(cacheKey, out entry);
        if (entry is null)
        {
            // Parse outside the lock so a slow read never blocks another model's lookup (the
            // _skeletalParseCache rule). A race just re-parses; both entries are equivalent.
            entry = BuildModelFactory(key, skinIndex) ?? ModelParse.Failed;
            lock (_modelCacheGate)
                if (generation == _assetGeneration) _modelCache[cacheKey] = entry;
        }
        return entry.Factory?.Invoke();
    }

    /// <summary>A model's cached parse: the node factory (<c>null</c> when the file is missing or unparsable —
    /// a cached negative) plus the material names its build will resolve. The material list is the work-list
    /// the OFF-THREAD texture predecode needs (<see cref="PrepareModel"/>), which is why it is captured here
    /// at parse time rather than recomputed later.</summary>
    private sealed record ModelParse(Func<Node3D?>? Factory, IReadOnlyList<string> Materials)
    {
        /// <summary>The cached negative: a model that could not be read or parsed.</summary>
        public static readonly ModelParse Failed = new(null, Array.Empty<string>());
    }

    /// <summary>
    /// OFF-THREAD-SAFE: read + parse <paramref name="vpath"/> and publish the result into the shared model
    /// cache WITHOUT building any Godot node, returning the material names the eventual build will resolve.
    /// This is the worker half of a cold model load — the read, the format parse and the sidecar parse are
    /// pure C# over the thread-safe VFS (the same chain <see cref="ParseSkeletalModel"/> already runs on the
    /// streamer lane). A later main-thread <see cref="LoadModel"/> then finds the parse cached and only pays
    /// the Godot build.
    ///
    /// <para>Pair it with <see cref="AssetSystem.PredecodeMaterialTextures"/> over the returned names to move
    /// the texture read+decode off the main thread as well, leaving only the GPU upload — the split the menu
    /// warm and the live player-model stream both rely on.</para>
    ///
    /// <para>Returns an EMPTY list for a miss, an unparsable file, or a Quake1 <c>MDL</c>: <c>MdlBuilder.Prepare</c>
    /// creates an <see cref="ArrayMesh"/> at parse time, which is main-thread-only, so an MDL is deliberately
    /// left for <see cref="LoadModel"/> to handle synchronously (nothing is cached, so it simply loads cold).</para>
    /// </summary>
    public IReadOnlyList<string> PrepareModel(string vpath, int skinIndex = 0)
    {
        string key = AssetPaths.Normalize(vpath);
        // Sprites build through LoadSprite (SpriteBuilder is Godot-backed) — not preparable off-thread.
        if (key.Length == 0 || key.EndsWith(".spr", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<string>();

        string cacheKey = skinIndex == 0 ? key : $"{key}#skin{skinIndex}";
        lock (_modelCacheGate)
            if (_modelCache.TryGetValue(cacheKey, out ModelParse? hit))
                return hit.Materials;

        ModelCaches generation = _assetGeneration;
        ModelParse? entry = BuildModelFactory(key, skinIndex, offThread: true);
        if (entry is null)
            return Array.Empty<string>();   // MDL — main-thread only; leave the cache empty so LoadModel parses it
        lock (_modelCacheGate)
            if (generation == _assetGeneration) _modelCache[cacheKey] = entry;
        return entry.Materials;
    }

    /// <summary>
    /// True when <paramref name="vpath"/>'s parse is already in the model cache — i.e. a <see cref="LoadModel"/>
    /// now would skip the read+parse and only pay the Godot build. A cached NEGATIVE (missing/unparsable file)
    /// also counts as prepared: the load path will degrade to its placeholder immediately, which is not work
    /// worth deferring. THREAD-SAFE (same gate as the cache). The graceful-load fallback probes this per frame
    /// for a pending equip, so it must stay a dictionary lookup and nothing more.
    /// </summary>
    public bool IsModelPrepared(string vpath, int skinIndex = 0)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0 || key.EndsWith(".spr", StringComparison.OrdinalIgnoreCase))
            return true;   // sprites/empty: LoadModel handles these synchronously either way
        string cacheKey = skinIndex == 0 ? key : $"{key}#skin{skinIndex}";
        lock (_modelCacheGate)
            return _modelCache.ContainsKey(cacheKey);
    }

    /// <summary>
    /// Parse a model as raw <see cref="Md3Data"/> for the client's per-entity <c>ClientWorld.ModelResolver</c>
    /// (world items/gibs/monsters that render via the MD3 morph/snapshot path). Returns null for a missing file
    /// or a model outside MD3 and static OBJ (IQM/DPM go through <see cref="LoadModel"/>); cached per normalized vpath.
    /// </summary>
    public Md3Data? LoadMd3(string vpath)
    {
        ModelCaches generation = _assetGeneration;
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0)
            return null;
        if (generation.Md3.TryGetValue(key, out Md3Data? cached))
            return cached;

        Md3Data? data = null;
        try
        {
            ReadOnlySpan<byte> bytes = ReadModelBytes(key);
            if (ReadMagic(bytes).StartsWith(MagicMd3, StringComparison.Ordinal))
                data = Md3Reader.Read(bytes);
            else if (key.EndsWith(".obj", StringComparison.OrdinalIgnoreCase))
                data = ObjReader.Read(bytes);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] md3 '{key}' read/parse failed: {ex.Message}");
        }
        generation.Md3[key] = data;
        return data;
    }

    /// <summary>
    /// Compute a weapon's per-model shot origin (QC <c>movedir</c>) in MODEL-LOCAL Quake coords (x=fwd, y=+left,
    /// z=up), faithful to <c>CL_WeaponEntity_SetModel</c>'s full v_-then-h_ selection (all.qc:367-424): given the
    /// <c>v_*</c> VISUAL model path and the sibling <c>h_*</c> HAND RIG path, prefer the v_ model's own
    /// <c>shot</c>/<c>tag_shot</c> tag transformed THROUGH the h_ rig's <c>weapon</c>/<c>tag_weapon</c> attach
    /// bone; else fall back to the h_ rig's OWN shot tag; else null. Both files are magic-dispatched (extensions
    /// lie: v_*.md3 are often IQM, h_*.iqm are DPM) onto the Godot-free
    /// <see cref="VortexArena.Formats.MuzzleTag.ComputeShotOrigin"/>. (In stock content every v_ model is
    /// tag-less, so this always resolves to the h_ rig's own shot tag — but the composition is here and correct
    /// for any future weapon that ships a v_ shot tag.) Returns null when neither model carries a shot tag — the
    /// caller then keeps the generic muzzle fallback. Cached per normalized (v,h) vpath pair.
    /// </summary>
    /// <param name="vModelPath">The <c>v_*</c> visual-model vpath (e.g. <c>models/weapons/v_rl.md3</c>).</param>
    /// <param name="hRigPath">The sibling <c>h_*</c> hand-rig vpath, or null/missing to use only the v_ model.</param>
    public System.Numerics.Vector3? LoadMuzzleOffset(string vModelPath, string? hRigPath)
    {
        ModelCaches generation = _assetGeneration;
        string vKey = AssetPaths.Normalize(vModelPath);
        if (vKey.Length == 0)
            return null;
        string hKey = string.IsNullOrEmpty(hRigPath) ? "" : AssetPaths.Normalize(hRigPath!);
        string cacheKey = hKey.Length == 0 ? vKey : $"{vKey}|{hKey}";
        if (generation.MuzzleOffsets.TryGetValue(cacheKey, out System.Numerics.Vector3? cached))
            return cached;

        // Load each model INDEPENDENTLY (try-read, NO _vfs.Exists pre-gate). A stock weapon's v_ model is
        // tag-less, so movedir comes from the h_ rig's own shot tag (ComputeShotOrigin branch 4) — if a flaky
        // Exists() (path-normalization mismatch) blocked the h_ load, the whole result collapsed to null and the
        // weapon silently fell back to the generic CENTERED muzzle (the "blaster fires from screen center, not
        // the gun" regression — the old single-arg path read the h_ rig directly with no Exists check). A
        // genuinely-absent file just yields Model.None here.
        VortexArena.Formats.MuzzleTag.Model vModel = TryLoadMuzzleModel(vKey);
        VortexArena.Formats.MuzzleTag.Model hRig = TryLoadMuzzleModel(hKey);
        System.Numerics.Vector3? offset = VortexArena.Formats.MuzzleTag.ComputeShotOrigin(vModel, hRig);
        generation.MuzzleOffsets[cacheKey] = offset;
        return offset;
    }

    public System.Numerics.Vector3? LoadExteriorMuzzle(string visual, string rig)
    {
        string vKey = AssetPaths.Normalize(visual);
        string hKey = string.IsNullOrEmpty(rig) ? "" : AssetPaths.Normalize(rig);
        string cacheKey = hKey.Length == 0 ? vKey : $"{vKey}|{hKey}";
        if (_exteriorMuzzleCache.TryGetValue(cacheKey, out System.Numerics.Vector3? cached))
            return cached;
        var vModel = TryLoadMuzzleModel(vKey, out bool vFailed);
        var hModel = TryLoadMuzzleModel(hKey, out bool hFailed);
        System.Numerics.Vector3? result = VortexArena.Formats.MuzzleTag.ExteriorShotOrigin(vModel, hModel);
        if (!vFailed && !hFailed)
            _exteriorMuzzleCache[cacheKey] = result;
        return result;
    }

    /// <summary>Parse a model into a <see cref="VortexArena.Formats.MuzzleTag.Model"/>, or <c>None</c> on any
    /// failure (empty key, missing file, unparsable) — so one model's absence never nulls the muzzle result.</summary>
    private VortexArena.Formats.MuzzleTag.Model TryLoadMuzzleModel(string key)
        => TryLoadMuzzleModel(key, out _);

    private VortexArena.Formats.MuzzleTag.Model TryLoadMuzzleModel(string key, out bool failed)
    {
        failed = false;
        if (key.Length == 0)
            return VortexArena.Formats.MuzzleTag.Model.None;
        try { return LoadMuzzleModel(key); }
        catch { failed = true; return VortexArena.Formats.MuzzleTag.Model.None; }
    }

    /// <summary>
    /// Classify a weapon's first-person render bucket from its <c>h_*</c> HAND RIG (Base
    /// <c>CL_WeaponEntity_SetModel</c>, all.qc:381-400): does the rig expose a <c>weapon</c>/<c>tag_weapon</c>
    /// attach bone?
    /// <list type="bullet">
    ///   <item><c>true</c> — <b>invisible-hand</b> (the IQM rigs h_arc/h_nex/h_shotgun/…): Base creates a
    ///   <c>weaponchild</c> and renders the <c>v_</c> visual model attached to that bone.</item>
    ///   <item><c>false</c> — <b>full-model</b> (the DPM rigs h_rl/h_crylink/h_electro/h_gl/h_hagar/ok_*): Base
    ///   leaves <c>weaponchild</c> NULL and renders the <b>h_ rig itself</b> (its own gun+hand mesh).</item>
    ///   <item><c>null</c> — no rig file at this path, or it could not be parsed (caller treats as invisible-hand
    ///   so it keeps the legacy v_ path rather than rendering nothing).</item>
    /// </list>
    /// Dispatch is by on-disk magic (extensions lie: h_*.iqm are often DPM). Cached per normalized vpath.
    /// </summary>
    /// <param name="hRigPath">The <c>h_*</c> hand-rig vpath (e.g. <c>models/weapons/h_rl.iqm</c>).</param>
    public bool? WeaponRigIsInvisibleHand(string hRigPath)
    {
        ModelCaches generation = _assetGeneration;
        string key = AssetPaths.Normalize(hRigPath);
        if (key.Length == 0 || !_vfs.Exists(key))
            return null;
        if (generation.RigBuckets.TryGetValue(key, out bool? cached))
            return cached;

        bool? result = null;
        try
        {
            VortexArena.Formats.MuzzleTag.Model rig = LoadMuzzleModel(key);
            result = VortexArena.Formats.MuzzleTag.IsInvisibleHandRig(rig);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] rig classify '{key}' read/parse failed: {ex.Message}");
        }
        generation.RigBuckets[key] = result;
        return result;
    }

    /// <summary>Read unscaled Quake-space model bounds without loading any render assets.</summary>
    public (System.Numerics.Vector3 Mins, System.Numerics.Vector3 Maxs)? LoadSandboxModelBounds(string path)
    {
        try
        {
            ReadOnlySpan<byte> bytes = ReadModelBytes(AssetPaths.Normalize(path));
            string magic = ReadMagic(bytes);
            if (magic.StartsWith(MagicDpm, StringComparison.Ordinal))
            {
                DpmData model = DpmReader.Read(bytes);
                return (model.Mins, model.Maxs);
            }

            var mins = new System.Numerics.Vector3(float.PositiveInfinity);
            var maxs = new System.Numerics.Vector3(float.NegativeInfinity);
            if (magic.StartsWith(MagicMd3, StringComparison.Ordinal) || path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase))
            {
                var model = magic.StartsWith(MagicMd3, StringComparison.Ordinal) ? Md3Reader.Read(bytes) : ObjReader.Read(bytes);
                foreach (Md3Frame frame in model.Frames)
                    Include(frame.Mins, frame.Maxs);
            }
            else if (magic.StartsWith(MagicIqm, StringComparison.Ordinal))
            {
                IqmData model = IqmReader.Read(bytes);
                if (model.Bounds is { Length: > 0 } bounds)
                {
                    foreach (IqmBounds frame in bounds)
                        Include(frame.Mins, frame.Maxs);
                }
                else
                {
                    foreach (System.Numerics.Vector3 position in model.Positions)
                        Include(position, position);
                }
            }
            return float.IsFinite(mins.X) ? (mins, maxs) : null;

            void Include(System.Numerics.Vector3 lo, System.Numerics.Vector3 hi)
            {
                mins = System.Numerics.Vector3.Min(mins, lo);
                maxs = System.Numerics.Vector3.Max(maxs, hi);
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] sandbox model '{path}' bounds read failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Read+magic-dispatch a single model file into a Godot-free <see cref="VortexArena.Formats.MuzzleTag.Model"/>
    /// (or the empty model on a missing/unknown file). Reuses the cached parse populated by <see cref="PrepareModel"/>
    /// / <see cref="LoadModel"/> whenever available so weapon models are never read or parsed twice.</summary>
    private VortexArena.Formats.MuzzleTag.Model LoadMuzzleModel(string key)
    {
        ModelCaches generation = _assetGeneration;
        if (generation.MuzzleModels.TryGetValue(key, out VortexArena.Formats.MuzzleTag.Model cached))
            return cached;

        ReadOnlySpan<byte> bytes = ReadModelBytes(key);
        string magic = ReadMagic(bytes);
        VortexArena.Formats.MuzzleTag.Model model = VortexArena.Formats.MuzzleTag.Model.None;
        if (magic.StartsWith(MagicIqm, StringComparison.Ordinal))
            model = VortexArena.Formats.MuzzleTag.Model.Of(IqmReader.Read(bytes));
        else if (magic.StartsWith(MagicDpm, StringComparison.Ordinal))
            model = VortexArena.Formats.MuzzleTag.Model.Of(DpmReader.Read(bytes));
        else if (magic.StartsWith(MagicMd3, StringComparison.Ordinal))
        {
            Md3Data md3 = Md3Reader.Read(bytes);
            generation.Md3.TryAdd(key, md3);
            model = VortexArena.Formats.MuzzleTag.Model.Of(md3);
        }
        generation.MuzzleModels.TryAdd(key, model);
        return model;
    }

    /// <summary>
    /// Read+parse the model and its sidecars once and return a factory that builds a fresh Godot node from
    /// the cached parse on each call, together with the material names that build will resolve. Returns
    /// <see cref="ModelParse.Failed"/> (a cached negative) if the file is missing or not a known model.
    ///
    /// <para>The read + format parse + sidecar parse are pure C# and thread-safe, so this whole method runs on
    /// the streamer's worker lane via <see cref="PrepareModel"/> — with ONE exception: the Quake1 MDL branch
    /// builds its <see cref="ArrayMesh"/> eagerly, which is main-thread-only. <paramref name="offThread"/>
    /// makes that branch return <c>null</c> ("not preparable from here") instead of touching Godot.</para>
    /// </summary>
    private ModelParse? BuildModelFactory(string key, int skinIndex, bool offThread = false)
    {
        ModelCaches generation = _assetGeneration;
        ReadOnlySpan<byte> bytes;
        try
        {
            bytes = ReadModelBytes(key);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] model '{key}' read failed: {ex.Message}");
            return ModelParse.Failed;
        }

        string magic = ReadMagic(bytes);
        try
        {
            if (magic.StartsWith(MagicIqm, StringComparison.Ordinal))
            {
                IqmData iqm = IqmReader.Read(bytes);
                generation.MuzzleModels.TryAdd(key, VortexArena.Formats.MuzzleTag.Model.Of(iqm));
                IReadOnlyList<FrameGroup>? groups = LoadFrameGroups(key);
                SkinFile? skin = _assets.LoadModelSkin(key, skinIndex);
                // Pre-build & cache the AnimationLibrary right here (runs off-thread in PrepareModel!) so
                // LoadModel never builds animation tracks on the main thread or rebuilds them per instance.
                AnimationLibrary? prebuiltAnims = null;
                string? prebuiltDefaultClip = null;
                if (!SkipModelAnimations)
                    prebuiltAnims = IqmBuilder.BuildAnimationLibrary(iqm, groups, out prebuiltDefaultClip);
                var shared = new IqmBuilder.SharedSkinnedGeometry
                {
                    PreparedSurfaces = IqmBuilder.PrepareMesh(iqm, skin),
                };
                return new ModelParse(
                    () => IqmBuilder.Build(iqm, _assets, groups, skin,
                        SkipModelAnimations ? _noAnimations ??= new AnimationLibrary() : prebuiltAnims,
                        SkipModelAnimations ? null : prebuiltDefaultClip, shared),
                    IqmEffectiveMaterials(iqm, skin));
            }
            if (magic.StartsWith(MagicDpm, StringComparison.Ordinal))
            {
                DpmData dpm = DpmReader.Read(bytes);
                generation.MuzzleModels.TryAdd(key, VortexArena.Formats.MuzzleTag.Model.Of(dpm));
                // Once per model, not per skin or re-parse: says which file had names Godot would refuse.
                if (DpmBuilder.HasRenamedBones(dpm, out string renamed) && _renamedBoneNotices.TryAdd(key, 0))
                    GD.Print($"[AssetLoader] model '{key}': DPM bone names renamed for Godot, e.g. " +
                             $"'{renamed}' -> '{VortexArena.Formats.BoneNames.Sanitize(renamed)}'");
                IReadOnlyList<FrameGroup>? groups = LoadFrameGroups(key);
                AnimationLibrary? prebuiltAnims = null;
                List<string>? prebuiltClips = null;
                if (!SkipModelAnimations)
                    prebuiltAnims = DpmBuilder.BuildAnimationLibrary(dpm, groups, out prebuiltClips);
                var shared = new DpmBuilder.SharedSkinnedGeometry
                {
                    PreparedMeshes = DpmBuilder.PrepareMesh(dpm),
                };
                return new ModelParse(
                    () => DpmBuilder.Build(dpm, _assets, groups, buildAnimations: !SkipModelAnimations,
                        prebuiltAnims: prebuiltAnims, prebuiltClipNames: prebuiltClips, shared: shared),
                    DpmBuilder.EffectiveMaterials(dpm));
            }
            if (magic.StartsWith(MagicMd3, StringComparison.Ordinal) || key.EndsWith(".obj", StringComparison.OrdinalIgnoreCase))
            {
                Md3Data md3 = magic.StartsWith(MagicMd3, StringComparison.Ordinal) ? Md3Reader.Read(bytes) : ObjReader.Read(bytes);
                generation.Md3.TryAdd(key, md3);
                generation.MuzzleModels.TryAdd(key, VortexArena.Formats.MuzzleTag.Model.Of(md3));
                SkinFile? skin = _assets.LoadModelSkin(key, skinIndex);
                IReadOnlyList<FrameGroup>? groups = LoadFrameGroups(key);
                var sharedFrame0 = new Md3Builder.SharedFrame0Geometry
                {
                    Surfaces = Md3Builder.PrepareFrame0(md3, _assets, skin),
                };
                return new ModelParse(() => Md3Builder.Build(md3, _assets, skin, groups, sharedFrame0),
                                      Md3Builder.EffectiveMaterials(md3, skin));
            }
            if (magic.StartsWith(MagicMdl, StringComparison.Ordinal))
            {
                // Quake1 MDL ("IDPO"). The files that actually reach here are static single-frame props
                // (models/casing_shell.mdl + casing_steel.mdl for the shotgun casing, models/gibs/chunk.mdl for
                // the fast gib chunk). Parse + decode vertices & palette skin off-thread in PrepareModel, and
                // build the shared ArrayMesh lazily on first main-thread Instantiate call.
                MdlData mdl = MdlReader.Read(bytes);
                if (_assets.DarkPlacesRules || mdl.Frames.Length > 1 || mdl.Skins.Length > 1)
                {
                    MdlShared? shared;
                    lock (_modelCacheGate)
                        generation.MdlSharedModels.TryGetValue(key, out shared);
                    if (shared is null)
                    {
                        shared = MdlBuilder.Share(mdl, _assets, key, PaletteFor(generation));
                        lock (_modelCacheGate)
                            generation.MdlSharedModels.TryAdd(key, shared);
                    }
                    return new ModelParse(() => MdlBuilder.Instantiate(shared, skinIndex), shared.ExternalMaterialNames);
                }
                MdlBuilder.PreparedCpu cpu = MdlBuilder.PrepareCpu(mdl, 0);
                MdlBuilder.Prepared? prep = offThread ? null : MdlBuilder.PrepareFromCpu(cpu);
                return new ModelParse(() => MdlBuilder.Instantiate(prep ??= MdlBuilder.PrepareFromCpu(cpu)),
                                      Array.Empty<string>());
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] model '{key}' parse failed: {ex.Message}");
            return ModelParse.Failed;
        }

        // A sprite under a name that does not end in ".spr" (Xonotic's own are ".spr32", and DarkPlaces picks
        // the loader by the file's first bytes, not its name). Under DarkPlacesRules BuildSpriteFactory parses
        // SpriteData off-thread and defers SpriteBuilder.Share (GPU texture upload) until first instantiate.
        if (magic.StartsWith("IDSP", StringComparison.Ordinal) || magic.StartsWith("IDS2", StringComparison.Ordinal))
        {
            if (offThread && !_assets.DarkPlacesRules)
                return null;    // non-DP path creates textures inline
            Func<Node3D?>? sprite = BuildSpriteFactory(key);
            return sprite is null ? ModelParse.Failed : new ModelParse(sprite, Array.Empty<string>());
        }

        // ── Not-yet-implemented importers: MD2 / ZYM / PSK  (TODO T72 — NOT a deliberate cut) ──────────
        // Darkplaces dispatches model loads by leading magic (model_shared.c:45-65): "IDPO"→MDL, "IDP2"→MD2,
        // "ZYMOTICMODEL"→ZYM, "ACTRHEAD"→PSK, plus "IDP3"→MD3 / "INTERQUAKEMODEL"→IQM / "DARKPLACESMODEL"→DPM.
        // This port implements IQM, DPM, MD3 and MDL (the clause above; MdlReader/MdlBuilder, added 2026-07 —
        // casing_shell/casing_steel/gibs-chunk are genuine Quake1 MDLs that used to spam "not a known model"
        // every boot). MD2/ZYM/PSK are simply NOT PORTED YET (tracked as TODO T72); a file in one of them falls
        // through to the null+log below and the caller's placeholder. Content impact:
        //   • ZYM ("ZYMOTICMODEL", DP Mod_ZYMOTICMODEL_Load): 2 real map props (models/pomp/pomp.zym,
        //     models/train.zym in xonotic-maps.pk3dir) render as placeholders until a reader lands.
        //   • MD2 ("IDP2", Mod_IDP2_Load) / PSK ("ACTRHEAD", Mod_PSKMODEL_Load): no shipped Base content today —
        //     mod / custom-map compat only.
        // Implement any of them by mirroring the MDL importer (src/VortexArena.Formats/Mdl + models/MdlBuilder).
        GD.PrintErr($"[AssetLoader] '{key}' is not a known model (magic \"{Printable(magic)}\").");
        return ModelParse.Failed;
    }

    /// <summary>The material names an IQM build will resolve, post skin-remap and with <c>nodraw</c> meshes
    /// dropped — <see cref="IqmBuilder.EffectiveMaterialName"/> over every mesh. Mirrors
    /// <see cref="EffectiveMaterials(SkeletalModelParse)"/>, which does the same for an already-parsed
    /// skeletal bundle.</summary>
    private static List<string> IqmEffectiveMaterials(IqmData iqm, SkinFile? skin)
    {
        var mats = new List<string>(4);
        foreach (VortexArena.Formats.Iqm.IqmMesh sub in iqm.Meshes)
        {
            string? name = IqmBuilder.EffectiveMaterialName(sub, skin, out _);
            if (name is not null && !mats.Contains(name))
                mats.Add(name);
        }
        return mats;
    }

    /// <summary>
    /// Load + parse a player model's <c>_N.txt</c> model-info sidecar (e.g. <c>erebus.iqm_0.txt</c>): the
    /// per-skin skeletal parameters (bone_upperbody / bone_aim* / fixbone) the upper/lower split + aim need.
    /// Returns null when the model has no such sidecar.
    /// </summary>
    public ModelInfo? LoadModelInfo(string vpath, int skinIndex = 0)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0) return null;
        string sidecar = $"{key}_{skinIndex}.txt";
        // Alternate skins share the same rig unless they provide their own overrides.
        if (skinIndex != 0 && !_vfs.Exists(sidecar))
            sidecar = $"{key}_0.txt";
        if (!_vfs.Exists(sidecar)) return null;
        try { return ModelInfoParser.Parse(_vfs.ReadText(sidecar)); }
        catch (Exception ex) { GD.PrintErr($"[AssetLoader] modelinfo '{sidecar}' failed: {ex.Message}"); return null; }
    }

    /// <summary>
    /// The pieces a <c>PlayerModel</c> needs to drive a skeletal IQM at runtime: the parsed
    /// <see cref="IqmData"/> (bones + per-frame poses), a freshly built Godot scene root
    /// (<see cref="Skeleton3D"/> + skinned mesh + <see cref="AnimationPlayer"/>), the animation clip ranges,
    /// and the model-info skeletal parameters.
    /// </summary>
    public sealed record SkeletalModelParts(
        IqmData Iqm, Node3D Root, IReadOnlyList<FrameGroup>? Groups, ModelInfo? Info);

    /// <summary>
    /// Load a skeletal (IQM) model and its sidecars for runtime CPU posing (the player upper/lower split +
    /// aim). Returns null for a missing file or a non-IQM model (only IQM carries the skeleton + per-frame
    /// poses Xonotic players animate with). The caller wraps the result in a <c>PlayerModel</c>.
    /// </summary>
    public SkeletalModelParts? LoadSkeletalModel(string vpath, int skinIndex = 0)
    {
        SkeletalModelParse? parse = ParseSkeletalModel(vpath, skinIndex);
        return parse is null ? null : BuildSkeletalModel(parse);
    }

    /// <summary>The off-thread product of <see cref="ParseSkeletalModel"/>: the parsed IQM + its sidecars
    /// (pure data) plus the pre-built <see cref="AnimationLibrary"/> (§12.3-1 — a Resource built on the worker
    /// and handed to the main thread once, the supported Godot threading pattern; ~130 ms of track-key work a
    /// player-model build no longer pays on the main thread). <see cref="BuildSkeletalModel"/> turns it into
    /// the scene parts on the main thread. This is the parse/build split the background asset streamer drives.</summary>

    /// The built ArrayMesh + Skin are a pure function of it, so <see cref="BuildSkeletalModel"/> uses it to
    /// share one pair across every wearer (see <see cref="IqmBuilder.SharedSkinnedGeometry"/>).</param>
    /// <param name="GeometryKey">Identity of the geometry this parse builds — "&lt;normalized vpath&gt;#&lt;skin&gt;".
    /// The built ArrayMesh + Skin are a pure function of it, so <see cref="BuildSkeletalModel"/> uses it to
    /// share one pair across every wearer (see <see cref="IqmBuilder.SharedSkinnedGeometry"/>).</param>
    public sealed record SkeletalModelParse(
        IqmData Iqm, IReadOnlyList<FrameGroup>? Groups, ModelInfo? Info, SkinFile? Skin,
        AnimationLibrary? Anims = null, string? DefaultClip = null, string GeometryKey = "",
        IqmBuilder.PreparedSurface[]? PreparedSurfaces = null,
        IqmBuilder.PreparedSurface[][]? PreparedCoarser = null,
        Engine.Rendering.GorePartMesh[]? PreparedSevered = null);

    /// <summary>
    /// OFF-THREAD phase of a skeletal-model load (S1): read + parse the IQM and its <c>_N.txt</c>/skin/frame-group
    /// sidecars (pure C# over thread-safe VFS reads), then pre-build the animation library (worker-safe, see
    /// <see cref="IqmBuilder.BuildAnimationLibrary"/>). Returns null for a missing or non-IQM model. Pair with
    /// <see cref="BuildSkeletalModel"/> on the main thread.
    /// </summary>
    public SkeletalModelParse? ParseSkeletalModel(string vpath, int skinIndex = 0)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0) return null;

        // (hitch-fix) Cache hit: reuse the shared parsed IqmData + AnimationLibrary (the expensive ~360 ms /
        // ~96 MB build); only the per-skin sidecars (Info, Skin) are loaded fresh. This is what collapses the
        // bot-spawn storm — N bots on one model now pay the build ONCE, not N times.
        ModelCaches generation = _assetGeneration;
        string geomKey = $"{key}#{skinIndex}";
        lock (_skeletalCacheGate)
        {
            if (_skeletalParseCache.TryGetValue(key, out var hit))
            {
                Prof.Event($"anim cache HIT {key}");
                var skinData = generation.Skins.GetOrAdd(geomKey, _ => PrepareSkin(key, vpath, skinIndex, hit.Iqm));
                return new SkeletalModelParse(hit.Iqm, hit.Groups, skinData.Info,
                    skinData.Skin, hit.Anims, hit.DefaultClip, geomKey, skinData.Prepared, skinData.Coarser, skinData.Severed);
            }
        }

        ReadOnlySpan<byte> bytes;
        try { bytes = ReadModelBytes(key); }
        catch (Exception ex) { GD.PrintErr($"[AssetLoader] skeletal model '{key}' read failed: {ex.Message}"); return null; }

        if (!ReadMagic(bytes).StartsWith(MagicIqm, StringComparison.Ordinal))
            return null;
        try
        {
            IqmData iqm = IqmReader.Read(bytes);
            IReadOnlyList<FrameGroup>? groups = LoadFrameGroups(key);
            // Every consumer of ParseSkeletalModel/BuildSkeletalModel wraps the root in PlayerModel, which
            // immediately stops AnimationPlayer and drives every bone per-frame on CPU via PlayerSkeleton
            // from IqmData.Frames. Skipping the unused Godot AnimationLibrary saves ~100-360 ms and ~50-100 MB
            // per player model with zero visual or gameplay difference.
            AnimationLibrary? anims = null;
            string? defaultClip = null;

            // Publish to the cache (double-build race is harmless — last writer wins, all readers get a valid
            // shared entry). Parse happened OUTSIDE the lock so it never blocks other models' parses.
            lock (_skeletalCacheGate)
            {
                if (generation != _assetGeneration) return null;
                if (_skeletalParseCache.TryGetValue(key, out var raced))
                    (iqm, groups, anims, defaultClip) = (raced.Iqm, raced.Groups, raced.Anims, raced.DefaultClip);
                else
                    _skeletalParseCache[key] = (iqm, groups, anims, defaultClip);
            }
            Prof.Event($"anim cache MISS {key}");
            // A fresh parse is expected under the loading screen and from the warm passes; anywhere else it is
            // the mid-match model-build stall class (perf 2026-08-02: the deterministic ~600-860 ms t≈23 hitch).
            // Print who missed on which loader so a cold-cache anomaly names itself in the session stdout.
            GD.Print($"[AssetLoader] skeletal parse MISS '{key}' ({DescribeSkeletalParseCache()})");
            var loadedSkinData = generation.Skins.GetOrAdd(geomKey, _ => PrepareSkin(key, vpath, skinIndex, iqm));
            return new SkeletalModelParse(iqm, groups, loadedSkinData.Info, loadedSkinData.Skin,
                anims, defaultClip, geomKey, loadedSkinData.Prepared, loadedSkinData.Coarser,
                loadedSkinData.Severed);
        }
        catch (Exception ex) { GD.PrintErr($"[AssetLoader] skeletal model '{key}' parse failed: {ex.Message}"); return null; }
    }

    /// <summary>Off-thread-safe: the surfaces of a model in one of its skins, those of its simpler versions included.</summary>
    private (SkinFile? Skin, ModelInfo? Info, IqmBuilder.PreparedSurface[]? Prepared, IqmBuilder.PreparedSurface[][]? Coarser,
        Engine.Rendering.GorePartMesh[]? Severed)
        PrepareSkin(string key, string vpath, int skinIndex, IqmData iqm)
    {
        SkinFile? skin = _assets.LoadModelSkin(key, skinIndex);
        IqmBuilder.PreparedSurface[] full = IqmBuilder.PrepareMesh(iqm, skin);
        IqmBuilder.PreparedSurface[][]? coarser = PrepareCoarser(key, iqm, full);
        // Limbs in flight are small and quick, so the first simpler version is plenty where there is one.
        Engine.Rendering.GorePartMesh[]? severed = null;
        if (key.StartsWith("models/player/", StringComparison.Ordinal))
        {
            try { severed = IqmBuilder.PrepareSevered(iqm, coarser?[0] ?? full); }
            catch (Exception ex) { GD.PrintErr($"[AssetLoader] '{key}' cannot be cut up, stock gibs are used: {ex.Message}"); }
        }
        return (skin, LoadModelInfo(vpath, skinIndex), full, coarser, severed);
    }

    /// <summary>
    /// The simpler versions that lie beside a player model (<c>_lod1</c>, <c>_lod2</c>), stock or Player Forge, which
    /// <see cref="PlayerModel.SetDetail"/> shows from further away. They take the surfaces of the full model in its
    /// order, with the materials its skin gives them. One that does not fit its skeleton or lacks a material is
    /// ignored, with everything after it.
    /// </summary>
    private IqmBuilder.PreparedSurface[][]? PrepareCoarser(string key, IqmData full, IqmBuilder.PreparedSurface[] surfaces)
    {
        // Mega Erebus is grey on one half and white on the other, and its simpler versions mix the halves up: the
        // belly would change colour at the switch.
        if (!key.StartsWith("models/player/", StringComparison.Ordinal) || key == "models/player/megaerebus.iqm")
            return null;
        string[] materials = Array.ConvertAll(surfaces, s => s.OriginalMaterial);
        var all = new List<IqmBuilder.PreparedSurface[]>(2);
        for (int lod = 1; lod <= 2; lod++)
        {
            string name = Engine.Simulation.CsqcModelLod.LodModelName(key, lod);
            if (!_vfs.Exists(name))
                break;
            try
            {
                IqmData iqm = IqmReader.Read(ReadModelBytes(name), frames: false);
                if (!IqmVariant.SameSkeleton(full, iqm))
                    break;
                IqmBuilder.PreparedSurface[] own = IqmBuilder.PrepareMesh(iqm, skin: null);
                if (IqmVariant.MatchMaterials(materials, Array.ConvertAll(own, s => s.OriginalMaterial)) is not { } order)
                    break;
                all.Add(surfaces.Select((s, i) => own[order[i]] with
                {
                    MaterialName = s.MaterialName, Remapped = s.Remapped, SurfaceName = s.SurfaceName,
                }).ToArray());
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[AssetLoader] '{name}' unusable, the full model is drawn instead: {ex.Message}");
                break;
            }
        }
        return all.Count > 0 ? all.ToArray() : null;
    }

    /// <summary>Whether this model has been read and is ready to be built.</summary>
    public bool HasSkeletalParse(string vpath)
    {
        if (string.IsNullOrEmpty(vpath)) return false;
        string key = AssetPaths.Normalize(vpath);
        lock (_skeletalCacheGate)
            return _skeletalParseCache.ContainsKey(key);
    }

    /// <summary>Debug: identify this loader instance + the skeletal parse cache's current contents, for the
    /// cold-cache forensics print (a mid-match parse MISS names the loader and what it believed was cached).</summary>
    public string DescribeSkeletalParseCache()
    {
        lock (_skeletalCacheGate)
            return $"loader#{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this):x} "
                + $"cache n={_skeletalParseCache.Count}: [{string.Join(", ", _skeletalParseCache.Keys)}]";
    }

    /// <summary>
    /// The material names a parsed model's build will resolve (post skin-remap, nodraw meshes skipped) —
    /// the work-list for the staged texture predecode/upload jobs (§12.3-1). Off-thread-safe (pure data).
    /// </summary>
    public static List<string> EffectiveMaterials(SkeletalModelParse parse)
    {
        var mats = new List<string>(4);
        foreach (VortexArena.Formats.Iqm.IqmMesh sub in parse.Iqm.Meshes)
        {
            string? name = IqmBuilder.EffectiveMaterialName(sub, parse.Skin, out _);
            if (name is not null && !mats.Contains(name))
                mats.Add(name);
        }
        return mats;
    }

    // Main thread only. A live mesh already owns its surface materials. Match IqmBuilder's
    // validity check so disposed entries and different skins still go through staging.
    internal bool HasSkeletalMesh(SkeletalModelParse parse) =>
        parse.GeometryKey.Length != 0 && _skeletalGeometryCache.TryGetValue(parse.GeometryKey, out var shared)
        && shared.Mesh is { } mesh && GodotObject.IsInstanceValid(mesh);

    /// <summary>
    /// MAIN-THREAD phase of a skeletal-model load (S1): turn an off-thread <see cref="ParseSkeletalModel"/> bundle
    /// into the Godot scene parts (<see cref="IqmBuilder.Build"/> creates the Skeleton3D + skinned mesh +
    /// materials, which is RenderingServer-backed and must stay on the main thread). The animation library
    /// arrives pre-built from the parse.
    /// </summary>
    public SkeletalModelParts? BuildSkeletalModel(SkeletalModelParse parse)
    {
        if (parse is null) return null;
        try
        {
            // Share the built ArrayMesh + Skin across every wearer of this (model, skin) — the first build
            // fills the entry, the rest bind it. An empty key (a caller that predates GeometryKey) opts out
            // and gets the old per-instance build.
            IqmBuilder.SharedSkinnedGeometry? shared = null;
            if (parse.GeometryKey.Length != 0)
            {
                if (!_skeletalGeometryCache.TryGetValue(parse.GeometryKey, out shared))
                {
                    shared = new IqmBuilder.SharedSkinnedGeometry
                    {
                        PreparedSurfaces = parse.PreparedSurfaces,
                        PreparedCoarser = parse.PreparedCoarser,
                        PreparedSevered = parse.PreparedSevered,
                    };
                    _skeletalGeometryCache[parse.GeometryKey] = shared;
                }
                else if (shared.Mesh is null && shared.PreparedSurfaces is null)
                {
                    shared.PreparedSurfaces = parse.PreparedSurfaces;
                    shared.PreparedCoarser = parse.PreparedCoarser;
                    shared.PreparedSevered = parse.PreparedSevered;
                }
            }

            Node3D root = IqmBuilder.Build(parse.Iqm, _assets, parse.Groups, parse.Skin,
                parse.Anims, parse.DefaultClip, shared, skipAnimations: parse.Anims is null);
            // Once the shared GPU ArrayMesh is cached in _skeletalGeometryCache, drop the CPU staging
            // PreparedSurface[] arrays from _assetGeneration.Skins so they are not pinned in Gen-2 for the match.
            var skinCache = _assetGeneration.Skins;
            if (shared is { Mesh: not null } && parse.GeometryKey.Length != 0
                && skinCache.TryGetValue(parse.GeometryKey, out var cachedSkin)
                && cachedSkin.Prepared is not null)
            {
                skinCache[parse.GeometryKey] = (cachedSkin.Skin, cachedSkin.Info, null, null, null);
            }
            return new SkeletalModelParts(parse.Iqm, root, parse.Groups, parse.Info);
        }
        catch (Exception ex) { GD.PrintErr($"[AssetLoader] skeletal model build failed: {ex.Message}"); return null; }
    }

    // =============================================================================================
    //  Maps
    // =============================================================================================

    /// <summary>
    /// Load a BSP map from the VFS into Godot render geometry. Reads the bytes, parses with
    /// <see cref="BspReader"/>, and builds the textured mesh via <see cref="MapLoader.BuildMap"/> (which
    /// resolves materials through the shared <see cref="AssetSystem"/>). Returns the map root node or null.
    /// Use <see cref="ReadBsp"/> + <see cref="MapLoader.BuildCollision"/> for the matching collision world
    /// (parse once, build both render geometry and collision).
    /// </summary>
    public Node3D? LoadMap(string vpath)
    {
        BspData? bsp = ReadBsp(vpath);
        if (bsp is null)
            return null;
        try
        {
            // Pass the vpath so external lightmaps (maps/<name>/lm_NNNN.jpg) resolve — stock Xonotic maps
            // carry no internal lightmap lump, so without a name the world renders with no baked lighting.
            return MapLoader.BuildMap(bsp, _assets, vpath);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] map '{vpath}' build failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Parse a BSP from the VFS and return its raw <see cref="BspData"/> (so a caller can build both the
    /// render geometry and the collision world from one parse without reading the file twice). Null on miss.
    /// </summary>
    public BspData? ReadBsp(string vpath)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0)
            return null;
        try
        {
            return BspMapSource.Read(_vfs, key);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] map '{key}' read/parse failed: {ex.Message}");
            return null;
        }
    }

    // =============================================================================================
    //  Sprites
    // =============================================================================================

    /// <summary>
    /// Load a Quake-family sprite (spr/sprhl/spr32/sp2) from the VFS into a billboarded Godot node via
    /// <see cref="SpriteBuilder.Build"/>. Returns an independent node (duplicate of the cached template), or
    /// null on miss/parse failure. Dispatch is by the parsed sprite <see cref="SpriteData.Format"/>, not the
    /// file extension (SpriteReader reads the magic).
    /// </summary>
    public Node3D? LoadSprite(string vpath)
    {
        string key = AssetPaths.Normalize(vpath);
        if (key.Length == 0)
            return null;

        if (!_spriteCache.TryGetValue(key, out Func<Node3D?>? factory))
        {
            factory = BuildSpriteFactory(key);
            _spriteCache[key] = factory;
        }
        return factory?.Invoke();
    }

    /// <summary>Read+parse the sprite once; return a factory that builds a fresh node from the cached parse.</summary>
    private Func<Node3D?>? BuildSpriteFactory(string key)
    {
        SpriteData spr;
        try
        {
            spr = SpriteReader.Read(ReadModelBytes(key));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] sprite '{key}' read/parse failed: {ex.Message}");
            return null;
        }
        // DarkPlaces' sprite: turned to the view by its own type, blended by its picture's alpha. It turns
        // itself in the native game; a legacy session places it and picks the frame (GodotLegacyPresentation).
        // The earlier native look (r_darkplaces_colour 0) keeps the self-animating billboard.
        if (_assets.DarkPlacesRules)
        {
            SpriteShared? shared = null;
            return () =>
            {
                if (shared is null)
                {
                    shared = SpriteBuilder.Share(spr, _assets, key, QuakePalette);
                    _spriteShared.Add(shared);
                }
                return SpriteBuilder.BuildModel(shared);
            };
        }
        return () => SpriteBuilder.Build(spr, _assets, key, QuakePalette);
    }

    // =============================================================================================
    //  Textures / materials  (delegate to AssetSystem)
    // =============================================================================================

    /// <summary>Resolve a texture base name (extension-agnostic) to a Godot <see cref="Texture2D"/>, or null.</summary>
    public Texture2D? LoadTexture(string name)
    {
        try
        {
            return _assets.LoadTexture(name);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] texture '{name}' failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Resolve a Q3/DP shader name to a Godot <see cref="Material"/> through the shared compiler.</summary>
    public Material ResolveMaterial(string shaderName) => _assets.ResolveMaterial(shaderName);

    /// <summary>Resolve a material for MODEL geometry (see <see cref="AssetSystem.ResolveModelMaterial"/>):
    /// the plain-texture fallback compiles to the grid-lightable skin shader instead of a StandardMaterial3D.</summary>
    public Material ResolveModelMaterial(string shaderName) => _assets.ResolveModelMaterial(shaderName);

    /// <summary>Get a UI/HUD font by logical name (e.g. "xolonium"), loaded from the font packs. Null on miss.</summary>
    public FontFile? GetFont(string name) => _fonts.GetFont(name);

    // =============================================================================================
    //  Sounds  (VFS → Godot AudioStream)
    // =============================================================================================

    /// <summary>
    /// Resolve a QC sound sample (e.g. <c>"weapons/rocket_impact"</c>, with or without a leading
    /// <c>sound/</c> and with or without an extension) to a decoded Godot <see cref="AudioStream"/> read
    /// from the mounted VFS — the audio equivalent of <see cref="LoadTexture"/>. Reproduces Darkplaces'
    /// <c>S_PrecacheSound</c> path search: the bare sample is rooted under <c>sound/</c> and probed as
    /// <c>.ogg</c> then <c>.wav</c>. Returns a cached stream (shared, immutable) or <c>null</c> when the
    /// sample resolves to no file / fails to decode, so callers can fall back or stay silent.
    /// </summary>
    public AudioStream? LoadSound(string sample) => LoadSound(sample, exactPath: false);

    /// <summary>Load a resolved VFS sound path, preserving the caller's choice of format.</summary>
    public AudioStream? LoadSoundFile(string path) => LoadSound(path, exactPath: true);

    private AudioStream? LoadSound(string sample, bool exactPath)
    {
        if (string.IsNullOrWhiteSpace(sample))
            return null;

        string path = AssetPaths.Normalize(sample);
        if (path.Length == 0)
            return null;

        ModelCaches generation = _assetGeneration;
        var cacheKey = (path, exactPath);
        lock (_soundCacheGate)
            if (_soundCache.TryGetValue(cacheKey, out AudioStream? cached))
                return cached;

        AudioStream? stream = null;
        string? vpath = exactPath ? (_vfs.Exists(path) ? path : null) : ResolveSoundVpath(path);
        if (vpath is not null)
        {
            try
            {
                // Built outside the lock so a slow read never blocks another sample's lookup.
                stream = BuildAudioStream(_vfs.ReadBytes(vpath), vpath);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[AssetLoader] sound '{vpath}' load failed: {ex.Message}");
            }
        }

        lock (_soundCacheGate)
        {
            // Re-check before publishing. Two threads can be inside BuildAudioStream for one sample at once —
            // the menu warm holds the whole registry on a worker while the menu itself plays UI samples on the
            // main thread — and without this the loser's AudioStream is returned to its caller while a
            // different instance sits in the cache, which is the same split-identity bug the material cache
            // had. Publishing the first winner keeps one instance per sample.
            if (_soundCache.TryGetValue(cacheKey, out AudioStream? raced))
                return raced;
            if (generation == _assetGeneration) _soundCache[cacheKey] = stream; // cache misses too, to avoid re-probing a known-absent sample
        }
        return stream;
    }

    /// <summary>
    /// OFF-THREAD-SAFE: resolve, read and build one sample into the shared sound cache from a
    /// <c>BackgroundAssetStreamer</c> worker, so the menu warm can hold the whole registered sound set without
    /// costing a menu frame.
    ///
    /// <para>Safer off-thread than the texture/material warm it sits beside: <see cref="BuildAudioStream"/> is
    /// <c>AudioStreamOggVorbis.LoadFromBuffer</c> (or a pure-C# WAV decode), which parses the container into a
    /// plain Resource and touches neither the RenderingServer nor the scene tree. PCM decoding happens later,
    /// on playback, inside the audio server.</para>
    ///
    /// <para>Best-effort like the rest of the warm — an exception is swallowed with a note and the sample is
    /// simply loaded normally when something first plays it.</para>
    /// </summary>
    public void WarmSoundOffThread(string sample)
    {
        try { LoadSound(sample); }
        catch (Exception ex)
        {
            GD.Print($"[AssetLoader] off-thread warm of sound '{sample}' failed ({ex.Message}); " +
                     "it will load normally on first play.");
        }
    }

    /// <summary>The ordered VFS vpaths a sample is probed at: under <c>sound/</c> (DP convention) and verbatim,
    /// each as <c>.ogg</c> then <c>.wav</c>. Returns the first that exists, or null.</summary>
    private string? ResolveSoundVpath(string normalizedSample)
    {
        // Strip a trailing audio extension to get the stem, then re-probe both extensions.
        string stem = normalizedSample;
        string ext = AssetPaths.GetExtension(stem);
        if (ext is "ogg" or "wav")
            stem = AssetPaths.StripExtension(stem);

        // Root under sound/ unless the caller already did (some QC samples are pre-rooted).
        string underSound = stem.StartsWith("sound/", StringComparison.Ordinal) ? stem : "sound/" + stem;

        string bare = underSound["sound/".Length..];
        string[] candidates = [underSound + ".ogg", underSound + ".wav", bare + ".ogg", bare + ".wav"];
        foreach (string candidate in candidates)
            if (_vfs.BaseExists(candidate)) return candidate;
        foreach (string candidate in candidates)
            if (_vfs.IsModPackFile(candidate)) return candidate;
        return null;
    }

    /// <summary>
    /// Decode raw audio bytes into a Godot <see cref="AudioStream"/>: <c>.ogg</c> via
    /// <see cref="AudioStreamOggVorbis.LoadFromBuffer"/>, <c>.wav</c> via a minimal RIFF/PCM parse into an
    /// <see cref="AudioStreamWav"/> (8/16-bit, mono/stereo — the formats Xonotic ships). Null on unsupported.
    /// </summary>
    private static readonly object _oggGate = new();

    private static AudioStream? BuildAudioStream(byte[] bytes, string vpath)
    {
        string ext = AssetPaths.GetExtension(vpath);
        switch (ext)
        {
            case "ogg":
                lock (_oggGate)
                    return AudioStreamOggVorbis.LoadFromBuffer(bytes);
            case "wav":
                return DecodeWav(bytes);
            default:
                return null;
        }
    }

    /// <summary>Minimal canonical-WAV (RIFF/PCM) → <see cref="AudioStreamWav"/>: reads the <c>fmt </c> and
    /// <c>data</c> chunks, supporting 8-bit (unsigned→signed) and 16-bit LE PCM, mono or stereo.</summary>
    private static AudioStreamWav? DecodeWav(byte[] b)
    {
        if (b.Length < 12 ||
            b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F' ||
            b[8] != 'W' || b[9] != 'A' || b[10] != 'V' || b[11] != 'E')
            return null;

        int channels = 0, sampleRate = 0, bits = 0;
        byte[]? data = null;

        int pos = 12;
        while (pos + 8 <= b.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            int size = BitConverter.ToInt32(b, pos + 4);
            int body = pos + 8;
            if (size < 0 || body + size > b.Length)
                size = b.Length - body; // tolerate a truncated/over-stated size

            if (id == "fmt " && body + 16 <= b.Length)
            {
                channels = BitConverter.ToUInt16(b, body + 2);
                sampleRate = BitConverter.ToInt32(b, body + 4);
                bits = BitConverter.ToUInt16(b, body + 14);
            }
            else if (id == "data")
            {
                data = new byte[size];
                Array.Copy(b, body, data, 0, size);
            }
            pos = body + size + (size & 1); // chunks are word-aligned
        }

        if (data is null || channels is < 1 or > 2 || sampleRate <= 0)
            return null;

        var wav = new AudioStreamWav { MixRate = sampleRate, Stereo = channels == 2 };
        if (bits == 16)
        {
            wav.Format = AudioStreamWav.FormatEnum.Format16Bits;
            wav.Data = data;
        }
        else if (bits == 8)
        {
            // WAV 8-bit is unsigned; Godot's Format8Bits expects signed — rebias by 128.
            var signed = new byte[data.Length];
            for (int i = 0; i < data.Length; i++)
                signed[i] = (byte)(data[i] - 128);
            wav.Format = AudioStreamWav.FormatEnum.Format8Bits;
            wav.Data = signed;
        }
        else
        {
            return null; // 24/32-bit PCM not used by Xonotic SFX
        }
        return wav;
    }

    // =============================================================================================
    //  Sidecars
    // =============================================================================================

    /// <summary>
    /// Load and parse the model's <c>.framegroups</c> sidecar (e.g. <c>player.iqm.framegroups</c>): the named
    /// animation ranges that carve the model's flat pose stack into clips. Returns null when there is no
    /// sidecar (the builder then uses the model's own anims / a single default clip). Weapon hand rigs
    /// (<c>models/weapons/h_*</c>) get Base's slot-index clip names stamped onto their nameless groups
    /// (all.qc:373-376: 0=fire, 1=fire2, 2=idle, 3=reload) so the ViewModel's idle/fire/reload lookups —
    /// and the builders' idle autoplay — address the ranges Base plays by index.
    /// </summary>
    private List<FrameGroup>? LoadFrameGroups(string modelKey)
    {
        // DP convention: "<modelname>.framegroups" sits next to the model (full filename + suffix).
        string sidecar = modelKey + ".framegroups";
        if (!_vfs.Exists(sidecar))
            return null;
        try
        {
            return WeaponRigAnims.NameGroups(modelKey, FrameGroups.Parse(_vfs.ReadText(sidecar)));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AssetLoader] framegroups '{sidecar}' failed: {ex.Message}");
            return null;
        }
    }


    // =============================================================================================
    //  Enumeration helpers (used by the offline converter)
    // =============================================================================================

    /// <summary>Enumerate every model vpath under <c>models/</c> (by extension: iqm/dpm/md3).</summary>
    public IEnumerable<string> EnumerateModels()
    {
        foreach (string p in _vfs.Find("models/", "iqm")) yield return p;
        foreach (string p in _vfs.Find("models/", "dpm")) yield return p;
        foreach (string p in _vfs.Find("models/", "md3")) yield return p;
    }

    /// <summary>Enumerate every map vpath under <c>maps/</c> (.bsp).</summary>
    public IEnumerable<string> EnumerateMaps() => _vfs.Find("maps/", "bsp");

    /// <summary>Enumerate every sprite vpath (spr/spr32/sp2) anywhere in the mounts.</summary>
    public IEnumerable<string> EnumerateSprites()
    {
        foreach (string p in _vfs.Find("", "spr")) yield return p;
        foreach (string p in _vfs.Find("", "spr32")) yield return p;
        foreach (string p in _vfs.Find("", "sp2")) yield return p;
    }

    // =============================================================================================
    //  Low-level
    // =============================================================================================

    /// <summary>Read up to the first 16 bytes as an ASCII tag (trimming at the first NUL) for magic dispatch.</summary>
    private static string ReadMagic(ReadOnlySpan<byte> data)
    {
        int n = Math.Min(16, data.Length);
        int end = 0;
        while (end < n && data[end] != 0)
            end++;
        return System.Text.Encoding.ASCII.GetString(data.Slice(0, end));
    }

    private static string Printable(string magic)
    {
        var sb = new System.Text.StringBuilder(magic.Length);
        foreach (char c in magic)
            sb.Append(c >= 32 && c < 127 ? c : '?');
        return sb.ToString();
    }
}
