using System;
using System.IO;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Decor;
using VortexArena.Engine.Simulation;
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
    private DecorRenderer? _runtimeDecorRenderer;
    private EditorDecorUnderstandOverlay? _decorUnderstandOverlay;
    private DecorCompareOverlay? _decorCompareOverlay;
    private bool _decorWorkspaceEventsWired;
    private DecorThemeCatalog? _runtimeDecorCatalog;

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
            Path.Combine(ProjectSettings.GlobalizePath("res://"), "data", "decor", "themes"),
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

        _editorHudShell.SyncDecorateWorkspace(_editor, Menu.MenuState.Cvars, _camera);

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

    private void OnDecorSolutionChanged(DecorSolution? solution)
    {
        EnsureEditorDecorNodes();
        if (_editorDecorRenderer is null)
            return;

        VmapDocument? doc = _editor?.Document;
        bool keepCustomLights = doc?.Decor.Recipe.KeepCustomLights ?? false;
        _editorDecorRenderer.ApplySolution(
            solution,
            doc: doc,
            assets: _assets?.Assets,
            worldEnvironment: _worldEnv,
            sceneSun: null,
            keepCustomLights: keepCustomLights);

        if (_decorCompareOverlay is not null)
        {
            _decorCompareOverlay.SetThemeLabel(solution?.ThemeId, solution?.VariantId);
            _decorCompareOverlay.SetFairnessSummary(solution?.Fairness);
        }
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
    /// Re-bind theme atmosphere (skybox, sun, ambient, fog) onto the runtime <see cref="DecorRenderer"/>
    /// once <see cref="AddLight"/> has created <see cref="_worldEnv"/> and <see cref="_sceneSun"/>.
    /// </summary>
    private void BindRuntimeDecorAtmosphere()
    {
        if (_runtimeDecorRenderer is not null && GodotObject.IsInstanceValid(_runtimeDecorRenderer)
            && (_worldEnv is not null || _sceneSun is not null))
        {
            _runtimeDecorRenderer.BindSceneAtmosphere(_worldEnv, _sceneSun);
        }
    }

    /// <summary>
    /// Runtime procedural decoration attachment on normal <c>.vmap</c> boot (P5 + D17 + D20).
    /// Strictly obeys Decision O5-B: the map's saved recipe decides, with zero player override.
    /// </summary>
    private void AttachVmapRuntimeDecoration(
        VmapDocument doc, VmapBakedCache? baked, string? cacheDir, float unlitAmbientFloor = 0f)
    {
        _runtimeDecorRenderer = null;
        if (_mapRoot is null || _assets?.Assets is null || !DecorRuntimePolicy.ShouldRenderDecoration(doc))
            return;

        DecorThemeCatalog catalog = GetOrLoadRuntimeDecorCatalog();
        DecorSolution? solution = DecorRuntimePolicy.ResolveForRuntime(
            doc,
            catalog,
            out DecorRuntimeResolveInfo info,
            bakedCache: baked,
            cacheDir: cacheDir,
            mapKey: _map,
            populateCache: true,
            warn: msg => Log.Warn($"[DecorRuntime] {msg}"));

        if (solution is null)
            return;

        var renderer = new DecorRenderer { Name = "VmapRuntimeDecorRenderer" };
        _mapRoot.AddChild(renderer);
        _runtimeDecorRenderer = renderer;
        renderer.ApplySolution(
            solution,
            doc: doc,
            assets: _assets.Assets,
            worldEnvironment: _worldEnv,
            sceneSun: _sceneSun,
            keepCustomLights: doc.Decor.Recipe.KeepCustomLights,
            unlitAmbientFloor: unlitAmbientFloor);

        Log.Info($"[DecorRuntime] '{_map}' decorated with '{solution.ThemeId}/{solution.VariantId}' " +
                 $"({solution.Pieces.Count} pieces, {solution.Lights.Count} lights, " +
                 $"{(info.CacheHit ? "baked cache HIT" : "solved live")}, policy={DecorRuntimePolicy.PolicyId}, " +
                 $"unlitFloor={unlitAmbientFloor:0.00})");
    }
}
