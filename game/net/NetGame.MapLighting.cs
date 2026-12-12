using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Decor;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Decor;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Net;

public partial class NetGame
{
    private MapLighting _lighting;
    private VmapLightmapAtlas? _mapAtlas;
    private VmapDocument? _lightingDoc;
    private (int Geometry, uint Session, uint Blocks, uint Decor, int Blend, bool Lit) _lightingRevision;
    private CancellationTokenSource? _cancelLighting;
    private Task<(VmapLightmapAtlas? Atlas, int Version, string Message)>? _lightingJob;
    private int _atlasVersion;
    private ulong _snapshotAt;
    private bool _ignoreLightCache;
    private int _lightingGeneration;
    private string? _beforeCollisionHash, _afterCollisionHash;

    private BspCollisionBuilder.Result BuildInitialEditorCollision(VmapDocument doc)
    {
        // Collision can mint "*N" model keys. Accept the disk key only for the
        // exact post-collision snapshot. Any later edit gets its own hash.
        bool check = MapLighting.Read(doc).Path != LightingPath.Legacy;
        _beforeCollisionHash = check ? (ReferenceEquals(doc, _vmapDoc) ? _vmapDocHash : null) ??
            VmapBuildCache.ComputeDocumentHash(doc) : null;
        var collision = EditorWorldCollision.Build(doc, _droppedSubmodels);
        _afterCollisionHash = check ? VmapBuildCache.ComputeDocumentHash(doc) : null;
        return collision;
    }

    private void CmdEditorLighting(IReadOnlyList<string> args)
    {
        if (_editor is not { Active: true, Document: { } doc } || doc.Worldspawn() is not { } world)
        {
            Log.Warn("editor_lighting requires an active editor with a worldspawn");
            return;
        }
        string value = string.Join(" ", args.Skip(1));
        if (!MapLighting.TryParse(value, out _))
        {
            Log.Info($"editor_lighting {MapLighting.Usage} (current {world.Fields.GetValueOrDefault(MapLighting.Key, "legacy")})");
            return;
        }
        if (_editor.CommitOp(new SetEntityKeyOp(world.Id, MapLighting.Key, value)))
        {
            if (!_editor.LastOpDeferred) _editor.BumpGeometryVersion();
            Log.Info($"[MapLighting] requested {value}. Save the map to keep the setting.");
        }
    }

    private void ResetMapLighting()
    {
        CaptureGate.AtlasPending = false;
        _cancelLighting?.Cancel();
        _cancelLighting?.Dispose();
        _cancelLighting = null;
        _lightingJob = null;
        _snapshotAt = 0;
        _lightingDoc = null;
        _mapAtlas = null;
        _lighting = default;
        _lightingGeneration++;
    }

    // Polled inside the existing editor tick. A job never touches a mutable document,
    // a Godot resource or the legacy global bake. Only the current job can publish.
    private void SyncMapLighting(bool lit)
    {
        if (_editor?.Document is not { } doc) return;
        var revision = (_editor.GeometryVersion, _editor.Session?.GeometryVersion ?? 0,
            _editor.BlockVersion, doc.Decor.DecorVersion, _editor.BlendVersion, lit);
        if (ReferenceEquals(doc, _lightingDoc) && revision == _lightingRevision)
        {
            if (_snapshotAt != 0 && Godot.Time.GetTicksMsec() >= _snapshotAt)
                StartMapLightingJob(doc);
            if (_lightingJob is { IsCompleted: true } done)
            {
                var result = done.GetAwaiter().GetResult();
                _lightingJob = null;
                _mapAtlas = result.Atlas;
                _atlasVersion = result.Version;
                _lightingGeneration++;
                Log.Info($"[MapLighting] {result.Message}");
            }
            return;
        }

        bool wasAuthored = _lighting.Path != LightingPath.Legacy;
        var settings = lit ? MapLighting.Read(doc) : default;
        if (!wasAuthored && settings.Path == LightingPath.Legacy)
        {
            _lightingDoc = doc;
            _lightingRevision = revision;
            return;
        }
        ResetMapLighting();
        _lightingDoc = doc;
        _lightingRevision = revision;
        _lighting = settings;
        _editorLightmapAtlas = null;
        _bakeAtlasNextBuild = _bakeShadowsNextBuild = false;
        if (!wasAuthored)
        {
            EditorLightBake.Cancel();
            EditorLightBake.End();
            EditorLightBake.ClearFinished();
            EditorLightBake.TakeFinishedAtlas();
            EditorLightBake.CacheReset();
        }
        if (settings.Path == LightingPath.Legacy || ThemeReplacesLights(doc, settings))
        {
            _ignoreLightCache = false;
            return;
        }
        // Coalesce a drag before serializing a potentially large editable map.
        _snapshotAt = Godot.Time.GetTicksMsec() + 240;
    }

    private void StartMapLightingJob(VmapDocument doc)
    {
        _snapshotAt = 0;
        var settings = _lighting;
        bool force = _ignoreLightCache;
        _ignoreLightCache = false;
        string? path = _resolvedVmap.IsFileSystemPath ? _resolvedVmap.Path : VmapService.FindPackage(_map);
        string? diskHash = ReferenceEquals(doc, _preloadedEditorDoc) ? _beforeCollisionHash : null;
        string? loadedHash = _afterCollisionHash;
        string snapshot = VmapText.Write(doc);
        _cancelLighting = new();
        var token = _cancelLighting.Token;
        Log.Info($"[MapLighting] {settings.Path} preview at {settings.Luxel} units");
        _lightingJob = Task.Run<(VmapLightmapAtlas?, int, string)>(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var copy = VmapText.Read(snapshot);
                string hash = VmapBuildCache.ComputeDocumentHash(copy);
                if (diskHash != null && hash == loadedHash) hash = diskHash;
                if (!force && path != null && VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(path),
                    hash, out var cached, out _) && MapBake.Cached(cached, hash, settings) is { } atlas)
                {
                    int version = cached!.GetBlobVersion(VmapBakedCache.LightmapsBlob);
                    return (atlas, version, $"loaded {AtlasSource(version)} {settings.Path} atlas");
                }
                token.ThrowIfCancellationRequested();
                var baked = new MapBake(copy).Bake(copy, token);
                return (baked, MapBake.BlobVersion, $"native {settings.Path} preview, {baked.Charts.Count} charts (no external compiler)");
            }
            catch (OperationCanceledException) { return (null, 0, "cancelled"); }
            catch (Exception e) { return (null, 0, $"live fallback, bake failed. {e.Message}"); }
        });
    }

    private static string AtlasSource(int version) => version == MapBake.CompiledBlobVersion
        ? "compiler-projected" : "native";

    private void SaveMapLighting(VmapDocument doc, string path)
    {
        if (_mapAtlas is not { HasLightmapPages: true } atlas || !ReferenceEquals(doc, _lightingDoc)
            || _editor == null || _lightingRevision != (_editor.GeometryVersion, _editor.Session?.GeometryVersion ?? 0,
                _editor.BlockVersion, doc.Decor.DecorVersion, _editor.BlendVersion, true)) return;
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        string dir = VmapBuildCache.CacheDirFor(path);
        VmapBuildCache.TryLoadBaked(dir, hash, out var existing, out _);
        var cache = existing ?? new VmapBakedCache();
        // A forced preview of an unchanged map must not replace the offline result.
        if (_atlasVersion != MapBake.CompiledBlobVersion &&
            cache.GetBlobVersion(VmapBakedCache.LightmapsBlob) == MapBake.CompiledBlobVersion &&
            MapBake.Cached(cache, hash, _lighting) != null) return;
        cache.SetBlob(VmapBakedCache.LightmapsBlob, atlas.Serialize(), _atlasVersion);
        VmapBuildCache.SaveBaked(dir, hash, cache);
    }

    private static bool ThemeReplacesLights(VmapDocument doc, MapLighting settings)
        => settings.Path == LightingPath.Enhanced && DecorRuntimePolicy.ShouldRenderDecoration(doc)
            && !doc.Decor.Recipe.KeepCustomLights;

    private bool _hasRuntimeAtlas;

    private VmapLightmapAtlas? RuntimeAtlas(VmapDocument doc, VmapBakedCache? cache, string hash, MapLighting settings)
    {
        if (settings.Path == LightingPath.Legacy || ThemeReplacesLights(doc, settings)) return null;
        if (MapBake.Cached(cache, hash, settings) is { } atlas)
        {
            string source = AtlasSource(cache!.GetBlobVersion(VmapBakedCache.LightmapsBlob));
            Log.Info($"[MapLighting] {source} {settings.Path} atlas HIT ({atlas.Charts.Count} charts)");
            return atlas;
        }
        Log.Warn($"[MapLighting] {settings.Path} cache miss, using native bake without compiler inputs");
        try { return new MapBake(doc).Bake(doc, onLoad: true); }
        catch (InvalidDataException e)
        {
            Log.Warn($"[MapLighting] live fallback. {e.Message}");
            return null;
        }
    }

    private void BindRuntimeLighting()
    {
        if (_mapRoot == null || _vmapDoc == null || IsEditorGametype ||
            MapLighting.Read(_vmapDoc).Path == LightingPath.Legacy) return;
        var sun = GetNodeOrNull<DirectionalLight3D>("Sun");
        if (sun != null && _hasRuntimeAtlas)
            sun.LightCullMask &= ~EditorLighting.WorldLayerMask;
        _mapRoot.GetNodeOrNull<DecorRenderer>("VmapRuntimeDecorRenderer")?.BindSceneAtmosphere(_worldEnv, sun);
    }

    private static void AddLiveLights(Node3D root, VmapDocument doc, MapLighting settings)
    {
        if (settings.Path != LightingPath.Enhanced || ThemeReplacesLights(doc, settings)) return;
        int index = 0;
        foreach (var e in MapEmitter.Read(doc).Where(e => e.LiveOmni).Take(settings.Lights))
        {
            bool shadow = index++ < settings.Shadows;
            var light = new OmniLight3D
            {
                Position = new(e.Origin.X, e.Origin.Z, -e.Origin.Y),
                LightColor = new Color(e.Color.X, e.Color.Y, e.Color.Z).LinearToSrgb(),
                LightEnergy = .4f, LightSpecular = .35f,
                OmniRange = Math.Clamp(MathF.Sqrt(e.Photons) * .36f, 48, 1200),
                OmniAttenuation = 1.65f, ShadowEnabled = shadow,
                // Lights outside the shadow budget illuminate models only.
                LightCullMask = shadow ? 0xFFFFFu : 0xFFFFFu & ~EditorLighting.WorldLayerMask,
                DistanceFadeEnabled = true, DistanceFadeBegin = 1800, DistanceFadeLength = 600,
            };
            root.AddChild(light);
        }
    }
}
