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
using BspData = VortexArena.Formats.Bsp.BspData;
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
    private VmapDocumentSnapshot.IncrementalCapture? _lightingCapture;
    private Task<(VmapLightmapAtlas? Atlas, CompiledLight? Compiler, string Hash, string Message)>? _lightingJob;
    private CompiledLight? _editorCompiler;
    private VmapBakedCache? _openingCompilerCache;
    private string? _previewHash;
    private BspData? _runtimeCompilerWorld;
    private BspData? LightingBsp => _editorCompiler?.World ?? _runtimeCompilerWorld ?? _bsp;
    private bool _compilerRejected;
    private ulong _snapshotAt;
    private bool _ignoreLightCache;
    private int _lightingGeneration;
    private bool _themeLit;
    private bool _decorEditedSincePreview;   // the baked light still fits, only the document's hash moved on
    private string _litSky = "";      // the light of the procedural sky that the preview shows or is making
    private string _bakedSky = "";    // the same for the retained bake of Original lighting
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
            Log.Info($"editor_lighting {MapLighting.Usage} (current {MapLighting.Read(doc)})");
            return;
        }
        if (_editor.CommitOp(new SetEntityKeyOp(world.Id, MapLighting.Key, value)))
        {
            if (!_editor.LastOpDeferred) _editor.BumpGeometryVersion();
            Log.Info($"[MapLighting] requested {value}. Save the map to keep the setting.");
        }
    }

    private void BindModelGrid()
    {
        var grid = LightingBsp?.LightGrid;
        // The prewarmed texture was built from the shipped .bsp, so it only fits that map's own grid.
        _loadPrewarmer?.WaitLightGrid();
        Client.ModelLighting.ApplyMap(grid,
            grid is not null && ReferenceEquals(grid, _bsp?.LightGrid) ? _loadPrewarmer?.PreloadedLightGrid : null);
        if (_render is not null && GodotObject.IsInstanceValid(_render) && _render.FakeShadows is not null)
            _render.FakeShadows.Grid = grid;
    }

    private void ResetMapLighting()
    {
        CaptureGate.AtlasPending = false;
        _cancelLighting?.Cancel();
        _cancelLighting?.Dispose();
        _cancelLighting = null;
        _lightingCapture = null;
        _lightingJob = null;
        _snapshotAt = 0;
        Vmap.VmapMapBuilder.CancelRecolor();
        _lightingDoc = null;
        _mapAtlas = null;
        _previewHash = null;
        _decorEditedSincePreview = false;
        if (_editorCompiler != null)
        {
            _editorCompiler = null;
            BindModelGrid();
        }
        _lighting = default;
        _themeLit = false;
        _lightingGeneration++;
    }

    // Polled inside the existing editor tick. A job never touches a mutable document,
    // a Godot resource or the legacy global bake. Only the current job can publish.
    private void SyncMapLighting(bool lit)
    {
        if (_editor?.Document is not { } doc) return;
        var revision = (_editor.GeometryVersion, _editor.Session?.GeometryVersion ?? 0,
            _editor.BlockVersion, doc.Decor.DecorVersion, _editor.BlendVersion, lit);
        string sky = SkyBake.Signature(doc);
        if (ReferenceEquals(doc, _lightingDoc) && revision == _lightingRevision)
        {
            if (sky != _litSky)
            {
                _litSky = sky;
                // The shapes are the same, so the old light stays on screen until the new one is ready.
                if (_lighting.Path == LightingPath.Enhanced && !_themeLit)
                {
                    _cancelLighting?.Cancel();
                    _cancelLighting?.Dispose();
                    _cancelLighting = null;
                    _lightingCapture = null;
                    _lightingJob = null;
                    _snapshotAt = Godot.Time.GetTicksMsec() + 400; // capture-audit: map editor lighting debounce; editor-only
                }
            }
            if (_lightingCapture is not null)
            {
                if (_lightingCapture.Step())
                {
                    VmapDocumentSnapshot snap = _lightingCapture.Result!;
                    _lightingCapture = null;
                    LaunchMapLightingJob(doc, snap);
                }
            }
            else if (_snapshotAt != 0 && Godot.Time.GetTicksMsec() >= _snapshotAt) // capture-audit: map editor lighting debounce; editor-only
            {
                StartMapLightingJob(doc);
            }
            if (_lightingJob is { IsCompleted: true } done)
            {
                var result = done.GetAwaiter().GetResult();
                _lightingJob = null;
                _mapAtlas = result.Atlas;
                _editorCompiler = result.Compiler;
                _previewHash = result.Hash;
                if (_editorCompiler != null)
                    BindModelGrid();
                else if (_lighting.Path == LightingPath.Q3Map2)
                    _editorHudShell?.ShowStatusToast(result.Message, Editor.Hud.EditorTone.Warn, 7);
                _lightingGeneration++;
                Log.Info($"[MapLighting] {result.Message}");
            }
            return;
        }

        _litSky = sky;
        bool wasAuthored = _lighting.Path != LightingPath.Legacy;
        bool sameMap = ReferenceEquals(doc, _lightingDoc);
        var settings = lit ? MapLighting.Read(doc) : default;
        bool themeLit = ThemeReplacesLights(doc, settings);
        // A theme that supplies every light leaves nothing to bake, so building goes on in the world that is on screen.
        if (sameMap && themeLit && _themeLit && settings.Equals(_lighting) && !_ignoreLightCache)
        {
            _lightingRevision = revision;
            return;
        }
        // The map's own light is baked without the decoration, so moving a plant or going from one theme that supplies
        // every light to another leaves it valid. Without this every such edit would build the whole world again.
        if (ReferenceEquals(doc, _lightingDoc) && settings.Path == LightingPath.Enhanced && settings.Equals(_lighting) &&
            themeLit == _themeLit && !_ignoreLightCache &&
            revision == _lightingRevision with { Item4 = revision.DecorVersion })
        {
            _lightingRevision = revision;
            _decorEditedSincePreview = true;
            return;
        }
        if (!wasAuthored && settings.Path == LightingPath.Legacy)
        {
            _lightingDoc = doc;
            _lightingRevision = revision;
            return;
        }
        // Already displaying the live unbaked editable world for this exact authored lighting mode while
        // waiting on a debounced preview/compile: reschedule the background job without bumping
        // _lightingGeneration so small geometry edits take the incremental dirty-cell path instead of
        // tearing down and rebuilding all brushes on every edit.
        if (sameMap && settings.Path != LightingPath.Legacy && settings.Equals(_lighting)
            && themeLit == _themeLit && !_ignoreLightCache && _mapAtlas is null && _editorCompiler is null)
        {
            _cancelLighting?.Cancel();
            _cancelLighting?.Dispose();
            _cancelLighting = null;
            _lightingCapture = null;
            _lightingJob = null;
            _snapshotAt = 0;
            _lightingDoc = doc;
            _lightingRevision = revision;
            _decorEditedSincePreview = false;
            if (settings.Path == LightingPath.Q3Map2)
            {
                _editorDecorRenderer?.Clear();
                if (DecorRuntimePolicy.ShouldRenderDecoration(doc))
                {
                    _editorHudShell?.ShowStatusToast("Generated decoration requires Enhanced or Original lighting.",
                        Editor.Hud.EditorTone.Warn, 7);
                    return;
                }
            }
            if (!themeLit)
                _snapshotAt = Godot.Time.GetTicksMsec() + 240; // capture-audit: map-editor lighting preview debounce (never runs in capture)
            return;
        }
        ResetMapLighting();
        _themeLit = themeLit;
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
            Vmap.VmapMapBuilder.CancelRecolor();
            // A finished bake outlives a style that brings its own lights: removing the style shows it again.
            if (!sameMap)
                EditorLightBake.CacheReset();
        }
        if (settings.Path == LightingPath.Legacy || themeLit)
        {
            _ignoreLightCache = false;
            return;
        }
        if (settings.Path == LightingPath.Q3Map2)
        {
            _editorDecorRenderer?.Clear();
            if (DecorRuntimePolicy.ShouldRenderDecoration(doc))
            {
                _editorHudShell?.ShowStatusToast("Generated decoration requires Enhanced or Original lighting.",
                    Editor.Hud.EditorTone.Warn, 7);
                return;
            }
        }
        // Coalesce a drag before serializing a potentially large editable map.
        _snapshotAt = Godot.Time.GetTicksMsec() + 240; // capture-audit: map editor lighting debounce; editor-only
    }

    // Original lighting is made again only when the mapper asks for it. A new sky turns the real-time sun at once.
    private void SyncSkySun()
    {
        if (_editorLights is not { } rig || _editor?.Document is not { } doc || _assets is null
            || _lighting.Path != LightingPath.Legacy || SkyBake.Signature(doc) == rig.SkySignature)
            return;
        rig.UpdateSun(doc, _assets.Assets, Menu.MenuState.Cvars);
    }

    /// <summary>The sun in the shader of the map's own sky, which its existing shadows follow.</summary>
    private (float Azimuth, float Elevation)? MapSunOfEditedMap()
        => _editor?.Document is { } doc && _assets is not null && EditorLighting.MapSun(doc, _assets.Assets).Sun is { } sun
            ? (sun.Degrees, sun.Elevation) : null;

    private void StartMapLightingJob(VmapDocument doc)
    {
        _snapshotAt = 0;
        if (doc.Brushes.Count >= VmapDocumentSnapshot.IncrementalCaptureThreshold)
        {
            _lightingCapture = new VmapDocumentSnapshot.IncrementalCapture(doc);
            if (_lightingCapture.Step())
            {
                VmapDocumentSnapshot snap = _lightingCapture.Result!;
                _lightingCapture = null;
                LaunchMapLightingJob(doc, snap);
            }
            return;
        }
        LaunchMapLightingJob(doc, VmapDocumentSnapshot.Capture(doc));
    }

    private void LaunchMapLightingJob(VmapDocument doc, VmapDocumentSnapshot docSnapshot)
    {
        _decorEditedSincePreview = false;
        var settings = _lighting;
        bool force = _ignoreLightCache;
        _ignoreLightCache = false;
        string? path = EditorBakePath();
        string? diskHash = ReferenceEquals(doc, _preloadedEditorDoc) ? _beforeCollisionHash : null;
        string? loadedHash = _afterCollisionHash;
        var packaged = _openingCompilerCache;
        _cancelLighting = new();
        var token = _cancelLighting.Token;
        Log.Info($"[MapLighting] {settings.Path} preview at {settings.Luxel} units");
        _lightingJob = Task.Run<(VmapLightmapAtlas?, CompiledLight?, string, string)>(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                VmapDocument copy = docSnapshot.Hydrate(token);
                token.ThrowIfCancellationRequested();
                string current = VmapBuildCache.ComputeDocumentHash(copy);
                string hash = diskHash != null && current == loadedHash ? diskHash : current;
                VmapBakedCache? cached = null;
                if (path != null && (!force || settings.Path == LightingPath.Q3Map2))
                    VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(path), hash, out cached, out _);
                if (settings.Path == LightingPath.Q3Map2)
                {
                    var compiler = CompiledLight.Load(copy, cached ?? packaged, hash);
                    return (null, compiler, current, $"editor loaded q3map2 ({compiler.World.Faces.Length} faces)");
                }
                if (MapBake.Cached(cached, hash, settings) is { } atlas)
                    return (atlas, null, current, "loaded native Enhanced atlas");
                token.ThrowIfCancellationRequested();
                var baked = new MapBake(copy).Bake(copy, token);
                return (baked, null, current, $"native Enhanced preview, {baked.Charts.Count} charts");
            }
            catch (OperationCanceledException) { return (null, null, "", "cancelled"); }
            catch (Exception e)
            {
                return (null, null, "", settings.Path == LightingPath.Q3Map2
                    ? $"q3map2 unavailable. {e.Message}" : $"live fallback, bake failed. {e.Message}");
            }
        });
    }

    private string? EditorBakePath() => _resolvedVmap.IsFileSystemPath ? _resolvedVmap.Path : VmapService.FindPackage(_map);

    // Returns false only when the saved document still needs a q3map2 bake.
    private bool SaveMapLighting(VmapDocument doc, string path)
    {
        var settings = MapLighting.Read(doc);
        bool compatibility = settings.Path == LightingPath.Q3Map2;
        string hash = VmapBuildCache.ComputeDocumentHash(doc);
        string dir = VmapBuildCache.CacheDirFor(path);
        VmapBuildCache.TryLoadBaked(dir, hash, out var existing, out _);
        var cache = existing ?? new VmapBakedCache { DocumentHash = hash };
        cache.DocumentHash = hash;
        bool dirty = false;

        bool current = (hash == _previewHash || _decorEditedSincePreview) && ReferenceEquals(doc, _lightingDoc) && _editor != null &&
            _lightingRevision == (_editor.GeometryVersion, _editor.Session?.GeometryVersion ?? 0,
                _editor.BlockVersion, doc.Decor.DecorVersion, _editor.BlendVersion, true);
        if (compatibility || _mapAtlas is { HasLightmapPages: true })
        {
            var compiler = current ? _editorCompiler : null;
            if (compatibility && compiler == null)
            {
                // Save As must carry an unchanged bake even with preview turned off
                // or while the editor's background reader is still pending.
                if (!ReferenceEquals(doc, _preloadedEditorDoc) || hash != _afterCollisionHash ||
                    _beforeCollisionHash == null || DecorRuntimePolicy.ShouldRenderDecoration(doc)) return false;
                VmapBakedCache? original = null;
                if (EditorBakePath() is { } source)
                    VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(source), _beforeCollisionHash, out original, out _);
                try { compiler = CompiledLight.Load(doc, original ?? _openingCompilerCache, _beforeCollisionHash); }
                catch (Exception e)
                {
                    Log.Warn($"[MapLighting] Could not transfer the original cache. {e.Message}");
                    return false;
                }
            }
            if (compiler != null)
            {
                compiler.Store(cache);
                dirty = true;
            }
            else if (!compatibility && current && _mapAtlas is { HasLightmapPages: true })
            {
                cache.SetBlob(VmapBakedCache.LightmapsBlob, _mapAtlas.Serialize(), MapBake.BlobVersion);
                dirty = true;
            }
        }

        // Persist the editor's already-solved decoration and radiance blobs so playtesting
        // a freshly saved map gets an immediate baked cache hit.
        if (!compatibility && DecorRuntimePolicy.ShouldRenderDecoration(doc) && _editor != null
            && _editorHudShell?.HasDecorateWorkspace == true
            && _editorHudShell.DecorateWorkspace.CurrentSolutionForSave(_editor, doc) is { } solved)
        {
            bool rendererMatches = _editorDecorRenderer is { Building: false } dr
                && ReferenceEquals(dr.CurrentSolution, solved)
                && dr.CurrentMapLighting.Equals(settings);
            DecorRadiance? precomputedRadiance = rendererMatches ? _editorDecorRenderer!.CurrentRadianceCapture : null;
            IReadOnlyList<DecorSkinBatch>? skins = rendererMatches && _editorDecorRenderer!.CurrentSkins.Count > 0
                ? _editorDecorRenderer.CurrentSkins
                : null;
            if (DecorRuntimePolicy.TryPopulateBakedCache(
                cache, doc, GetOrLoadRuntimeDecorCatalog(), solved, hash,
                precomputedRadiance: precomputedRadiance,
                skins: skins,
                warn: msg => Log.Warn($"[MapLighting] {msg}")))
            {
                dirty = true;
            }
        }

        if (!compatibility)
        {
            var bakeOptions = new VmapOccluderBakeOptions
            {
                IsOpaqueMaterial = _assets?.Assets is { } assetSystem
                    ? mat => Vmap.VmapMapBuilder.IsOpaqueOccluderMaterial(assetSystem, mat)
                    : null,
            };
            if (VmapOccluderBaker.TryBakeToCache(doc, cache, bakeOptions))
                dirty = true;
        }

        if (dirty)
            VmapBuildCache.SaveBaked(dir, hash, cache);
        return true;
    }

    // Reject stale or incomplete compiler assets before joining a match. Keep
    // the editor usable so the author can repair and export an unfinished map.
    private bool PrepareCompilerWorld()
    {
        _runtimeCompilerWorld = null;
        if (_vmapDoc == null || IsEditorGametype || _dedicatedSlim ||
            MapLighting.Read(_vmapDoc).Path != LightingPath.Q3Map2) return true;
        try
        {
            if (DecorRuntimePolicy.ShouldRenderDecoration(_vmapDoc))
                throw new InvalidDataException("Generated decoration requires Enhanced or Original lighting.");
            var cache = LoadVmapBakedCache(_vmapDocHash!, out _);
            _runtimeCompilerWorld = CompiledLight.Load(_vmapDoc, cache, _vmapDocHash!).World;
            Log.Info($"[MapLighting] q3map2 compiler HIT ({_runtimeCompilerWorld.Faces.Length} faces, " +
                $"{_runtimeCompilerWorld.Lightmaps.Length} pages, {_runtimeCompilerWorld.LightGrid?.CellCount ?? 0} probes)");
            return true;
        }
        catch (Exception ex)
        {
            _compilerRejected = true;
            GD.PrintErr($"[MapLighting] Cannot play '{_map}' in q3map2 mode. {ex.Message}");
            Callable.From(() =>
            {
                if (!IsInsideTree()) return;
                if (_isHeadless || Menu.MenuCommand.Disconnect == null) GetTree()?.Quit(ExitMapNotFound);
                else Menu.MenuCommand.Disconnect.Invoke();
            }).CallDeferred();
            return false;
        }
    }

    private bool EditorSurfaceFilterActive() => _editor == null || _editor.IncludeToolBrushes ||
        _editor.Visibility.HasKindFilters || _editor.Visibility.HiddenGroups.Count != 0 ||
        _editor.Visibility.HasRegion || _editor.Visibility.ExplicitHiddenCount != 0;

    private static bool ThemeReplacesLights(VmapDocument doc, MapLighting settings)
        => settings.Path == LightingPath.Enhanced && DecorRuntimePolicy.ShouldRenderDecoration(doc)
            && !doc.Decor.Recipe.KeepCustomLights;

    private bool _hasRuntimeAtlas;

    private VmapLightmapAtlas? RuntimeAtlas(VmapDocument doc, VmapBakedCache? cache, string hash, MapLighting settings)
    {
        if (settings.Path != LightingPath.Enhanced || ThemeReplacesLights(doc, settings)) return null;
        if (MapBake.Cached(cache, hash, settings) is { } atlas)
        {
            Log.Info($"[MapLighting] native {settings.Path} atlas HIT ({atlas.Charts.Count} charts)");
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
        if (_mapRoot == null || _vmapDoc == null || IsEditorGametype) return;
        var sun = GetNodeOrNull<DirectionalLight3D>("Sun");
        var lighting = MapLighting.Read(_vmapDoc);
        if (lighting.Path != LightingPath.Legacy)
        {
            if (sun != null && _hasRuntimeAtlas)
                sun.LightCullMask &= ~EditorLighting.WorldLayers;
            // Players and items stand in the same sun as the lightmaps.
            if (sun != null && _hasRuntimeAtlas && SkyBake.Of(_vmapDoc)?.Sun is { } lamp)
            {
                var to = new Vector3(lamp.ToLight.X, lamp.ToLight.Z, -lamp.ToLight.Y);
                sun.LookAtFromPosition(Vector3.Zero, -to, Mathf.Abs(to.Y) > .99f ? Vector3.Right : Vector3.Up);
            }
        }
        if (_mapRoot.GetNodeOrNull<DecorRenderer>("VmapRuntimeDecorRenderer") is { } decor)
        {
            decor.BindSceneAtmosphere(_worldEnv, sun);
            if (_worldEnv != null)
            {
                Client.SceneLightingSettings.NoteSkyChanged(_worldEnv.Sky);
                Client.SceneLightingSettings.NoteMapFogChanged();
            }
        }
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
                LightCullMask = shadow ? 0xFFFFFu : 0xFFFFFu & ~EditorLighting.WorldLayers,
                DistanceFadeEnabled = true, DistanceFadeBegin = 1800, DistanceFadeLength = 600,
            };
            if (shadow) EnhancedShadows.Local(light, settings);
            root.AddChild(light);
        }
    }
}
