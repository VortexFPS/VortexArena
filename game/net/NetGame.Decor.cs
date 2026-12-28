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
using VortexArena.Game.Console;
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
                var decorCache = cache?.Copy() ?? new VmapBakedCache { DocumentHash = hash };
                var solution = ResolveDecoration(doc, decorCache, dir, hash, out var info, () => collision.Wait());
                if (solution is null) return new DecorAhead(null, info, null, null);
                collision.Wait();
                var lighting = MapLighting.Read(doc);
                bool reflections = DecorRenderer.MirrorsRooms(lighting) && !doc.Decor.Recipe.KeepCustomLights;
                var prepared = DecorRenderer.Prepared.Build(solution, doc, lighting, reflections,
                    (info.CacheHit || info.CachePopulated) ? decorCache : null, background: true);
                if (reflections && prepared.Surroundings is { } cap && !prepared.SurroundingsBaked
                    && !string.IsNullOrWhiteSpace(dir))
                {
                    PersistRuntimeRadiance(dir, hash, decorCache, solution, cap, lighting.Quality);
                }
                return new DecorAhead(solution, info, prepared, (info.CacheHit || info.CachePopulated) ? decorCache : null);
            })
            : null);
    }

    private sealed record DecorAhead(DecorSolution? Solution, DecorRuntimeResolveInfo Info, DecorRenderer.Prepared? Prepared, VmapBakedCache? Baked);

    private static void PersistRuntimeRadiance(
        string cacheDir, string hash, VmapBakedCache decorCache, DecorSolution solution, DecorRadiance capture, int quality)
    {
        try
        {
            VmapBuildCache.TryLoadBaked(cacheDir, hash, out VmapBakedCache? existing, out _);
            VmapBakedCache toSave = existing is not null && string.Equals(existing.DocumentHash, hash, StringComparison.Ordinal)
                ? existing
                : decorCache.Copy();
            toSave.DocumentHash = hash;
            if (string.IsNullOrEmpty(toSave.RecipeHash))
                toSave.RecipeHash = decorCache.RecipeHash;
            DecorRadiance.Write(toSave, capture, solution, quality);
            VmapBuildCache.SaveBaked(cacheDir, hash, toSave);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[DecorRuntime] Could not save radiance cache to '{cacheDir}': {ex.Message}");
        }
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
            _editorHudShell.OnDecorateWorkspaceCreated = ws =>
            {
                EnsureEditorDecorNodes();
                WireDecorateWorkspaceEvents(ws);
            };
            if (_editorHudShell.HasDecorateWorkspace)
            {
                EnsureEditorDecorNodes();
                WireDecorateWorkspaceEvents(_editorHudShell.DecorateWorkspace);
            }
        }

        bool maintainLighting = IsEditorGametype && _lighting.Path == LightingPath.Enhanced &&
            DecorRuntimePolicy.ShouldRenderDecoration(_editor?.Document);
        bool needWorkspace = _editorHudShell.HasDecorateWorkspace
            || _editorHudShell.IsDecorateActive
            || maintainLighting
            || _openingDecor is not null;
        if (!needWorkspace)
        {
            CaptureGate.DecorPending = false;
            return;
        }

        var workspace = _editorHudShell.DecorateWorkspace;
        workspace.MaintainLighting = maintainLighting;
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
        SyncDecorateEditing(workspace);
        CaptureGate.DecorPending = workspace.MaintainLighting &&
            (workspace.LightingPending || _editorDecorRenderer?.Building == true);

        if (_decorCompareOverlay is not null && GodotObject.IsInstanceValid(_decorCompareOverlay))
        {
            _decorCompareOverlay.ApplyHudScale(_editorHudShell.HudScale);
            _decorCompareOverlay.SetInteractive(IsEditorGametype && _editorHudShell.Cursor.PointerVisible);
        }
    }

    /// <summary>Where the free pointer is, or was before the right button took the mouse to look around.</summary>
    private Vector2 _decoratePointer;

    /// <summary>
    /// The Decorate workspace is used with a visible pointer, and the movement keys keep flying under it. Not while a text
    /// field wants the keys.
    /// </summary>
    private bool FliesWithPointer => _editorHudShell is
        { IsDecorateActive: true, PointerVisible: true, IsAnyOverlayOpen: false, HasTextInputFocus: false };

    /// <summary>Tells the workspace what the pointer points at and draws what it answers. Runs in the <c>editor.world</c> scope.</summary>
    private void SyncDecorateEditing(EditorDecorateWorkspace workspace)
    {
        if (_editorHudShell is not { IsDecorateActive: true } shell)
        {
            if (workspace.Edit.IsBusy) workspace.Edit.Cancel();
            _editorDecorRenderer?.SyncEdit(null);
            return;
        }

        // The release of a button can go to a menu that opened over the view.
        if (workspace.Edit.IsBusy && !Input.IsMouseButtonPressed(MouseButton.Left)) workspace.ReleaseView();

        if (shell.PointerVisible) _decoratePointer = GetViewport().GetMousePosition();
        bool elsewhere = shell.IsAnyOverlayOpen || UiOwnsInput || ConsoleState.IsOpen || GetTree().Paused ||
            !workspace.Edit.IsBusy && shell.PointerVisible && shell.IsPointOverPanel(_decoratePointer);
        workspace.PointView(elsewhere ? null : DecorateRay(
            Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Shift), Input.IsKeyPressed(Key.Alt)));
        if (_editorDecorRenderer is { } renderer && GodotObject.IsInstanceValid(renderer))
            renderer.SyncEdit(workspace.EditsInView ? workspace.Edit : null);
    }

    private DecorPointer? DecorateRay(bool extend, bool duplicate)
    {
        if (_camera is null || !GodotObject.IsInstanceValid(_camera) || !_camera.IsInsideTree() || _editorHudShell is not { } shell)
            return null;
        Vector2 at = shell.Cursor.IsCursorSessionActive ? _decoratePointer : GetViewport().GetVisibleRect().Size / 2f;
        return new(Coords.ToQuake(_camera.ProjectRayOrigin(at)),
            System.Numerics.Vector3.Normalize(Coords.ToQuake(_camera.ProjectRayNormal(at))), extend, duplicate);
    }

    /// <summary>
    /// The mouse and the editing keys of the Decorate workspace. They never reach the brush editor, whose selection does not
    /// show here. False for what works the same in every workspace: looking around, flying, undo and the bound keys.
    /// </summary>
    private bool HandleDecorateInput(InputEvent @event)
    {
        if (_editorHudShell is not { IsDecorateActive: true } shell)
            return false;
        var workspace = shell.DecorateWorkspace;

        if (@event is InputEventMouseButton mouse)
        {
            if (shell.PointerVisible) _decoratePointer = mouse.Position;
            bool overPanel = shell.PointerVisible && shell.IsPointOverPanel(mouse.Position);
            switch (mouse.ButtonIndex)
            {
                case MouseButton.Left when mouse.Pressed:
                    GetViewport().GuiReleaseFocus();
                    if (!overPanel && DecorateRay(mouse.CtrlPressed || mouse.ShiftPressed, mouse.AltPressed) is { } pointer)
                        workspace.PressView(pointer, mouse.DoubleClick);
                    return true;
                case MouseButton.Left:
                    workspace.ReleaseView(DecorateRay(mouse.CtrlPressed || mouse.ShiftPressed, mouse.AltPressed));
                    return true;
                case MouseButton.WheelUp or MouseButton.WheelDown:
                    int notches = mouse.ButtonIndex == MouseButton.WheelUp ? 1 : -1;
                    if (mouse.Pressed && !overPanel && (shell.Cursor.TemporaryLookHeld || _editorGridKeyHeld ||
                        !workspace.EditsInView || !workspace.Edit.Wheel(notches, mouse.CtrlPressed || mouse.ShiftPressed)))
                        AdjustEditorWheel(notches);
                    return true;
                case MouseButton.Right when !shell.Cursor.IsCursorSessionActive:
                    if (mouse.Pressed) workspace.Edit.Cancel();
                    return true;
                case MouseButton.Middle:
                    return true;
            }
            return false;
        }

        if (@event is not InputEventKey { AltPressed: false } key)
            return false;
        bool editingKey = key.Keycode is Key.Delete or Key.Backspace || !key.CtrlPressed && EditorDigitOf(key.Keycode) >= 0;
        if (key.Pressed && !key.Echo && workspace.HandleKey(key.Keycode, key.CtrlPressed, key.ShiftPressed))
            return true;
        return editingKey;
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
        // An edit of single pieces redraws only the rooms they stand in.
        if (!_editorDecorRenderer.TryApplyEdit(solution))
        {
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
                overFrames: prepared is not null,
                editable: true);
        }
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
    private void AttachVmapRuntimeDecoration(
        VmapDocument doc,
        VmapBakedCache? baked,
        string? cacheDir,
        string documentHash,
        float unlitAmbientFloor = 0f)
    {
        // The metal and the water of the map before this one: a map without decoration keeps its own colours.
        Vmap.VmapMapBuilder.StyleMetal(Vector3.Zero);
        Vmap.VmapLiquids.Style(null, Vector3.Zero, Vector3.Zero);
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
            {
                var decorCache = baked?.Copy() ?? new VmapBakedCache { DocumentHash = documentHash };
                var resolvedSol = ResolveDecoration(doc, decorCache, cacheDir, documentHash, out var resolved);
                read = new(resolvedSol, resolved, null, (resolved.CacheHit || resolved.CachePopulated) ? decorCache : null);
            }
        _ahead = null;
        var (solution, info, prepared, decorBaked) = read;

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
        // Defer scene sky/fog/sun binding until BindRuntimeLighting() runs after AddLight()
        // (listen host) or ApplyMapSky() (--connect client), so the real map environment is
        // captured cleanly and never overwritten by a later sky swap.
        renderer.ApplySolution(
            solution,
            prepared,
            doc: doc,
            assets: _assets.Assets,
            worldEnvironment: null,
            sceneSun: null,
            keepCustomLights: doc.Decor.Recipe.KeepCustomLights,
            baked: decorBaked,
            deferAtmosphere: true,
            unlitAmbientFloor: unlitAmbientFloor);

        Log.Info($"[DecorRuntime] '{_map}' decorated with '{solution.ThemeId}/{solution.VariantId}' " +
                 $"({solution.Pieces.Count} pieces, {solution.Lights.Count} lights, " +
                 $"{(info.CacheHit ? "baked cache HIT" : "solved live")}, policy={DecorRuntimePolicy.PolicyId})");
    }
}
