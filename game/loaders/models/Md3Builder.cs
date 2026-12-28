using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Md3;
using VortexArena.Formats.Sidecars;

namespace VortexArena.Game.Loaders.Models;

/// <summary>
/// Turns a parsed <see cref="Md3Data"/> (the Godot-free id Tech 3 MD3 importer output) into a Godot
/// scene node. MD3 is a <b>vertex-morph</b> format (no skeleton — contrast <see cref="DpmBuilder"/>):
/// geometry is a stack of per-frame vertex positions and "animation" is selecting/blending two frames.
///
/// <para>The returned root is an <see cref="Md3Morph"/> node that:</para>
/// <list type="bullet">
///   <item>Holds a <see cref="MeshInstance3D"/> built from a chosen frame (default 0); each MD3 surface is
///     one <see cref="ArrayMesh"/> surface with its material resolved through the skin remap.</item>
///   <item>Exposes <see cref="Md3Morph.SetFrame"/> / <see cref="Md3Morph.LerpFrames"/> to rebuild the mesh
///     by linearly interpolating vertex positions/normals between two frames (DarkPlaces R_AliasLerpVerts),
///     and a small clip table (from <c>.framegroups</c>) for range playback.</item>
///   <item>Mounts each MD3 <see cref="Md3Tag"/> as a <see cref="Marker3D"/> attachment socket
///     (<c>tag_weapon</c>, <c>tag_shot</c>, …), honouring <see cref="SkinFile.TagAliases"/> /
///     <see cref="SkinFile.TagOrder"/>, and re-poses them as frames change. <see cref="Md3Morph.GetTag"/>
///     returns a tag's <see cref="Transform3D"/> for any frame.</item>
/// </list>
///
/// All positions/normals/axes convert Quake (Z-up) -> Godot (Y-up) at the boundary via <see cref="Coords"/>.
/// </summary>
public static class Md3Builder
{
    /// <summary>
    /// Build a morphing, tagged MD3 model node.
    /// </summary>
    /// <param name="md3">Parsed MD3 data.</param>
    /// <param name="assets">Material facade; surface materials resolve through <see cref="AssetSystem.ResolveMaterial"/>.</param>
    /// <param name="skin">
    /// Optional <c>.skin</c> sidecar. <see cref="SkinFile.MeshToTexture"/> overrides per-surface materials
    /// (and <c>nodraw</c> hides surfaces); <see cref="SkinFile.TagOrder"/> renames tag sockets positionally.
    /// </param>
    /// <param name="framegroups">Optional clip ranges from a <c>.framegroups</c> sidecar (else one full-range clip).</param>
    /// <returns>An <see cref="Md3Morph"/> (a <see cref="Node3D"/>) ready to add to the scene.</returns>
    /// <summary>
    /// Pre-packed pure-C# frame-0 surface buffers computed off-thread in <see cref="PrepareFrame0"/>, plus the
    /// shared GPU <see cref="ArrayMesh"/> populated on the first main-thread build (marked shared via
    /// <see cref="IqmBuilder.MarkShared"/> so individual instance teardowns never dispose it).
    /// </summary>
    public sealed class SharedFrame0Geometry
    {
        public PreparedSurface[]? Surfaces;
        public ArrayMesh? Mesh;
    }

    public readonly record struct PreparedSurface(
        int SurfaceIndex,
        Vector3[] Positions,
        Vector3[] Normals,
        Vector2[] Uvs,
        int[] Indices,
        float[]? Custom0,
        float[]? Custom1,
        Mesh.ArrayFormat Flags);

    /// <summary>OFF-THREAD-SAFE: precompute frame 0's Godot-space positions, normals, UVs, indices, and
    /// autosprite custom attributes for every visible surface of <paramref name="md3"/>.</summary>
    public static PreparedSurface[] PrepareFrame0(Md3Data md3, AssetSystem? assets, SkinFile? skin = null)
    {
        var list = new List<PreparedSurface>(md3.Surfaces.Length);
        for (int si = 0; si < md3.Surfaces.Length; si++)
        {
            Md3Surface surface = md3.Surfaces[si];
            string shader = surface.Shaders.Length > 0 ? surface.Shaders[0] : surface.Name;
            if (skin is not null && skin.MeshToTexture.TryGetValue(surface.Name, out string? remap))
            {
                if (SkinFile.IsNoDraw(remap))
                    continue;
                if (!string.IsNullOrEmpty(remap))
                    shader = remap;
            }
            int vcount = surface.VertexCount;
            if (vcount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0)
                continue;
            Md3Vertex[] va = surface.FrameVertices[0];
            if (va.Length < vcount)
                continue;

            bool? autospriteAxial = null;
            if (assets is not null && (vcount & 3) == 0
                && assets.GetShader(shader) is { } def
                && ShaderCompiler.AutospriteAxial(def) is bool axial)
            {
                autospriteAxial = axial;
            }

            var positions = new Vector3[vcount];
            var normals = new Vector3[vcount];
            var uvs = new Vector2[vcount];
            System.Numerics.Vector3[]? qpos = autospriteAxial.HasValue ? new System.Numerics.Vector3[vcount] : null;

            for (int v = 0; v < vcount; v++)
            {
                System.Numerics.Vector3 p = va[v].Position;
                System.Numerics.Vector3 nrm = va[v].Normal;
                if (qpos is not null)
                    qpos[v] = p;
                positions[v] = Coords.ToGodot(p);
                Vector3 gn = Coords.ToGodot(nrm);
                normals[v] = gn.LengthSquared() > 1e-8f ? gn.Normalized() : Vector3.Up;
                uvs[v] = v < surface.TexCoords.Length
                    ? new Vector2(surface.TexCoords[v].X, surface.TexCoords[v].Y)
                    : Vector2.Zero;
            }

            var indices = new int[surface.Triangles.Length];
            for (int i = 0; i < surface.Triangles.Length; i++)
            {
                int idx = surface.Triangles[i];
                indices[i] = (idx >= 0 && idx < vcount) ? idx : 0;
            }

            float[]? c0 = null, c1 = null;
            Mesh.ArrayFormat flags = 0;
            if (qpos is not null && Md3Morph.BakeAutospriteCustomsInternal(surface, qpos, autospriteAxial!.Value)
                    is (float[] bc0, float[] bc1))
            {
                c0 = bc0;
                c1 = bc1;
                flags = (Mesh.ArrayFormat)(
                    ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
                    ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift));
            }
            list.Add(new PreparedSurface(si, positions, normals, uvs, indices, c0, c1, flags));
        }
        return list.ToArray();
    }

    public static Node3D Build(
        Md3Data md3,
        AssetSystem assets,
        SkinFile? skin = null,
        IReadOnlyList<FrameGroup>? framegroups = null,
        SharedFrame0Geometry? sharedFrame0 = null)
    {
        ArgumentNullException.ThrowIfNull(md3);
        var morph = new Md3Morph();
        morph.Initialize(md3, assets, skin, framegroups, sharedFrame0);
        return morph;
    }

    /// <summary>
    /// OFF-THREAD-SAFE (pure data): the material names a build of <paramref name="md3"/> will resolve, after
    /// the <c>.skin</c> remap and with <c>nodraw</c> surfaces dropped. Deliberately mirrors
    /// <c>Md3Morph.ResolveSurfaces</c>'s selection so the off-thread texture predecode warms exactly
    /// what the main-thread build then loads — the MD3 counterpart of
    /// <see cref="IqmBuilder.EffectiveMaterialName"/>. (The autosprite variant resolves from the SAME shader
    /// name, so one entry covers both paths.)
    /// </summary>
    public static List<string> EffectiveMaterials(Md3Data md3, SkinFile? skin = null)
    {
        var mats = new List<string>(4);
        if (md3 is null)
            return mats;
        foreach (Md3Surface surface in md3.Surfaces)
        {
            string shader = surface.Shaders.Length > 0 ? surface.Shaders[0] : surface.Name;
            if (skin is not null && skin.MeshToTexture.TryGetValue(surface.Name, out string? remap))
            {
                if (SkinFile.IsNoDraw(remap))
                    continue;                                  // skin hides this surface
                if (!string.IsNullOrEmpty(remap))
                    shader = remap;                            // empty remap means "leave default"
            }
            if (!string.IsNullOrEmpty(shader) && !mats.Contains(shader))
                mats.Add(shader);
        }
        return mats;
    }
}

/// <summary>
/// The runtime node returned by <see cref="Md3Builder.Build"/>. It owns the parsed <see cref="Md3Data"/>,
/// a single <see cref="MeshInstance3D"/> it rebuilds when the displayed frame changes, and the tag sockets.
/// It is buildable standalone (no dependency on the entity-driven client animator); callers either drive it
/// with <see cref="SetFrame"/>/<see cref="LerpFrames"/>/<see cref="Play"/> or query tags via
/// <see cref="GetTag"/>.
/// </summary>
public partial class Md3Morph : Node3D
{
    /// <summary>A named animation = a contiguous MD3 frame range played at a rate, optionally looped.</summary>
    public readonly record struct Clip(string Name, int FirstFrame, int FrameCount, float Fps, bool Loop)
    {
        public int LastFrame => FirstFrame + Math.Max(1, FrameCount) - 1;
    }

    private Md3Data _md3 = null!;
    private AssetSystem? _assets;
    private SkinFile? _skin;
    private MeshInstance3D _mesh = null!;
    private Node3D _tagsRoot = null!;
    private Md3Builder.SharedFrame0Geometry? _sharedFrame0;
    private bool _surfaceOverridesActive;
    private bool _surfacesMerged;

    // GPU vertex-morph bracket cache for animated Md3Morph props (misc_gamemodel like runningmanctf's
    // spinning relic.md3): eliminates 500x/sec ArrayMesh + 64KB vertex-array allocations and per-frame
    // Vulkan buffer churn by caching immutable (frameA, frameB) bracket meshes and updating only morph_amount.
    private sealed class GpuMorphSurface
    {
        public required Md3Surface Surface;
        public required Vector3[] Positions;
        public required Vector3[] Normals;
        public required float[] CustomB0;
        public required float[] CustomB1;
        public required Godot.Collections.Array Arrays;
        public ShaderMaterial? MorphMaterial;
    }
    private sealed class AutospriteMorphSurface
    {
        public required Md3Surface Surface;
        public required Material? Material;
        public required bool Axial;
        public required Vector3[] Positions;
        public required Vector3[] Normals;
        public required System.Numerics.Vector3[] QuakePos;
        public required float[] S;
        public required float[] T;
        public required AutospriteQuads.Quad[] Quads;
        public required float[] Custom0;
        public required float[] Custom1;
        public required Godot.Collections.Array Arrays;
    }

    private bool _gpuMorphChecked;
    private bool _gpuMorphEnabled;
    private List<GpuMorphSurface>? _gpuSurfaces;
    private List<AutospriteMorphSurface>? _gpuAutospriteSurfaces;
    private MeshInstance3D? _autospriteMeshNode;
    private ArrayMesh? _autospriteCpuMesh;
    private bool _autospriteCompanionActive;
    private Aabb _gpuUnionAabb;
    private bool _hasGpuUnionAabb;
    private Aabb _autospriteUnionAabb;
    private bool _hasAutospriteUnionAabb;
    private Dictionary<long, ArrayMesh>? _gpuBracketCache;
    private ArrayMesh? _gpuScratchMesh;
    private int _gpuLastBracketA = int.MinValue;
    private int _gpuLastBracketB = int.MinValue;
    private ArrayMesh? _privateCpuMesh;

    // Resolved per-surface materials (null = hidden via skin nodraw, surface skipped).
    // autospriteAxial: null = ordinary surface; false/true = the shader carries deformVertexes
    // autosprite/autosprite2 and the material is the baked-CUSTOM0/1 deform ShaderMaterial — ApplyFrame
    // must emit the per-quad frames (AutospriteQuads) alongside the geometry.
    private readonly List<(Md3Surface surface, Material? material, bool visible, bool? autospriteAxial)> _surfaces = new();

    // Tag sockets: model tag + its display name (alias-applied) + the live marker node.
    private readonly List<(Md3Tag tag, string displayName, Marker3D marker)> _tags = new();
    // displayName/originalName -> tag, for GetTag lookups by either spelling.
    private readonly Dictionary<string, Md3Tag> _tagByName = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Clip> _clips = new(StringComparer.OrdinalIgnoreCase);
    private Clip _current;
    private bool _hasClip;
    private float _playhead;
    private bool _playing;

    /// <summary>
    /// (perf 2026-08-03) Single writer for <see cref="_playing"/>, so the Godot per-frame callback is only
    /// ENABLED while this model is actually animating. One Md3Morph node exists per .md3 instance loaded
    /// through AssetLoader.LoadModel — items, world weapon models, map props, effect models — so there can
    /// be hundreds alive, and the overwhelming majority are statically posed with _playing false. Each idle
    /// one was still paying the per-node _Process dispatch (two native<->managed crossings per frame) to
    /// reach an immediate `if (!_playing) return`. SetProcess removes the node from the scene tree's
    /// process list entirely, which is the only way to actually stop paying for it.
    /// </summary>
    private void SetPlaying(bool value)
    {
        _playing = value;
        SetProcess(value);
    }

    /// <summary>Global playback speed multiplier for clip playback.</summary>
    [Export] public float TimeScale { get; set; } = 1f;

    /// <summary>The mesh node this morpher rebuilds (exposed so callers can read it / override materials).</summary>
    public MeshInstance3D MeshInstance => _mesh;

    /// <summary>Root holding the tag <see cref="Marker3D"/>s (parent weapons/effects onto the matching child).</summary>
    public Node3D TagsRoot => _tagsRoot;

    /// <summary>Number of morph frames in the model.</summary>
    public int FrameCount => _md3?.FrameCount ?? 0;

    /// <summary>True when the file has at least one surface, not hidden by the skin, with triangles to draw.</summary>
    internal bool HasDrawableSurface => _surfaces.Exists(s =>
        s.visible && s.surface.VertexCount > 0 && s.surface.Triangles.Length > 0 && s.surface.FrameVertices.Length > 0);

    /// <summary>The currently playing clip name, or "" when idle / frame-pinned.</summary>
    public string CurrentClip => _hasClip ? _current.Name : "";

    // ===============================================================================================
    //  Construction
    // ===============================================================================================

    internal void Initialize(Md3Data md3, AssetSystem? assets, SkinFile? skin, IReadOnlyList<FrameGroup>? framegroups,
        Md3Builder.SharedFrame0Geometry? sharedFrame0 = null)
    {
        _md3 = md3 ?? throw new ArgumentNullException(nameof(md3));
        _assets = assets;
        _skin = skin;
        _sharedFrame0 = sharedFrame0;
        Name = string.IsNullOrEmpty(md3.Name) ? "Md3Model" : SanitizeName(md3.Name);

        ResolveSurfaces(skin);

        _mesh = new MeshInstance3D { Name = "Mesh" };
        AddChild(_mesh);

        // Eagerly attach the companion autosprite mesh node for multi-frame mixed models (e.g. relic.md3)
        // BEFORE returning the built node so every caller (ClientWorld, EntityNode, GodotLegacyPresentation)
        // collects both meshes into its initial geometry list and applies alpha/shadow/layer/tint changes
        // uniformly even at a fixed pose.
        if (_md3.FrameCount > 1 && HasAutospriteAndNonAutospriteSurfaces())
        {
            _autospriteMeshNode = new MeshInstance3D
            {
                Name = "AutospriteMesh",
                Visible = false,
            };
            AddChild(_autospriteMeshNode);
        }

        BuildTagSockets(skin);

        RegisterClips(framegroups);

        // Default to the first registered clip if any (idle preferred), else hold frame 0.
        // Play() applies the clip's first frame itself, so frame 0 is only built here on the paths that don't play.
        // A 1-frame model never animates (keep _Process off) but still needs its one frame built: this is the
        // only place its mesh is assigned, and nothing calls SetFrame on most static models.
        if (_md3.FrameCount <= 1)
        {
            SetPlaying(false);
            ApplyFrame(0, 0, 0f);
        }
        else if (_clips.TryGetValue("idle", out Clip idle))
            Play(idle.Name);
        else if (_clips.Count > 0)
        {
            foreach (Clip c in _clips.Values) { Play(c.Name); break; }
        }
        else
        {
            ApplyFrame(0, 0, 0f);
        }
    }

    /// <summary>
    /// Resolve each surface's material once. The shader path is <c>skin.MeshToTexture[surfaceName]</c> when
    /// present (per-mesh override / team skin), else the surface's own first shader name. A <c>nodraw</c>
    /// override marks the surface hidden (skipped from the mesh).
    ///
    /// <para>A quad-shaped surface whose shader carries <c>deformVertexes autosprite</c>/<c>autosprite2</c>
    /// (Base's bolt models — laser/elaser/hlac) takes the dedicated deform material
    /// (<see cref="AssetSystem.ResolveAutospriteMaterial"/>) and is flagged so <see cref="ApplyFrame"/>
    /// bakes the per-quad CUSTOM0/1 frames; anything else keeps the ordinary
    /// <see cref="AssetSystem.ResolveMaterial"/> path (which approximates autosprite with a billboard —
    /// still the behavior for non-quad geometry and BSP surfaces).</para>
    /// </summary>
    private void ResolveSurfaces(SkinFile? skin)
    {
        foreach (Md3Surface surface in _md3.Surfaces)
        {
            string fallback = surface.Shaders.Length > 0 ? surface.Shaders[0] : surface.Name;

            string shader = fallback;
            bool visible = true;
            if (skin is not null && skin.MeshToTexture.TryGetValue(surface.Name, out string? remap))
            {
                if (SkinFile.IsNoDraw(remap))
                    visible = false;
                else if (!string.IsNullOrEmpty(remap))
                    shader = remap;     // empty remap means "leave default", so keep the fallback
            }

            Material? material = null;
            bool? autospriteAxial = null;
            if (visible && _assets is not null)
            {
                ShaderDef? def = _assets.GetShader(shader);
                if (def != null && ShaderCompiler.AutospriteAxial(def) is bool axial
                    && surface.VertexCount > 0 && (surface.VertexCount & 3) == 0)
                {
                    ShaderMaterial? deform = _assets.ResolveAutospriteMaterial(shader);
                    if (deform != null)
                    {
                        material = deform;
                        autospriteAxial = axial;
                    }
                }
                material ??= _assets.ResolveModelMaterial(shader);
            }
            _surfaces.Add((surface, material, visible, autospriteAxial));
        }
    }

    /// <summary>
    /// Create one <see cref="Marker3D"/> per MD3 tag under a "Tags" root, posed at frame 0. Display names
    /// honour the <c>.skin</c> positional convention: <c>skin.TagOrder[i]</c> (if any) renames the i-th tag;
    /// a non-empty alias from <see cref="SkinFile.TagAliases"/> takes precedence over the bare token. Both
    /// the display name and the original MD3 name resolve through <see cref="GetTag"/>.
    /// </summary>
    private void BuildTagSockets(SkinFile? skin)
    {
        _tagsRoot = new Node3D { Name = "Tags" };
        AddChild(_tagsRoot);

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _md3.Tags.Count; i++)
        {
            Md3Tag tag = _md3.Tags[i];

            string displayName = tag.Name;
            if (skin is not null && i < skin.TagOrder.Count)
            {
                string token = skin.TagOrder[i];
                // The Quake3 .skin convention: the tag_* token IS the name; an optional alias after the
                // comma overrides it when present.
                if (skin.TagAliases.TryGetValue(token, out string? alias) && !string.IsNullOrEmpty(alias))
                    displayName = alias;
                else if (!string.IsNullOrEmpty(token))
                    displayName = token;
            }
            if (string.IsNullOrEmpty(displayName))
                displayName = $"tag{i}";

            // Keep node names unique even if two tags collapse to the same display name.
            string nodeName = displayName;
            int dedup = 1;
            while (!usedNames.Add(nodeName))
                nodeName = $"{displayName}_{dedup++}";

            var marker = new Marker3D { Name = SanitizeName(nodeName) };
            _tagsRoot.AddChild(marker);
            _tags.Add((tag, displayName, marker));

            // Allow GetTag() by either the original MD3 name or the .skin display name.
            _tagByName[tag.Name] = tag;
            _tagByName[displayName] = tag;
        }
    }

    /// <summary>Register clips from framegroups, or a single full-range clip when none are supplied.</summary>
    private void RegisterClips(IReadOnlyList<FrameGroup>? framegroups)
    {
        if (framegroups is { Count: > 0 })
        {
            int idx = 0;
            foreach (FrameGroup g in framegroups)
            {
                string name = string.IsNullOrEmpty(g.Name) ? $"anim_{idx}" : g.Name;
                AddClip(name, g.FirstFrame, g.FrameCount, g.Fps, g.Loop);
                idx++;
            }
        }
        else if (_md3.FrameCount > 0)
        {
            AddClip("all", 0, _md3.FrameCount, 20f, true);
        }
    }

    // ===============================================================================================
    //  Clip table + playback
    // ===============================================================================================

    /// <summary>Register (or replace) a named clip; frame indices are clamped to the model's range.</summary>
    public void AddClip(string name, int firstFrame, int frameCount, float fps = 10f, bool loop = true)
    {
        int max = Math.Max(1, _md3.FrameCount);
        firstFrame = Math.Clamp(firstFrame, 0, max - 1);
        frameCount = Math.Clamp(frameCount, 1, max - firstFrame);
        // De-dup names so two unnamed groups don't clobber one another.
        string key = name;
        int suffix = 1;
        while (_clips.ContainsKey(key) && !string.Equals(_clips[key].Name, name, StringComparison.Ordinal))
            key = $"{name}_{suffix++}";
        _clips[key] = new Clip(key, firstFrame, frameCount, fps <= 0f ? 10f : fps, loop);
    }

    /// <summary>Start playing a registered clip from its first frame. No-op (returns false) if unknown.</summary>
    public bool Play(string clipName)
    {
        if (!_clips.TryGetValue(clipName, out Clip clip))
            return false;
        _current = clip;
        _hasClip = true;
        _playhead = 0f;
        SetPlaying(_md3.FrameCount > 1 && clip.FrameCount > 1);
        ApplyFrame(clip.FirstFrame, clip.FirstFrame, 0f);
        return true;
    }

    /// <summary>Switch clips only when a different one is requested (avoids restarting the same loop).</summary>
    public bool PlayIfChanged(string clipName)
    {
        if (_hasClip && string.Equals(_current.Name, clipName, StringComparison.OrdinalIgnoreCase))
            return true;
        return Play(clipName);
    }

    public void Pause() => SetPlaying(false);
    public void Resume() => SetPlaying(true);

    /// <summary>
    /// Pin a single raw MD3 frame (QC <c>self.frame = N</c>), rebuilding the mesh and tags, with no playback.
    /// </summary>
    public void SetFrame(int frame)
    {
        _hasClip = false;
        SetPlaying(false);
        int f = Math.Clamp(frame, 0, Math.Max(0, _md3.FrameCount - 1));
        ApplyFrame(f, f, 0f);
    }

    /// <summary>
    /// Explicitly display a morph between two raw frames at weight <paramref name="t"/> (0 = A, 1 = B),
    /// rebuilding the mesh and re-posing tags. Stops clip playback. This is the standalone morph-lerp API.
    /// </summary>
    public void LerpFrames(int frameA, int frameB, float t)
    {
        _hasClip = false;
        SetPlaying(false);
        int n = Math.Max(0, _md3.FrameCount - 1);
        ApplyFrame(Math.Clamp(frameA, 0, n), Math.Clamp(frameB, 0, n), Math.Clamp(t, 0f, 1f));
    }

    /// <summary>
    /// Replace the material of one of the model's surfaces (counted as in the file, hidden ones included) for
    /// this node: the mesh shown now and every mesh a later frame builds. For a caller that supplies its own
    /// materials instead of names the asset system resolves - a Quake <c>.mdl</c>, whose skins are pictures
    /// inside the file and change with the entity's <c>.skin</c> (see <see cref="MdlModel"/>).
    /// </summary>
    public void SetSurfaceMaterial(int surface, Material? material)
    {
        if ((uint)surface >= (uint)_surfaces.Count)
            return;
        _surfaceOverridesActive = true;
        DisposeGpuMorphState();
        (Md3Surface s, Material? _, bool visible, bool? autosprite) = _surfaces[surface];
        _surfaces[surface] = (s, material, visible, autosprite);
        if (!visible || _mesh?.Mesh is not ArrayMesh mesh)
            return;
        // Never mutate a shared or merged ArrayMesh; materialize a private per-surface mesh on first override.
        if (_surfacesMerged || IqmBuilder.IsShared(mesh)
            || (_sharedFrame0 is not null && ReferenceEquals(mesh, _sharedFrame0.Mesh)))
        {
            _sharedFrame0 = null;
            _surfacesMerged = false;
            ApplyFrame(0, 0, 0f);
            return;
        }
        // The mesh's surfaces are the visible, non-empty ones in order.
        int index = 0;
        for (int i = 0; i < surface; i++)
        {
            (Md3Surface other, _, bool shown, _) = _surfaces[i];
            if (shown && other.VertexCount > 0 && other.Triangles.Length > 0 && other.FrameVertices.Length > 0)
                index++;
        }
        if (index < mesh.GetSurfaceCount())
            mesh.SurfaceSetMaterial(index, material);
    }

    /// <summary>Start with the per-frame callback OFF — <see cref="SetPlaying"/> arms it when a clip plays.
    /// A statically-posed model (the common case) therefore never enters the process list at all.</summary>
    public override void _Ready() => SetProcess(_playing);

    public override void _ExitTree()
    {
        if (GodotObject.IsInstanceValid(_mesh) && _mesh.Mesh is { } cur && !IqmBuilder.IsShared(cur))
            _mesh.Mesh = null;
        DisposeGpuMorphState(freeAutospriteNode: true);
        if (_privateCpuMesh is not null)
        {
            if (!IqmBuilder.IsShared(_privateCpuMesh))
                _privateCpuMesh.Dispose();
            _privateCpuMesh = null;
        }
    }

    private void DisposeGpuMorphState(bool freeAutospriteNode = false)
    {
        if (GodotObject.IsInstanceValid(_mesh))
            _mesh.CustomAabb = new Aabb();
        if (_gpuBracketCache is not null)
        {
            foreach (ArrayMesh m in _gpuBracketCache.Values)
                if (!ReferenceEquals(m, _gpuScratchMesh))
                    m.Dispose();
            _gpuBracketCache.Clear();
            _gpuBracketCache = null;
        }
        _gpuScratchMesh?.Dispose();
        _gpuScratchMesh = null;
        if (_gpuSurfaces is not null)
        {
            for (int i = 0; i < _gpuSurfaces.Count; i++)
            {
                _gpuSurfaces[i].MorphMaterial?.Dispose();
                _gpuSurfaces[i].MorphMaterial = null;
                _gpuSurfaces[i].Arrays.Dispose();
            }
            _gpuSurfaces.Clear();
            _gpuSurfaces = null;
        }
        _autospriteCompanionActive = false;
        if (_autospriteMeshNode is not null)
        {
            if (GodotObject.IsInstanceValid(_autospriteMeshNode))
            {
                _autospriteMeshNode.Mesh = null;
                _autospriteMeshNode.Visible = false;
                _autospriteMeshNode.CustomAabb = new Aabb();
                if (freeAutospriteNode)
                    _autospriteMeshNode.QueueFree();
            }
            if (freeAutospriteNode)
                _autospriteMeshNode = null;
        }
        _autospriteCpuMesh?.Dispose();
        _autospriteCpuMesh = null;
        if (_gpuAutospriteSurfaces is not null)
        {
            for (int i = 0; i < _gpuAutospriteSurfaces.Count; i++)
                _gpuAutospriteSurfaces[i].Arrays.Dispose();
            _gpuAutospriteSurfaces.Clear();
            _gpuAutospriteSurfaces = null;
        }
        _gpuMorphChecked = false;
        _gpuMorphEnabled = false;
        _hasGpuUnionAabb = false;
        _hasAutospriteUnionAabb = false;
        _gpuLastBracketA = int.MinValue;
        _gpuLastBracketB = int.MinValue;
    }

    public override void _Process(double delta)
    {
        using (VortexArena.Game.Client.FrameProfiler.Scope("md3.morph"))
            Advance(VortexArena.Game.Client.ClientRenderTime.ScaleDelta((float)delta));
    }

    /// <summary>Advance the current clip's playhead and rebuild the morph mesh (call once per frame).</summary>
    public void Advance(float delta)
    {
        if (!_playing || !_hasClip || _md3.FrameCount <= 1)
            return;

        _playhead += delta * _current.Fps * Math.Max(0f, TimeScale);

        bool finishedNow = false;
        float span = _current.FrameCount;
        if (_playhead >= span)
        {
            if (_current.Loop)
                _playhead = span <= 0f ? 0f : _playhead % span;
            else
            {
                _playhead = span - 0.0001f;
                SetPlaying(false);
                finishedNow = true;
            }
        }

        // Apply the terminal pose of a non-looping clip once even while off-screen so it never freezes mid-clip.
        if (!finishedNow && IsInsideTree() && !IsVisibleInTree())
            return;

        int local0 = (int)MathF.Floor(_playhead);
        int local1 = _current.Loop ? (local0 + 1) % _current.FrameCount : Math.Min(local0 + 1, _current.FrameCount - 1);
        float frac = _playhead - MathF.Floor(_playhead);

        int frameA = _current.FirstFrame + Math.Clamp(local0, 0, _current.FrameCount - 1);
        int frameB = _current.FirstFrame + Math.Clamp(local1, 0, _current.FrameCount - 1);
        ApplyFrame(frameA, frameB, frac);
    }

    // ===============================================================================================
    //  Tag queries
    // ===============================================================================================

    /// <summary>
    /// The attachment transform of a tag for a given frame, in Godot space. Accepts either the original MD3
    /// tag name or its <c>.skin</c> display/alias name. Returns <see cref="Transform3D.Identity"/> for an
    /// unknown tag. This is the load-bearing weapon/effect attach query (<c>gettaginfo</c>).
    /// </summary>
    public Transform3D GetTag(string name, int frame)
    {
        if (string.IsNullOrEmpty(name) || !_tagByName.TryGetValue(name, out Md3Tag? tag) || tag is null)
            return Transform3D.Identity;
        if (tag.Transforms.Length == 0)
            return Transform3D.Identity;
        int f = Math.Clamp(frame, 0, tag.Transforms.Length - 1);
        return TagTransform(tag.Transforms[f]);
    }

    /// <summary>The live <see cref="Marker3D"/> socket for a tag (by original or display name), or null.</summary>
    public Marker3D? GetTagMarker(string name)
    {
        foreach ((Md3Tag tag, string displayName, Marker3D marker) in _tags)
            if (string.Equals(tag.Name, name, StringComparison.Ordinal) ||
                string.Equals(displayName, name, StringComparison.Ordinal))
                return marker;
        return null;
    }

    private static Transform3D TagTransform(Md3TagTransform xf)
    {
        var basis = new Basis(
            Coords.ToGodot(xf.AxisX),
            Coords.ToGodot(xf.AxisY),
            Coords.ToGodot(xf.AxisZ));
        return new Transform3D(basis, Coords.ToGodot(xf.Origin));
    }

    // ===============================================================================================
    //  The morph itself
    // ===============================================================================================

    /// <summary>
    /// Rebuild the mesh interpolating each vertex between <paramref name="frameA"/> and
    /// <paramref name="frameB"/> by <paramref name="t"/>, attach resolved materials, and re-pose tags. When
    /// A == B (and t == 0) this is a plain single-frame snapshot.
    /// </summary>
    private void ApplyFrame(int frameA, int frameB, float t)
    {
        // Fast path for static/initial frame 0: reuse the shared cached ArrayMesh (or build it once from
        // off-thread pre-packed vertex/index buffers) instead of re-converting every vertex on the main thread.
        if (frameA == 0 && frameB == 0 && t == 0f && _sharedFrame0 is { } shared)
        {
            if (shared.Mesh is { } cached && GodotObject.IsInstanceValid(cached))
            {
                _gpuLastBracketA = int.MinValue;
                _gpuLastBracketB = int.MinValue;
                HideAutospriteCompanion();
                _mesh.Mesh = cached;
                PoseTags(0, 0, 0f);
                return;
            }
            if (shared.Surfaces is { } prepacked)
            {
                var fastMesh = BuildPrepackedMesh(prepacked);
                IqmBuilder.MarkShared(fastMesh);
                shared.Mesh = fastMesh;
                _gpuLastBracketA = int.MinValue;
                _gpuLastBracketB = int.MinValue;
                HideAutospriteCompanion();
                _mesh.Mesh = fastMesh;
                PoseTags(0, 0, 0f);
                return;
            }
        }

        if (frameA == frameB && t <= 0f && _assets is not null && !_surfaceOverridesActive)
        {
            ArrayMesh cachedMesh = _assets.GetOrBuildStaticMd3Mesh(_md3, _skin, frameA, withAutosprite: true,
                () => BuildFrameMesh(frameA, frameA, 0f));
            IqmBuilder.MarkShared(cachedMesh);
            if (frameA == 0 && _sharedFrame0 is { } shareTarget0)
                shareTarget0.Mesh = cachedMesh;
            _gpuLastBracketA = int.MinValue;
            _gpuLastBracketB = int.MinValue;
            HideAutospriteCompanion();
            _mesh.Mesh = cachedMesh;
        }
        else if (TryApplyFrameGpu(frameA, frameB, t))
        {
            // GPU vertex-morph updated morph_amount (and cached bracket mesh on frame transitions).
        }
        else
        {
            _gpuLastBracketA = int.MinValue;
            _gpuLastBracketB = int.MinValue;
            HideAutospriteCompanion();
            ArrayMesh built = BuildFrameMesh(frameA, frameB, t);
            if (frameA == 0 && frameB == 0 && t == 0f && _sharedFrame0 is { } shareTarget && !_surfaceOverridesActive)
            {
                IqmBuilder.MarkShared(built);
                shareTarget.Mesh = built;
                _mesh.Mesh = built;
            }
            else
            {
                ArrayMesh? prev = _privateCpuMesh;
                _privateCpuMesh = built;
                _mesh.Mesh = built;
                if (prev is not null && !ReferenceEquals(prev, built) && !IqmBuilder.IsShared(prev))
                    prev.Dispose();
            }
        }

        PoseTags(frameA, frameB, t);
    }

    private bool TryApplyFrameGpu(int frameA, int frameB, float t)
    {
        if (_surfaceOverridesActive)
            return false;
        if (!_gpuMorphChecked)
        {
            _gpuMorphChecked = true;
            _gpuMorphEnabled = InitGpuMorphSurfaces();
        }
        if (!_gpuMorphEnabled || _gpuSurfaces is null || _gpuSurfaces.Count == 0)
            return false;

        const int MaxCachedBrackets = 64;
        bool bracketChanged = _gpuLastBracketA != frameA || _gpuLastBracketB != frameB;
        if (bracketChanged)
        {
            long key = ((long)frameA << 32) | (uint)frameB;
            _gpuBracketCache ??= new Dictionary<long, ArrayMesh>(Math.Clamp(_md3.FrameCount, 4, MaxCachedBrackets));
            if (!_gpuBracketCache.TryGetValue(key, out ArrayMesh? bracketMesh) || !GodotObject.IsInstanceValid(bracketMesh))
            {
                if (_gpuBracketCache.Count < MaxCachedBrackets)
                {
                    bracketMesh = new ArrayMesh { ResourceName = $"Md3MorphProp_{frameA}_{frameB}" };
                    _gpuBracketCache[key] = bracketMesh;
                }
                else
                {
                    _gpuScratchMesh ??= new ArrayMesh { ResourceName = "Md3MorphPropScratch" };
                    bracketMesh = _gpuScratchMesh;
                    bracketMesh.ClearSurfaces();
                }

                const uint customFmt =
                    ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
                    | (uint)Mesh.ArrayFormat.FormatCustom0
                    | ((uint)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift)
                    | (uint)Mesh.ArrayFormat.FormatCustom1;

                int surfaceIndex = 0;
                for (int i = 0; i < _gpuSurfaces.Count; i++)
                {
                    GpuMorphSurface sb = _gpuSurfaces[i];
                    Md3Surface surface = sb.Surface;
                    int vcount = surface.VertexCount;
                    int fa = Math.Clamp(frameA, 0, surface.FrameVertices.Length - 1);
                    int fb = Math.Clamp(frameB, 0, surface.FrameVertices.Length - 1);
                    Md3Vertex[] va = surface.FrameVertices[fa];
                    Md3Vertex[] vb = surface.FrameVertices[fb];
                    if (va.Length < vcount || vb.Length < vcount)
                        continue;

                    Vector3[] positions = sb.Positions;
                    Vector3[] normals = sb.Normals;
                    float[] cb0 = sb.CustomB0;
                    float[] cb1 = sb.CustomB1;
                    for (int v = 0; v < vcount; v++)
                    {
                        positions[v] = Coords.ToGodot(va[v].Position);
                        Vector3 gnA = Coords.ToGodot(va[v].Normal);
                        normals[v] = gnA.LengthSquared() > 1e-8f ? gnA.Normalized() : Vector3.Up;

                        Vector3 pB = Coords.ToGodot(vb[v].Position);
                        Vector3 gnB = Coords.ToGodot(vb[v].Normal);
                        Vector3 nB = gnB.LengthSquared() > 1e-8f ? gnB.Normalized() : Vector3.Up;
                        int o = v * 4;
                        cb0[o] = pB.X; cb0[o + 1] = pB.Y; cb0[o + 2] = pB.Z; cb0[o + 3] = 0f;
                        cb1[o] = nB.X; cb1[o + 1] = nB.Y; cb1[o + 2] = nB.Z; cb1[o + 3] = 0f;
                    }

                    sb.Arrays[(int)Mesh.ArrayType.Vertex] = positions;
                    sb.Arrays[(int)Mesh.ArrayType.Normal] = normals;
                    sb.Arrays[(int)Mesh.ArrayType.Custom0] = cb0;
                    sb.Arrays[(int)Mesh.ArrayType.Custom1] = cb1;

                    bracketMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, sb.Arrays, (Mesh.ArrayFormat)customFmt);
                    if (sb.MorphMaterial is not null)
                        bracketMesh.SurfaceSetMaterial(surfaceIndex, sb.MorphMaterial);
                    surfaceIndex++;
                }
            }

            if (!ReferenceEquals(_mesh.Mesh, bracketMesh))
                _mesh.Mesh = bracketMesh;
            if (_hasGpuUnionAabb)
                _mesh.CustomAabb = _gpuUnionAabb;
            _gpuLastBracketA = frameA;
            _gpuLastBracketB = frameB;
        }

        for (int i = 0; i < _gpuSurfaces.Count; i++)
            _gpuSurfaces[i].MorphMaterial?.SetShaderParameter(Md3MorphShader.MorphAmountUniform, t);

        if (_gpuAutospriteSurfaces is { Count: > 0 } && _autospriteMeshNode is { } an
            && GodotObject.IsInstanceValid(an) && _autospriteCpuMesh is { } am)
        {
            _autospriteCompanionActive = true;
            if (!ReferenceEquals(an.Mesh, am))
                an.Mesh = am;
            if (_hasAutospriteUnionAabb)
                an.CustomAabb = _autospriteUnionAabb;
            SyncAutospriteCompanionState(an);
            UpdateAutospriteCompanionMesh(am, frameA, frameB, t);
        }
        return true;
    }

    private void HideAutospriteCompanion()
    {
        _autospriteCompanionActive = false;
        if (GodotObject.IsInstanceValid(_mesh) && _mesh.CustomAabb.Size != Vector3.Zero)
            _mesh.CustomAabb = new Aabb();
        if (_autospriteMeshNode is { } an && GodotObject.IsInstanceValid(an) && an.Visible)
            an.Visible = false;
    }

    private void SyncAutospriteCompanionState(MeshInstance3D an)
    {
        bool wantVis = _autospriteCompanionActive && _mesh.Visible;
        if (an.Visible != wantVis) an.Visible = wantVis;
        if (an.Layers != _mesh.Layers) an.Layers = _mesh.Layers;
        if (an.CastShadow != _mesh.CastShadow) an.CastShadow = _mesh.CastShadow;
        if (an.Transparency != _mesh.Transparency) an.Transparency = _mesh.Transparency;
        if (!ReferenceEquals(an.MaterialOverride, _mesh.MaterialOverride)) an.MaterialOverride = _mesh.MaterialOverride;
    }

    private bool HasAutospriteAndNonAutospriteSurfaces()
    {
        bool hasAuto = false, hasPlain = false;
        for (int i = 0; i < _surfaces.Count; i++)
        {
            var (surface, _, visible, autospriteAxial) = _surfaces[i];
            if (!visible || surface.VertexCount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0)
                continue;
            if (autospriteAxial.HasValue) hasAuto = true;
            else hasPlain = true;
            if (hasAuto && hasPlain)
                return true;
        }
        return false;
    }

    private static bool TryComputeAllFramesUnionAabb(List<GpuMorphSurface> surfaces, out Aabb unionAabb)
    {
        Vector3 min = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool any = false;
        for (int i = 0; i < surfaces.Count; i++)
        {
            Md3Surface s = surfaces[i].Surface;
            int vcount = s.VertexCount;
            for (int f = 0; f < s.FrameVertices.Length; f++)
            {
                Md3Vertex[] fv = s.FrameVertices[f];
                int n = Math.Min(vcount, fv.Length);
                for (int v = 0; v < n; v++)
                {
                    Vector3 p = Coords.ToGodot(fv[v].Position);
                    if (p.X < min.X) min.X = p.X;
                    if (p.Y < min.Y) min.Y = p.Y;
                    if (p.Z < min.Z) min.Z = p.Z;
                    if (p.X > max.X) max.X = p.X;
                    if (p.Y > max.Y) max.Y = p.Y;
                    if (p.Z > max.Z) max.Z = p.Z;
                    any = true;
                }
            }
        }
        unionAabb = any ? new Aabb(min, max - min) : new Aabb();
        return any;
    }

    private static bool TryComputeAutospriteUnionAabb(List<AutospriteMorphSurface> surfaces, out Aabb unionAabb)
    {
        Vector3 min = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool any = false;
        for (int i = 0; i < surfaces.Count; i++)
        {
            Md3Surface s = surfaces[i].Surface;
            int vcount = s.VertexCount;
            for (int f = 0; f < s.FrameVertices.Length; f++)
            {
                Md3Vertex[] fv = s.FrameVertices[f];
                int n = Math.Min(vcount, fv.Length);
                for (int q = 0; q + 3 < n; q += 4)
                {
                    Vector3 p0 = Coords.ToGodot(fv[q].Position);
                    Vector3 p1 = Coords.ToGodot(fv[q + 1].Position);
                    Vector3 p2 = Coords.ToGodot(fv[q + 2].Position);
                    Vector3 p3 = Coords.ToGodot(fv[q + 3].Position);
                    Vector3 c = (p0 + p1 + p2 + p3) * 0.25f;
                    float r = MathF.Sqrt(MathF.Max(
                        MathF.Max((p0 - c).LengthSquared(), (p1 - c).LengthSquared()),
                        MathF.Max((p2 - c).LengthSquared(), (p3 - c).LengthSquared())));
                    Vector3 pad = new(r, r, r);
                    Vector3 qMin = c - pad;
                    Vector3 qMax = c + pad;
                    if (qMin.X < min.X) min.X = qMin.X;
                    if (qMin.Y < min.Y) min.Y = qMin.Y;
                    if (qMin.Z < min.Z) min.Z = qMin.Z;
                    if (qMax.X > max.X) max.X = qMax.X;
                    if (qMax.Y > max.Y) max.Y = qMax.Y;
                    if (qMax.Z > max.Z) max.Z = qMax.Z;
                    any = true;
                }
            }
        }
        unionAabb = any ? new Aabb(min, max - min) : new Aabb();
        return any;
    }

    private void UpdateAutospriteCompanionMesh(ArrayMesh am, int frameA, int frameB, float t)
    {
        am.ClearSurfaces();
        const Mesh.ArrayFormat customFlags = (Mesh.ArrayFormat)(
            ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
            ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift));

        int surfIdx = 0;
        for (int i = 0; i < _gpuAutospriteSurfaces!.Count; i++)
        {
            AutospriteMorphSurface sb = _gpuAutospriteSurfaces[i];
            Md3Surface surface = sb.Surface;
            int vcount = surface.VertexCount;
            int fa = Math.Clamp(frameA, 0, surface.FrameVertices.Length - 1);
            int fb = Math.Clamp(frameB, 0, surface.FrameVertices.Length - 1);
            Md3Vertex[] va = surface.FrameVertices[fa];
            Md3Vertex[] vb = surface.FrameVertices[fb];
            if (va.Length < vcount || vb.Length < vcount)
                continue;

            bool morph = fa != fb && t > 0f;
            Vector3[] positions = sb.Positions;
            Vector3[] normals = sb.Normals;
            System.Numerics.Vector3[] qpos = sb.QuakePos;
            for (int v = 0; v < vcount; v++)
            {
                System.Numerics.Vector3 p = morph ? System.Numerics.Vector3.Lerp(va[v].Position, vb[v].Position, t) : va[v].Position;
                System.Numerics.Vector3 nrm = morph ? System.Numerics.Vector3.Lerp(va[v].Normal, vb[v].Normal, t) : va[v].Normal;
                qpos[v] = p;
                positions[v] = Coords.ToGodot(p);
                Vector3 gn = Coords.ToGodot(nrm);
                normals[v] = gn.LengthSquared() > 1e-8f ? gn.Normalized() : Vector3.Up;
            }

            sb.Arrays[(int)Mesh.ArrayType.Vertex] = positions;
            sb.Arrays[(int)Mesh.ArrayType.Normal] = normals;
            Mesh.ArrayFormat flags = 0;
            if (BakeAutospriteCustomsInto(surface, qpos, sb.Axial, sb.S, sb.T, sb.Quads, sb.Custom0, sb.Custom1))
            {
                sb.Arrays[(int)Mesh.ArrayType.Custom0] = sb.Custom0;
                sb.Arrays[(int)Mesh.ArrayType.Custom1] = sb.Custom1;
                flags = customFlags;
            }
            else
            {
                sb.Arrays[(int)Mesh.ArrayType.Custom0] = default;
                sb.Arrays[(int)Mesh.ArrayType.Custom1] = default;
            }
            am.AddSurfaceKept(Mesh.PrimitiveType.Triangles, sb.Arrays, flags);
            if (sb.Material is not null)
                am.SurfaceSetMaterial(surfIdx, sb.Material);
            surfIdx++;
        }
    }

    private bool InitGpuMorphSurfaces()
    {
        if (DisplayServer.GetName() == "headless")
            return false;
        if (VortexArena.Common.Services.Api.Services is not null)
        {
            string raw = VortexArena.Common.Services.Api.Cvars.GetString("cl_gpu_morph");
            if (!string.IsNullOrWhiteSpace(raw) && VortexArena.Common.Services.Api.Cvars.GetFloat("cl_gpu_morph") == 0f)
                return false;
        }

        int drawableCount = 0;
        int autospriteCount = 0;
        for (int i = 0; i < _surfaces.Count; i++)
        {
            var (surface, material, visible, autospriteAxial) = _surfaces[i];
            if (!visible || surface.VertexCount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0)
                continue;
            if (autospriteAxial.HasValue)
            {
                autospriteCount++;
                continue;
            }
            if (material is null)
            {
                drawableCount++;
                continue;
            }
            if (material is StandardMaterial3D std && IsGpuMorphCompatibleStandardMaterial(std))
            {
                drawableCount++;
                continue;
            }
            if (material is ShaderMaterial sm && sm.Shader is Shader sh && ShaderCompiler.HasMorphAmount(sh))
            {
                drawableCount++;
                continue;
            }
            return false;
        }
        if (drawableCount == 0)
            return false;

        _gpuSurfaces = new List<GpuMorphSurface>(drawableCount);
        _gpuAutospriteSurfaces = autospriteCount > 0 ? new List<AutospriteMorphSurface>(autospriteCount) : null;
        for (int i = 0; i < _surfaces.Count; i++)
        {
            var (surface, material, visible, autospriteAxial) = _surfaces[i];
            if (!visible || surface.VertexCount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0)
                continue;

            int vcount = surface.VertexCount;
            var uvs = new Vector2[vcount];
            for (int v = 0; v < vcount; v++)
                uvs[v] = v < surface.TexCoords.Length
                    ? new Vector2(surface.TexCoords[v].X, surface.TexCoords[v].Y)
                    : Vector2.Zero;

            var indices = new int[surface.Triangles.Length];
            for (int k = 0; k < surface.Triangles.Length; k++)
            {
                int idx = surface.Triangles[k];
                indices[k] = (idx >= 0 && idx < vcount) ? idx : 0;
            }

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Index] = indices;

            if (autospriteAxial.HasValue)
            {
                _gpuAutospriteSurfaces!.Add(new AutospriteMorphSurface
                {
                    Surface = surface,
                    Material = material,
                    Axial = autospriteAxial.Value,
                    Positions = new Vector3[vcount],
                    Normals = new Vector3[vcount],
                    QuakePos = new System.Numerics.Vector3[vcount],
                    S = new float[vcount],
                    T = new float[vcount],
                    Quads = new AutospriteQuads.Quad[vcount / 4],
                    Custom0 = new float[vcount * 4],
                    Custom1 = new float[vcount * 4],
                    Arrays = arrays,
                });
                continue;
            }

            ShaderMaterial morphMat = material is ShaderMaterial existingSm
                ? AssetSystem.CloneShaderMaterialFast(existingSm)
                : WrapStandardMorphMaterial(material as StandardMaterial3D);

            _gpuSurfaces.Add(new GpuMorphSurface
            {
                Surface = surface,
                Positions = new Vector3[vcount],
                Normals = new Vector3[vcount],
                CustomB0 = new float[vcount * 4],
                CustomB1 = new float[vcount * 4],
                Arrays = arrays,
                MorphMaterial = morphMat,
            });
        }

        _hasGpuUnionAabb = TryComputeAllFramesUnionAabb(_gpuSurfaces, out _gpuUnionAabb);
        if (_gpuAutospriteSurfaces is { Count: > 0 })
        {
            _hasAutospriteUnionAabb = TryComputeAutospriteUnionAabb(_gpuAutospriteSurfaces, out _autospriteUnionAabb);
            _autospriteCpuMesh = new ArrayMesh { ResourceName = "Md3Autosprite" };
            if (_autospriteMeshNode is null || !GodotObject.IsInstanceValid(_autospriteMeshNode))
            {
                _autospriteMeshNode = new MeshInstance3D
                {
                    Name = "AutospriteMesh",
                    Visible = false,
                };
                AddChild(_autospriteMeshNode);
                for (Node? p = GetParent(); p is not null; p = p.GetParent())
                {
                    if (p is EntityNode en)
                    {
                        en.BumpModelGeneration();
                        break;
                    }
                }
            }
            _autospriteMeshNode.Mesh = _autospriteCpuMesh;
            if (_hasAutospriteUnionAabb)
                _autospriteMeshNode.CustomAabb = _autospriteUnionAabb;
            SyncAutospriteCompanionState(_autospriteMeshNode);
        }
        return true;
    }

    /// <summary>Only wrap <see cref="StandardMaterial3D"/> into <see cref="Md3MorphShader"/> when every
    /// configured material feature is faithfully represented by the morph shader (preserving normal maps,
    /// transparency, tint, metallic, unshaded, chained passes, UV transforms, and custom culling on the fallback path).
    /// Note: <see cref="AssetSystem.WireCompanions"/> is the sole codebase producer of <c>RoughnessTexture</c> and
    /// stores the <c>_gloss</c> companion there (inverted by <see cref="Md3MorphShader"/> matching <see cref="Client.ModelAnimator"/>).
    /// Shared by both <see cref="Md3Morph"/> and <see cref="Client.ModelAnimator"/>.</summary>
    internal static bool IsGpuMorphCompatibleStandardMaterial(StandardMaterial3D s)
        => !s.NormalEnabled
        && s.NormalTexture is null
        && s.Transparency == BaseMaterial3D.TransparencyEnum.Disabled
        && s.BlendMode == BaseMaterial3D.BlendModeEnum.Mix
        && s.CullMode == BaseMaterial3D.CullModeEnum.Back
        && s.ShadingMode == BaseMaterial3D.ShadingModeEnum.PerPixel
        && s.DepthDrawMode == BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly
        && s.Metallic <= 0.001f
        && s.MetallicTexture is null
        && MathF.Abs(s.MetallicSpecular - 0.5f) <= 0.01f
        && s.Roughness >= 0.99f
        && (s.RoughnessTexture is null
            || s.RoughnessTextureChannel == BaseMaterial3D.TextureChannel.Grayscale
            || s.RoughnessTextureChannel == BaseMaterial3D.TextureChannel.Green)
        && s.AlbedoColor == Colors.White
        && !s.VertexColorUseAsAlbedo
        && !s.NoDepthTest
        && !s.DisableAmbientLight
        && !s.DisableFog
        && s.NextPass is null
        && s.Uv1Scale == Vector3.One
        && s.Uv1Offset == Vector3.Zero
        && !s.Uv1Triplanar
        && !s.DetailEnabled
        && !s.RimEnabled
        && !s.ClearcoatEnabled
        && !s.AnisotropyEnabled
        && !s.BacklightEnabled
        && !s.SubsurfScatterEnabled
        && !s.RefractionEnabled
        && (!s.EmissionEnabled
            || (s.EmissionTexture is not null
                && s.Emission == Colors.Black
                && MathF.Abs(s.EmissionEnergyMultiplier - 1f) <= 0.01f
                && s.EmissionOperator == BaseMaterial3D.EmissionOperatorEnum.Add));

    private static ShaderMaterial WrapStandardMorphMaterial(StandardMaterial3D? source)
    {
        var mat = new ShaderMaterial { Shader = Md3MorphShader.Shader };
        if (source is not null)
        {
            mat.SetShaderParameter(Md3MorphShader.AlbedoUniform, source.AlbedoTexture);
            if (source.RoughnessTexture is not null)
            {
                mat.SetShaderParameter(Md3MorphShader.GlossUniform, source.RoughnessTexture);
                mat.SetShaderParameter(Md3MorphShader.HasGlossUniform, true);
            }
            if (source.EmissionEnabled && source.EmissionTexture is not null)
            {
                mat.SetShaderParameter(Md3MorphShader.GlowUniform, source.EmissionTexture);
                mat.SetShaderParameter(Md3MorphShader.HasGlowUniform, true);
            }
        }
        return mat;
    }

    private ArrayMesh BuildPrepackedMesh(Md3Builder.PreparedSurface[] prepacked)
    {
        var fastMesh = new ArrayMesh();
        // Merge duplicate (Material, Flags) surfaces when textured and not per-surface overridden.
        bool canMerge = _assets is not null && !_surfaceOverridesActive && prepacked.Length > 1;
        bool hasDup = false;
        if (canMerge)
        {
            for (int i = 0; i < prepacked.Length && !hasDup; i++)
            {
                Md3Builder.PreparedSurface pi = prepacked[i];
                if ((uint)pi.SurfaceIndex >= (uint)_surfaces.Count) continue;
                var (_, mi, vi, asI) = _surfaces[pi.SurfaceIndex];
                if (!vi || mi is null) continue;
                Mesh.ArrayFormat fi = (asI.HasValue && pi.Custom0 is not null && pi.Custom1 is not null) ? pi.Flags : 0;
                for (int j = i + 1; j < prepacked.Length; j++)
                {
                    Md3Builder.PreparedSurface pj = prepacked[j];
                    if ((uint)pj.SurfaceIndex >= (uint)_surfaces.Count) continue;
                    var (_, mj, vj, asJ) = _surfaces[pj.SurfaceIndex];
                    if (!vj || !ReferenceEquals(mi, mj)) continue;
                    Mesh.ArrayFormat fj = (asJ.HasValue && pj.Custom0 is not null && pj.Custom1 is not null) ? pj.Flags : 0;
                    if (fi == fj) { hasDup = true; break; }
                }
            }
        }

        if (hasDup)
        {
            _surfacesMerged = true;
            var emitted = new bool[prepacked.Length];
            int sIdx = 0;
            for (int i = 0; i < prepacked.Length; i++)
            {
                if (emitted[i]) continue;
                Md3Builder.PreparedSurface pi = prepacked[i];
                if ((uint)pi.SurfaceIndex >= (uint)_surfaces.Count) continue;
                var (_, mat, vis, asI) = _surfaces[pi.SurfaceIndex];
                if (!vis) continue;
                emitted[i] = true;
                bool hasCustom = asI.HasValue && pi.Custom0 is not null && pi.Custom1 is not null;
                Mesh.ArrayFormat flags = hasCustom ? pi.Flags : 0;

                int totalV = pi.Positions.Length;
                int totalI = pi.Indices.Length;
                int groupCount = 1;
                if (mat is not null)
                {
                    for (int j = i + 1; j < prepacked.Length; j++)
                    {
                        if (emitted[j]) continue;
                        Md3Builder.PreparedSurface pj = prepacked[j];
                        if ((uint)pj.SurfaceIndex >= (uint)_surfaces.Count) continue;
                        var (_, mj, vj, asJ) = _surfaces[pj.SurfaceIndex];
                        if (!vj || !ReferenceEquals(mat, mj)) continue;
                        Mesh.ArrayFormat fj = (asJ.HasValue && pj.Custom0 is not null && pj.Custom1 is not null) ? pj.Flags : 0;
                        if (fj != flags) continue;
                        totalV += pj.Positions.Length;
                        totalI += pj.Indices.Length;
                        groupCount++;
                    }
                }

                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                if (groupCount == 1)
                {
                    arrays[(int)Mesh.ArrayType.Vertex] = pi.Positions;
                    arrays[(int)Mesh.ArrayType.Normal] = pi.Normals;
                    arrays[(int)Mesh.ArrayType.TexUV] = pi.Uvs;
                    arrays[(int)Mesh.ArrayType.Index] = pi.Indices;
                    if (hasCustom)
                    {
                        arrays[(int)Mesh.ArrayType.Custom0] = pi.Custom0!;
                        arrays[(int)Mesh.ArrayType.Custom1] = pi.Custom1!;
                    }
                }
                else
                {
                    var positions = new Vector3[totalV];
                    var normals = new Vector3[totalV];
                    var uvs = new Vector2[totalV];
                    var indices = new int[totalI];
                    float[]? c0 = hasCustom ? new float[totalV * 4] : null;
                    float[]? c1 = hasCustom ? new float[totalV * 4] : null;
                    int vBase = 0;
                    int iBase = 0;
                    for (int j = i; j < prepacked.Length; j++)
                    {
                        Md3Builder.PreparedSurface pj = prepacked[j];
                        if (j != i)
                        {
                            if (emitted[j] || (uint)pj.SurfaceIndex >= (uint)_surfaces.Count) continue;
                            var (_, mj, vj, asJ) = _surfaces[pj.SurfaceIndex];
                            if (!vj || !ReferenceEquals(mat, mj)) continue;
                            Mesh.ArrayFormat fj = (asJ.HasValue && pj.Custom0 is not null && pj.Custom1 is not null) ? pj.Flags : 0;
                            if (fj != flags) continue;
                            emitted[j] = true;
                        }
                        Array.Copy(pj.Positions, 0, positions, vBase, pj.Positions.Length);
                        Array.Copy(pj.Normals, 0, normals, vBase, pj.Normals.Length);
                        Array.Copy(pj.Uvs, 0, uvs, vBase, pj.Uvs.Length);
                        int[] pIdx = pj.Indices;
                        for (int k = 0; k < pIdx.Length; k++)
                            indices[iBase + k] = vBase + pIdx[k];
                        if (hasCustom)
                        {
                            Array.Copy(pj.Custom0!, 0, c0!, vBase * 4, pj.Positions.Length * 4);
                            Array.Copy(pj.Custom1!, 0, c1!, vBase * 4, pj.Positions.Length * 4);
                        }
                        vBase += pj.Positions.Length;
                        iBase += pIdx.Length;
                    }
                    arrays[(int)Mesh.ArrayType.Vertex] = positions;
                    arrays[(int)Mesh.ArrayType.Normal] = normals;
                    arrays[(int)Mesh.ArrayType.TexUV] = uvs;
                    arrays[(int)Mesh.ArrayType.Index] = indices;
                    if (hasCustom)
                    {
                        arrays[(int)Mesh.ArrayType.Custom0] = c0!;
                        arrays[(int)Mesh.ArrayType.Custom1] = c1!;
                    }
                }
                fastMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags);
                if (mat is not null)
                    fastMesh.SurfaceSetMaterial(sIdx, mat);
                sIdx++;
            }
            return fastMesh;
        }

        int sIdxSingle = 0;
        for (int i = 0; i < prepacked.Length; i++)
        {
            Md3Builder.PreparedSurface ps = prepacked[i];
            if ((uint)ps.SurfaceIndex >= (uint)_surfaces.Count)
                continue;
            var (_, mat, vis, asAxial) = _surfaces[ps.SurfaceIndex];
            if (!vis)
                continue;

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = ps.Positions;
            arrays[(int)Mesh.ArrayType.Normal] = ps.Normals;
            arrays[(int)Mesh.ArrayType.TexUV] = ps.Uvs;
            arrays[(int)Mesh.ArrayType.Index] = ps.Indices;
            Mesh.ArrayFormat flags = 0;
            if (asAxial.HasValue && ps.Custom0 is not null && ps.Custom1 is not null)
            {
                arrays[(int)Mesh.ArrayType.Custom0] = ps.Custom0;
                arrays[(int)Mesh.ArrayType.Custom1] = ps.Custom1;
                flags = ps.Flags;
            }
            fastMesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags);
            if (mat is not null)
                fastMesh.SurfaceSetMaterial(sIdxSingle, mat);
            sIdxSingle++;
        }
        return fastMesh;
    }

    private ArrayMesh BuildFrameMesh(int frameA, int frameB, float t)
    {
        var mesh = new ArrayMesh();
        // Fast check for duplicate (Material, autospriteAxial) surfaces when textured and not overridden.
        if (_assets is not null && !_surfaceOverridesActive && _surfaces.Count > 1)
        {
            bool hasDup = false;
            for (int i = 0; i < _surfaces.Count && !hasDup; i++)
            {
                var (si, mi, vi, asI) = _surfaces[i];
                if (!vi || mi is null || si.VertexCount <= 0 || si.Triangles.Length == 0 || si.FrameVertices.Length == 0)
                    continue;
                for (int j = i + 1; j < _surfaces.Count; j++)
                {
                    var (sj, mj, vj, asJ) = _surfaces[j];
                    if (!vj || !ReferenceEquals(mi, mj) || asI != asJ
                        || sj.VertexCount <= 0 || sj.Triangles.Length == 0 || sj.FrameVertices.Length == 0)
                        continue;
                    hasDup = true;
                    break;
                }
            }

            if (hasDup)
            {
                _surfacesMerged = true;
                var built = new List<(Vector3[] Pos, Vector3[] Norm, Vector2[] Uv, int[] Idx, float[]? C0, float[]? C1, Mesh.ArrayFormat Flags, Material? Mat)>(_surfaces.Count);
                foreach ((Md3Surface surface, Material? material, bool visible, bool? autospriteAxial) in _surfaces)
                {
                    if (!visible) continue;
                    int vcount = surface.VertexCount;
                    if (vcount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0) continue;
                    int fa = Math.Clamp(frameA, 0, surface.FrameVertices.Length - 1);
                    int fb = Math.Clamp(frameB, 0, surface.FrameVertices.Length - 1);
                    Md3Vertex[] va = surface.FrameVertices[fa];
                    Md3Vertex[] vb = surface.FrameVertices[fb];
                    if (va.Length < vcount || vb.Length < vcount) continue;

                    var positions = new Vector3[vcount];
                    var normals = new Vector3[vcount];
                    var uvs = new Vector2[vcount];
                    System.Numerics.Vector3[]? qpos = autospriteAxial != null ? new System.Numerics.Vector3[vcount] : null;
                    bool morph = fa != fb && t > 0f;
                    for (int v = 0; v < vcount; v++)
                    {
                        System.Numerics.Vector3 p = morph ? System.Numerics.Vector3.Lerp(va[v].Position, vb[v].Position, t) : va[v].Position;
                        System.Numerics.Vector3 nrm = morph ? System.Numerics.Vector3.Lerp(va[v].Normal, vb[v].Normal, t) : va[v].Normal;
                        if (qpos != null) qpos[v] = p;
                        positions[v] = Coords.ToGodot(p);
                        Vector3 gn = Coords.ToGodot(nrm);
                        normals[v] = gn.LengthSquared() > 1e-8f ? gn.Normalized() : Vector3.Up;
                        uvs[v] = v < surface.TexCoords.Length
                            ? new Vector2(surface.TexCoords[v].X, surface.TexCoords[v].Y)
                            : Vector2.Zero;
                    }
                    var indices = new int[surface.Triangles.Length];
                    for (int i = 0; i < surface.Triangles.Length; i++)
                    {
                        int idx = surface.Triangles[i];
                        indices[i] = (idx >= 0 && idx < vcount) ? idx : 0;
                    }
                    float[]? c0 = null, c1 = null;
                    Mesh.ArrayFormat flags = 0;
                    if (qpos != null && BakeAutospriteCustoms(surface, qpos, autospriteAxial!.Value) is (float[] bc0, float[] bc1))
                    {
                        c0 = bc0;
                        c1 = bc1;
                        flags = (Mesh.ArrayFormat)(
                            ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
                            ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift));
                    }
                    built.Add((positions, normals, uvs, indices, c0, c1, flags, material));
                }

                var emitted = new bool[built.Count];
                int mergedIndex = 0;
                for (int i = 0; i < built.Count; i++)
                {
                    if (emitted[i]) continue;
                    emitted[i] = true;
                    var bi = built[i];
                    int totalV = bi.Pos.Length;
                    int totalI = bi.Idx.Length;
                    int groupCount = 1;
                    if (bi.Mat is not null)
                    {
                        for (int j = i + 1; j < built.Count; j++)
                        {
                            if (!emitted[j] && ReferenceEquals(built[j].Mat, bi.Mat) && built[j].Flags == bi.Flags)
                            {
                                totalV += built[j].Pos.Length;
                                totalI += built[j].Idx.Length;
                                groupCount++;
                            }
                        }
                    }

                    var arrays = new Godot.Collections.Array();
                    arrays.Resize((int)Mesh.ArrayType.Max);
                    if (groupCount == 1)
                    {
                        arrays[(int)Mesh.ArrayType.Vertex] = bi.Pos;
                        arrays[(int)Mesh.ArrayType.Normal] = bi.Norm;
                        arrays[(int)Mesh.ArrayType.TexUV] = bi.Uv;
                        arrays[(int)Mesh.ArrayType.Index] = bi.Idx;
                        if (bi.C0 is not null && bi.C1 is not null)
                        {
                            arrays[(int)Mesh.ArrayType.Custom0] = bi.C0;
                            arrays[(int)Mesh.ArrayType.Custom1] = bi.C1;
                        }
                    }
                    else
                    {
                        bool hasCustom = bi.C0 is not null && bi.C1 is not null;
                        var positions = new Vector3[totalV];
                        var normals = new Vector3[totalV];
                        var uvs = new Vector2[totalV];
                        var indices = new int[totalI];
                        float[]? c0 = hasCustom ? new float[totalV * 4] : null;
                        float[]? c1 = hasCustom ? new float[totalV * 4] : null;
                        int vBase = 0;
                        int iBase = 0;
                        for (int j = i; j < built.Count; j++)
                        {
                            if (j != i && (emitted[j] || !ReferenceEquals(built[j].Mat, bi.Mat) || built[j].Flags != bi.Flags))
                                continue;
                            emitted[j] = true;
                            var bj = built[j];
                            Array.Copy(bj.Pos, 0, positions, vBase, bj.Pos.Length);
                            Array.Copy(bj.Norm, 0, normals, vBase, bj.Norm.Length);
                            Array.Copy(bj.Uv, 0, uvs, vBase, bj.Uv.Length);
                            for (int k = 0; k < bj.Idx.Length; k++)
                                indices[iBase + k] = vBase + bj.Idx[k];
                            if (hasCustom)
                            {
                                Array.Copy(bj.C0!, 0, c0!, vBase * 4, bj.Pos.Length * 4);
                                Array.Copy(bj.C1!, 0, c1!, vBase * 4, bj.Pos.Length * 4);
                            }
                            vBase += bj.Pos.Length;
                            iBase += bj.Idx.Length;
                        }
                        arrays[(int)Mesh.ArrayType.Vertex] = positions;
                        arrays[(int)Mesh.ArrayType.Normal] = normals;
                        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
                        arrays[(int)Mesh.ArrayType.Index] = indices;
                        if (hasCustom)
                        {
                            arrays[(int)Mesh.ArrayType.Custom0] = c0!;
                            arrays[(int)Mesh.ArrayType.Custom1] = c1!;
                        }
                    }
                    mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, bi.Flags);
                    if (bi.Mat is not null)
                        mesh.SurfaceSetMaterial(mergedIndex, bi.Mat);
                    mergedIndex++;
                }
                return mesh;
            }
        }

        int surfaceIndex = 0;

        foreach ((Md3Surface surface, Material? material, bool visible, bool? autospriteAxial) in _surfaces)
        {
            if (!visible)
                continue;
            int vcount = surface.VertexCount;
            if (vcount <= 0 || surface.Triangles.Length == 0 || surface.FrameVertices.Length == 0)
                continue;

            int fa = Math.Clamp(frameA, 0, surface.FrameVertices.Length - 1);
            int fb = Math.Clamp(frameB, 0, surface.FrameVertices.Length - 1);
            Md3Vertex[] va = surface.FrameVertices[fa];
            Md3Vertex[] vb = surface.FrameVertices[fb];
            if (va.Length < vcount || vb.Length < vcount)
                continue;

            var positions = new Vector3[vcount];
            var normals = new Vector3[vcount];
            var uvs = new Vector2[vcount];
            // Autosprite surfaces bake their quad frames from the QUAKE-space morphed vertices
            // (AutospriteQuads is Godot-free; the s/t scalars are rotation-invariant, so only the
            // per-quad center/axis convert at the boundary below).
            System.Numerics.Vector3[]? qpos = autospriteAxial != null ? new System.Numerics.Vector3[vcount] : null;
            bool morph = fa != fb && t > 0f;
            for (int v = 0; v < vcount; v++)
            {
                System.Numerics.Vector3 p, nrm;
                if (morph)
                {
                    p = System.Numerics.Vector3.Lerp(va[v].Position, vb[v].Position, t);
                    nrm = System.Numerics.Vector3.Lerp(va[v].Normal, vb[v].Normal, t);
                }
                else
                {
                    p = va[v].Position;
                    nrm = va[v].Normal;
                }
                if (qpos != null)
                    qpos[v] = p;
                positions[v] = Coords.ToGodot(p);
                Vector3 gn = Coords.ToGodot(nrm);
                normals[v] = gn.LengthSquared() > 1e-8f ? gn.Normalized() : Vector3.Up;
                uvs[v] = v < surface.TexCoords.Length
                    ? new Vector2(surface.TexCoords[v].X, surface.TexCoords[v].Y)
                    : Vector2.Zero;
            }

            var indices = new int[surface.Triangles.Length];
            for (int i = 0; i < surface.Triangles.Length; i++)
            {
                int idx = surface.Triangles[i];
                indices[i] = (idx >= 0 && idx < vcount) ? idx : 0;
            }

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = positions;
            arrays[(int)Mesh.ArrayType.Normal] = normals;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Index] = indices;

            Mesh.ArrayFormat flags = 0;
            if (qpos != null && BakeAutospriteCustoms(surface, qpos, autospriteAxial!.Value)
                    is (float[] c0, float[] c1))
            {
                // CUSTOM0 = (quad center, s), CUSTOM1 = (axis, t) — RGBA float, read by the deform
                // vertex shader (AutospriteShaderGen). The flags word declares the custom formats.
                arrays[(int)Mesh.ArrayType.Custom0] = c0;
                arrays[(int)Mesh.ArrayType.Custom1] = c1;
                flags = (Mesh.ArrayFormat)(
                    ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
                    ((ulong)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift));
            }
            mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays, flags);

            if (material is not null)
                mesh.SurfaceSetMaterial(surfaceIndex, material);
            surfaceIndex++;
        }

        return mesh;
    }

    internal static (float[], float[])? BakeAutospriteCustomsInternal(
        Md3Surface surface, System.Numerics.Vector3[] qpos, bool axial)
        => BakeAutospriteCustoms(surface, qpos, axial);

    /// <summary>
    /// Bake the CUSTOM0/1 vertex-attribute arrays for an autosprite surface: per vertex,
    /// <c>(center.xyz, s)</c> and <c>(axis.xyz, t)</c> with center/axis converted to Godot space. Returns
    /// null when the surface isn't quad-shaped after all (the caller then emits plain geometry and the
    /// deform material's CUSTOM reads are zero — the quad simply collapses to its center rather than
    /// rendering garbage; in practice ResolveSurfaces already guarded vcount % 4).
    /// </summary>
    private static bool BakeAutospriteCustomsInto(
        Md3Surface surface, System.Numerics.Vector3[] qpos, bool axial,
        float[] s, float[] t, AutospriteQuads.Quad[] quads, float[] c0, float[] c1)
    {
        int vcount = qpos.Length;
        if (!AutospriteQuads.Bake(qpos, surface.TexCoords, axial, s, t, quads))
            return false;
        for (int v = 0; v < vcount; v++)
        {
            AutospriteQuads.Quad quad = quads[v / 4];
            Vector3 center = Coords.ToGodot(quad.Center);
            Vector3 axis = Coords.ToGodot(quad.Axis);
            int d = v * 4;
            c0[d + 0] = center.X; c0[d + 1] = center.Y; c0[d + 2] = center.Z; c0[d + 3] = s[v];
            c1[d + 0] = axis.X;   c1[d + 1] = axis.Y;   c1[d + 2] = axis.Z;   c1[d + 3] = t[v];
        }
        return true;
    }

    private static (float[], float[])? BakeAutospriteCustoms(
        Md3Surface surface, System.Numerics.Vector3[] qpos, bool axial)
    {
        int vcount = qpos.Length;
        var s = new float[vcount];
        var t = new float[vcount];
        var quads = new AutospriteQuads.Quad[vcount / 4];
        var c0 = new float[vcount * 4];
        var c1 = new float[vcount * 4];
        return BakeAutospriteCustomsInto(surface, qpos, axial, s, t, quads, c0, c1) ? (c0, c1) : null;
    }

    /// <summary>Re-pose each tag marker by interpolating its transform between the two frames.</summary>
    private void PoseTags(int frameA, int frameB, float t)
    {
        foreach ((Md3Tag tag, string _, Marker3D marker) in _tags)
        {
            if (tag.Transforms.Length == 0)
                continue;
            int fa = Math.Clamp(frameA, 0, tag.Transforms.Length - 1);
            int fb = Math.Clamp(frameB, 0, tag.Transforms.Length - 1);
            if (fa == fb || t <= 0f)
            {
                marker.Transform = TagTransform(tag.Transforms[fa]);
                continue;
            }
            Md3TagTransform a = tag.Transforms[fa];
            Md3TagTransform b = tag.Transforms[fb];
            Vector3 origin = Coords.ToGodot(System.Numerics.Vector3.Lerp(a.Origin, b.Origin, t));
            var basis = new Basis(
                Coords.ToGodot(System.Numerics.Vector3.Lerp(a.AxisX, b.AxisX, t)),
                Coords.ToGodot(System.Numerics.Vector3.Lerp(a.AxisY, b.AxisY, t)),
                Coords.ToGodot(System.Numerics.Vector3.Lerp(a.AxisZ, b.AxisZ, t))).Orthonormalized();
            marker.Transform = new Transform3D(basis, origin);
        }
    }

    /// <summary>Strip characters Godot disallows in node names (':' '/' '@' '%' and dots).</summary>
    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "Node";
        Span<char> buf = stackalloc char[raw.Length];
        int n = 0;
        foreach (char c in raw)
            buf[n++] = c is ':' or '/' or '@' or '%' or '.' ? '_' : c;
        return new string(buf[..n]);
    }
}
