using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Decor;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Decor;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Net;

/// <summary>
/// Connects Phase 4/5 Procedural Decoration (<see cref="EditorDecorateWorkspace"/>,
/// <see cref="DecorRenderer"/>, <see cref="EditorDecorUnderstandOverlay"/>,
/// <see cref="DecorCompareOverlay"/>, and <see cref="DecorRuntimePolicy"/> O5-B runtime boot)
/// into <see cref="NetGame"/> with zero extra <c>_Process</c> nodes.
/// </summary>
public partial class NetGame
{
    private DecorRenderer? _editorDecorRenderer;
    private DecorSolution? _openingDecor;
    private EditorDecorUnderstandOverlay? _decorUnderstandOverlay;
    private DecorCompareOverlay? _decorCompareOverlay;
    private bool _decorWorkspaceEventsWired;
    private DecorThemeCatalog? _runtimeDecorCatalog;
    private (VmapDocument Doc, Task<(VmapBakedCache? Cache, string? Dir)> Baked, Task<DecorAhead>? Decor)? _ahead;

    private sealed record DecorAhead(DecorSolution? Solution, DecorRuntimeResolveInfo Info, DecorRenderer.Prepared? Prepared);

    /// <summary>
    /// Read what is stored with a map, and get its decoration ready to upload, while the server and the player's
    /// collision start. <paramref name="collision"/> ends when nothing writes to the document any more.
    /// </summary>
    private void ReadStoredAhead(VmapDocument doc, string hash, Task collision)
    {
        _ahead = null;
        if (IsEditorGametype || _dedicatedSlim || _isHeadless || _assets is null || _runtimeCompilerWorld is not null)
            return;
        var baked = Task.Run(() =>
        {
            var cache = LoadVmapBakedCache(hash, out string? dir);
            return (cache, dir);
        });
        _ahead = (doc, baked, MapLighting.Read(doc).Path != LightingPath.Q3Map2 && DecorRuntimePolicy.ShouldRenderDecoration(doc)
            ? Task.Run(async () =>
            {
                var (cache, dir) = await baked;
                // The map is built from the same cache meanwhile, and a fresh solution is stored in it.
                var solution = ResolveDecoration(doc, cache?.Copy(), dir, hash, out var info, () => collision.Wait());
                if (solution is null) return new DecorAhead(null, info, null);
                collision.Wait();
                var lighting = MapLighting.Read(doc);
                bool reflections = DecorRenderer.MirrorsRooms(lighting) && !doc.Decor.Recipe.KeepCustomLights;
                return new DecorAhead(solution, info, DecorRenderer.Prepared.Build(solution, doc, lighting, reflections,
                    info.CacheHit ? cache : null, background: true));
            })
            : null);
    }

    private DecorSolution? ResolveDecoration(VmapDocument doc, VmapBakedCache? baked, string? cacheDir, string hash,
        out DecorRuntimeResolveInfo info, Action? beforeSolving = null) => DecorRuntimePolicy.ResolveForRuntime(
            doc,
            GetOrLoadRuntimeDecorCatalog(),
            out info,
            bakedCache: baked,
            cacheDir: cacheDir,
            mapKey: _map,
            populateCache: true,
            warn: msg => Log.Warn($"[DecorRuntime] {msg}"),
            documentHashBeforeCollision: hash,
            beforeSolving: beforeSolving);

    private DecorThemeCatalog GetOrLoadRuntimeDecorCatalog()
    {
        if (_runtimeDecorCatalog is not null)
            return _runtimeDecorCatalog;

        string shippedDir = ResolveShippedDecorThemesDir();
        string userDir = UserPaths.Resolve("decor/themes");
        _runtimeDecorCatalog = Directory.Exists(shippedDir) || Directory.Exists(userDir)
            ? DecorThemeCatalog.LoadFromDirectories(new[] { shippedDir, userDir })
            : DecorThemeCatalog.Empty;
        return _runtimeDecorCatalog;
    }

    private static string ResolveShippedDecorThemesDir()
    {
        string[] candidates =
        {
            Path.Combine(DataPaths.ContentRoot, "decor", "themes"),
            Path.Combine(Directory.GetCurrentDirectory(), "data", "decor", "themes"),
            Path.Combine(AppContext.BaseDirectory, "data", "decor", "themes"),
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            if (Directory.Exists(candidates[i]))
                return candidates[i];
        }
        return candidates[0];
    }

    /// <summary>
    /// Synchronize the live Decorate workspace (D10, D15, D16, D3, D21) with the 3D scene's
    /// <see cref="DecorRenderer"/>, <see cref="EditorDecorUnderstandOverlay"/>, and
    /// <see cref="DecorCompareOverlay"/>. Called from <see cref="UpdateInfoMessages"/>; zero <c>_Process</c>.
    /// </summary>
    private void SyncEditorDecorateIntegration()
    {
        if (_editorHudShell is null)
            return;

        if (!_decorWorkspaceEventsWired && IsEditorGametype)
        {
            _decorWorkspaceEventsWired = true;
            EnsureEditorDecorNodes();
            WireDecorateWorkspaceEvents(_editorHudShell.DecorateWorkspace);
        }

        var workspace = _editorHudShell.DecorateWorkspace;
        workspace.MaintainLighting = IsEditorGametype && _lighting.Path == LightingPath.Enhanced &&
            DecorRuntimePolicy.ShouldRenderDecoration(_editor?.Document);
        if (_openingDecor is { } saved && _editor?.Document is { } doc)
        {
            _openingDecor = null;
            if (workspace.MaintainLighting && ReferenceEquals(doc, _preloadedEditorDoc) &&
                VmapBuildCache.ComputeDocumentHash(doc) == _afterCollisionHash)
            {
                workspace.OpenSavedLighting(_editor, saved);
                Log.Info($"[MapLighting] editor applied {saved.ThemeId}/{saved.VariantId} ({saved.Pieces.Count} pieces)");
            }
        }
        _editorHudShell.SyncDecorateWorkspace(_editor, Menu.MenuState.Cvars, _camera);
        if (_editorDecorRenderer?.ContinueBuild(DecorBuildBudgetMs) == true) LabelShownDecor();
        CaptureGate.DecorPending = workspace.MaintainLighting &&
            (workspace.LightingPending || _editorDecorRenderer?.Building == true);

        if (_decorCompareOverlay is not null && GodotObject.IsInstanceValid(_decorCompareOverlay))
        {
            _decorCompareOverlay.ApplyHudScale(_editorHudShell.HudScale);
            _decorCompareOverlay.SetInteractive(IsEditorGametype && _editorHudShell.Cursor.PointerVisible);
        }
    }

    private void EnsureEditorDecorNodes()
    {
        if (_editorDecorRenderer is null || !GodotObject.IsInstanceValid(_editorDecorRenderer))
        {
            _editorDecorRenderer = new DecorRenderer { Name = "EditorDecorRenderer" };
            AddChild(_editorDecorRenderer);
        }

        if (_decorUnderstandOverlay is null || !GodotObject.IsInstanceValid(_decorUnderstandOverlay))
        {
            _decorUnderstandOverlay = new EditorDecorUnderstandOverlay { Name = "EditorDecorUnderstandOverlay" };
            AddChild(_decorUnderstandOverlay);
        }

        if (_decorCompareOverlay is null || !GodotObject.IsInstanceValid(_decorCompareOverlay))
        {
            _decorCompareOverlay = new DecorCompareOverlay { Name = "EditorDecorCompareOverlay" };
            _decorCompareOverlay.BindRenderer(_editorDecorRenderer);
            if (_editorHudShell is not null)
                _editorHudShell.AddChild(_decorCompareOverlay);
        }
    }

    private void WireDecorateWorkspaceEvents(EditorDecorateWorkspace ws)
    {
        ws.SolutionChanged += OnDecorSolutionChanged;
        ws.UnderstandStateChanged += OnDecorUnderstandStateChanged;
        ws.CompareModeRequested += OnDecorCompareModeRequested;
        ws.SolidViewRequested += OnDecorSolidViewRequested;
    }

    private void OnDecorSolutionChanged(DecorSolution? solution, DecorRenderer.Prepared? prepared)
    {
        EnsureEditorDecorNodes();
        if (_editorDecorRenderer is null)
            return;

        VmapDocument? doc = _editor?.Document;
        if (solution != null && MapLighting.Read(doc).Path == LightingPath.Q3Map2)
        {
            _editorHudShell?.ShowStatusToast("Generated decoration requires Enhanced or Original lighting.",
                EditorTone.Warn, 7);
            solution = null;
        }
        bool keepCustomLights = doc?.Decor.Recipe.KeepCustomLights ?? false;
        _editorDecorRenderer.ApplySolution(
            solution,
            prepared,
            doc: doc,
            assets: _assets?.Assets,
            worldEnvironment: _worldEnv,
            sceneSun: null,
            keepCustomLights: keepCustomLights,
            // Without prepared data this frame pauses anyway, as when a saved map opens.
            overFrames: prepared is not null);
        if (!_editorDecorRenderer.Building) LabelShownDecor();
    }

    // Main-thread time a frame spends on a theme that is being uploaded behind the present one.
    private const double DecorBuildBudgetMs = 4;

    private void LabelShownDecor()
    {
        var solution = _editorDecorRenderer?.CurrentSolution;
        _decorCompareOverlay?.SetThemeLabel(solution?.ThemeId, solution?.VariantId);
        _decorCompareOverlay?.SetFairnessSummary(solution?.Fairness);
    }

    private void OnDecorUnderstandStateChanged(
        InterpretedMap? map,
        bool visible,
        float cutawayZ,
        bool colorblind,
        string? highlightedTargetKey)
    {
        EnsureEditorDecorNodes();
        _decorUnderstandOverlay?.Sync(map, visible, cutawayZ, colorblind, highlightedTargetKey);
        _editorDecorRenderer?.ApplyCutaway(visible && float.IsFinite(cutawayZ), cutawayZ);
    }

    private void OnDecorCompareModeRequested(string modeToken, float splitX)
    {
        EnsureEditorDecorNodes();
        if (_editorDecorRenderer is null)
            return;

        DecorCompareMode mode = (modeToken ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "original" or "hold_c" or "holdoriginal" => DecorCompareMode.OriginalHoldC,
            "split" or "split_v" or "splitwipe" => DecorCompareMode.SplitWipeV,
            "solid" or "solidcollision" => DecorCompareMode.SolidCollisionView,
            _ => DecorCompareMode.Decorated,
        };
        _editorDecorRenderer.SetCompareMode(mode, splitX);
        _decorCompareOverlay?.SetCompareMode(mode, splitX);
    }

    private void OnDecorSolidViewRequested(bool enabled)
    {
        EnsureEditorDecorNodes();
        if (_editorDecorRenderer is null)
            return;

        DecorCompareMode mode = enabled ? DecorCompareMode.SolidCollisionView : DecorCompareMode.Decorated;
        _editorDecorRenderer.SetCompareMode(mode);
        _decorCompareOverlay?.SetCompareMode(mode);
    }

    /// <summary>
    /// Runtime procedural decoration attachment on normal <c>.vmap</c> boot (P5 + D17 + D20).
    /// Strictly obeys Decision O5-B: the map's saved recipe decides, with zero player override.
    /// </summary>
    private void AttachVmapRuntimeDecoration(VmapDocument doc, VmapBakedCache? baked, string? cacheDir, string documentHash)
    {
        if (_mapRoot is null || _assets?.Assets is null || MapLighting.Read(doc).Path == LightingPath.Q3Map2 ||
            !DecorRuntimePolicy.ShouldRenderDecoration(doc))
            return;

        using var decor = LoadTimeline.Phase("decor.resolve+upload");
        DecorAhead read;
        if (_ahead is { Decor: { } ahead } && ReferenceEquals(_ahead.Value.Doc, doc))
            using (LoadTimeline.Phase("decor.wait"))
                read = ahead.GetAwaiter().GetResult();
        else
            using (LoadTimeline.Phase("decor.resolve"))
                read = new(ResolveDecoration(doc, baked, cacheDir, documentHash, out var resolved), resolved, null);
        _ahead = null;
        var (solution, info, prepared) = read;

        if (solution is null)
            return;

        if (IsEditorGametype && MapLighting.Read(doc).Path != LightingPath.Legacy)
        {
            // The editor hides the runtime world. Give its renderer the saved
            // lighting instead of running a second sun and fixture rig underneath.
            _openingDecor = solution;
            Log.Info($"[MapLighting] editor decor {(info.CacheHit ? "cache HIT" : "solved live")}");
            return;
        }

        using var upload = LoadTimeline.Phase("decor.upload");
        var renderer = new DecorRenderer { Name = "VmapRuntimeDecorRenderer" };
        _mapRoot.AddChild(renderer);
        renderer.ApplySolution(
            solution,
            prepared,
            doc: doc,
            assets: _assets.Assets,
            worldEnvironment: _worldEnv,
            sceneSun: null,
            keepCustomLights: doc.Decor.Recipe.KeepCustomLights,
            baked: info.CacheHit ? baked : null);

        Log.Info($"[DecorRuntime] '{_map}' decorated with '{solution.ThemeId}/{solution.VariantId}' " +
                 $"({solution.Pieces.Count} pieces, {solution.Lights.Count} lights, " +
                 $"{(info.CacheHit ? "baked cache HIT" : "solved live")}, policy={DecorRuntimePolicy.PolicyId})");
    }
}
