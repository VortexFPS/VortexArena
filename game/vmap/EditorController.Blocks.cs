using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Phase 3 Blocks workspace interaction controller &amp; console commands on <see cref="EditorController"/>
/// (backlog K4, K5, K6, K8):
/// <list type="bullet">
///   <item>Change-gated K4+K8 raycast solver against BOTH <see cref="VmapDocument.Blocks"/> and
///         <see cref="VmapDocument.Brushes"/>.</item>
///   <item>LMB tap break / Hold-LMB Box Break, RMB tap place / Hold-RMB Fill (wheel cycles Solid/Hollow/Frame),
///         MMB eyedropper pick, R rotate / Shift+R slab flip, 1–9 hotbar, E palette, F walk/fly, Z undo.</item>
///   <item>K5 <c>.vbuild</c> saved-build disk persistence and atomic stamping.</item>
///   <item>K6 single-click gameplay pieces, 2-click jump-pad aiming with live ballistic arc preview, and
///         2-click teleporter pairing.</item>
///   <item>K8 block size switching (16 / 32 / 64u) and one-click Convert to Brushes.</item>
/// </list>
/// </summary>
public sealed partial class EditorController
{
    private const string UserBuildsVirtualDir = "user://editor_builds";

    private bool _blocksWorkspaceActive;
    private bool _userBuildsLoaded;
    private NVec3 _lastBlocksOrigin;
    private NVec3 _lastBlocksDir;
    private uint _lastBlocksBlockVer = uint.MaxValue;
    private int _lastBlocksGeomVer = -1;
    private int _lastBlocksStateVer = -1;
    private float _lastBlocksReach = -1f;

    /// <summary>Pure Godot-free Blocks workspace tool state (hotbar, shape, rotation, fill mode, saved builds, 2-click).</summary>
    public BlockBuildToolState Blocks { get; } = new();

    /// <summary>True in the Decorate workspace, where the mouse picks decorations and brushes are neither picked nor outlined.</summary>
    public bool DecorateWorkspaceActive { get; set; }

    /// <summary>True while the shell's active workspace is <see cref="EditorWorkspace.Blocks"/>.</summary>
    public bool BlocksWorkspaceActive
    {
        get => _blocksWorkspaceActive;
        set
        {
            if (_blocksWorkspaceActive == value)
                return;
            _blocksWorkspaceActive = value;
            if (!value)
            {
                Blocks.CancelDrag();
                Blocks.CancelPendingTwoClick();
                PendingJumpPadPreviewArc = null;
            }
            else
            {
                EnsureUserBuildsLoaded();
                InvalidateBlocksAimCache();
            }
        }
    }

    /// <summary>Latest K4+K8 crosshair evaluation result for the Blocks HUD and 3D ghost gizmos.</summary>
    public BlocksAimResult BlocksAim { get; private set; } = BlocksAimResult.Empty;

    /// <summary>Live ballistic jump-pad trajectory preview during K6 two-click jump-pad aiming.</summary>
    public JumpPadArc? PendingJumpPadPreviewArc { get; private set; }

    /// <summary>Optional player hull bounds (Quake space) supplied when walking in Blocks mode so blocks cannot trap the builder.</summary>
    public (NVec3 Mins, NVec3 Maxs)? BlocksPlayerHull { get; set; }

    /// <summary>Most recent multi-block fill min/max bounds (used by <c>editor_block_save_build</c>).</summary>
    public BlockCoord? LastBlocksBoxMin { get; private set; }

    /// <inheritdoc cref="LastBlocksBoxMin"/>
    public BlockCoord? LastBlocksBoxMax { get; private set; }

    /// <summary>Current configured block placement reach in Quake units (from <c>cl_editor_block_reach</c>).</summary>
    public float BlockReachUnits
    {
        get
        {
            int bs = _document?.Blocks.BlockSize ?? VmapBlockLayer.DefaultBlockSize;
            float reachBlocks = Math.Clamp(Cvar(EditorCvarRegistry.CvarBlockReach, 16f), 2f, 32f);
            return reachBlocks * bs;
        }
    }

    private void InvalidateBlocksAimCache()
    {
        _lastBlocksStateVer = -1;
        _lastBlocksBlockVer = uint.MaxValue;
    }

    /// <summary>
    /// Change-gated per-frame Blocks crosshair raycast (driven from <see cref="_Process"/> only while
    /// <see cref="BlocksWorkspaceActive"/> is true; zero extra <c>_Process</c> nodes).
    /// </summary>
    private void UpdateBlocksAim()
    {
        if (!_blocksWorkspaceActive || _document is null || _camera is null)
        {
            BlocksAim = BlocksAimResult.Empty;
            PendingJumpPadPreviewArc = null;
            return;
        }

        (NVec3 origin, NVec3 dir) = CameraRay();
        float reach = BlockReachUnits;
        uint bVer = _document.Blocks.BlockVersion;
        int gVer = GeometryVersion;
        int sVer = Blocks.StateVersion;

        bool sameRay = (origin - _lastBlocksOrigin).LengthSquared() < 4e-4f
            && NVec3.Dot(dir, _lastBlocksDir) > 0.9999985f;
        if (sameRay
            && bVer == _lastBlocksBlockVer
            && gVer == _lastBlocksGeomVer
            && sVer == _lastBlocksStateVer
            && MathF.Abs(reach - _lastBlocksReach) < 0.1f)
        {
            return;
        }

        _lastBlocksOrigin = origin;
        _lastBlocksDir = dir;
        _lastBlocksBlockVer = bVer;
        _lastBlocksGeomVer = gVer;
        _lastBlocksStateVer = sVer;
        _lastBlocksReach = reach;

        PickIndex.EnsureBuilt(_document, GeometryVersion, IncludeToolBrushes);

        NVec3? pMin = null;
        NVec3? pMax = null;
        if (BlocksPlayerHull is { } hull)
        {
            pMin = hull.Mins;
            pMax = hull.Maxs;
        }
        else if (!Blocks.IsFlying)
        {
            // Derive standing player hull from camera eye origin (feet are 59u below eye, crown 10u above eye).
            pMin = new NVec3(origin.X - 16f, origin.Y - 16f, origin.Z - EditorScaleAidsModel.EyeHeightFromFeet);
            pMax = new NVec3(origin.X + 16f, origin.Y + 16f, origin.Z + (EditorScaleAidsModel.StandingHeight - EditorScaleAidsModel.EyeHeightFromFeet));
        }

        BlocksAim = Blocks.EvaluateAim(_document, origin, dir, pMin, pMax, reach, PickIndex);

        if (Blocks.PendingTwoClick is { Mode: BlocksPlacementMode.TwoClickJumpPad } pending && BlocksAim.HasHit)
            PendingJumpPadPreviewArc = EditorBlocksGameplay.PreviewJumpPadArc(_document, pending, BlocksAim.HitPoint);
        else
            PendingJumpPadPreviewArc = null;
    }

    // =========================================================================
    //  Mouse & wheel gestures in Blocks workspace
    // =========================================================================

    /// <summary>Handle LMB press/release in Blocks workspace (break block / Hold-LMB Box Break / cancel fill / confirm 2-click).</summary>
    public bool OnBlocksPrimaryMouse(bool pressed, EditorHudShell? hud = null)
    {
        if (!_blocksWorkspaceActive || _document is null)
            return false;

        UpdateBlocksAim();

        if (pressed)
        {
            // LMB while holding RMB fill cancels the fill cleanly (Mockup 5: "LMB cancel").
            if (Blocks.DragMode == BlocksDragMode.PlaceFill)
            {
                Blocks.CancelDrag();
                InvalidateBlocksAimCache();
                hud?.ShowStatusToast("Fill cancelled", EditorTone.Neutral, durationSeconds: 1.5);
                return false;
            }

            // Confirm step 2 of Jump Pad / Teleporter aiming on LMB as well as RMB.
            if (Blocks.PendingTwoClick is not null)
                return ConfirmPendingTwoClick(hud);

            if (!BlocksAim.CanBreak)
            {
                if (!string.IsNullOrEmpty(BlocksAim.BreakRefusal))
                    hud?.ShowStatusToast(BlocksAim.BreakRefusal, EditorTone.Warn, durationSeconds: 2.2, icon: EditorIconId.StatusWarning);
                return false;
            }

            Blocks.BeginBreakDrag(BlocksAim.HitCell);
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            return false;
        }

        // Release: commit single break or multi-block break box in ONE undo step.
        if (Blocks.DragMode != BlocksDragMode.BreakBox)
            return false;

        IVmapBlockOp? op = Blocks.BuildBreakOp(BlocksAim);
        Blocks.CancelDrag();
        InvalidateBlocksAimCache();

        if (op is null)
            return false;

        bool applied = Commit(op);
        if (applied)
            UpdateBlocksAim();
        return applied;
    }

    /// <summary>Handle RMB press/release in Blocks workspace (place / Hold-RMB Fill / gameplay piece / stamp build / cancel break).</summary>
    public bool OnBlocksSecondaryMouse(bool pressed, EditorHudShell? hud = null)
    {
        if (!_blocksWorkspaceActive || _document is null)
            return false;

        UpdateBlocksAim();

        if (pressed)
        {
            // RMB while holding LMB box-break cancels the break drag.
            if (Blocks.DragMode == BlocksDragMode.BreakBox)
            {
                Blocks.CancelDrag();
                InvalidateBlocksAimCache();
                hud?.ShowStatusToast("Break cancelled", EditorTone.Neutral, durationSeconds: 1.5);
                return false;
            }

            // Step 2 of two-click Jump Pad / Teleporter placement.
            if (Blocks.PendingTwoClick is not null)
                return ConfirmPendingTwoClick(hud);

            if (!BlocksAim.CanPlace)
            {
                if (!string.IsNullOrEmpty(BlocksAim.PlaceRefusal))
                    hud?.ShowStatusToast(BlocksAim.PlaceRefusal, EditorTone.Bad, durationSeconds: 2.2, icon: EditorIconId.StatusError);
                return false;
            }

            BlocksHotbarSlot active = Blocks.ActiveSlot;
            if (active.Kind == BlocksSlotKind.Material)
            {
                Blocks.BeginPlaceDrag(BlocksAim.PlaceCell);
                InvalidateBlocksAimCache();
                UpdateBlocksAim();
                return false;
            }

            if (active.Kind == BlocksSlotKind.GameplayPiece)
                return PlaceGameplayPieceClick1(active.ItemId, hud);

            if (active.Kind == BlocksSlotKind.SavedBuild)
            {
                IVmapOp? stampOp = Blocks.BuildPlaceOp(_document, BlocksAim);
                if (stampOp is not null && Commit(stampOp))
                {
                    if (Blocks.FindSavedBuild(active.ItemId) is { } b)
                    {
                        BlockCoord sz = b.RotatedSize(Blocks.ActiveRotation);
                        LastBlocksBoxMin = BlocksAim.PlaceCell;
                        LastBlocksBoxMax = new BlockCoord(
                            BlocksAim.PlaceCell.X + Math.Max(0, sz.X - 1),
                            BlocksAim.PlaceCell.Y + Math.Max(0, sz.Y - 1),
                            BlocksAim.PlaceCell.Z + Math.Max(0, sz.Z - 1));
                    }
                    InvalidateBlocksAimCache();
                    UpdateBlocksAim();
                    hud?.ShowStatusToast($"Stamped {active.DisplayName}", EditorTone.Good, durationSeconds: 2.0, icon: EditorIconId.ModePaste);
                    return true;
                }
                return false;
            }

            return false;
        }

        // Release: commit single block place or Hold-RMB Fill box in ONE undo step.
        if (Blocks.DragMode != BlocksDragMode.PlaceFill)
            return false;

        BlocksAimResult releaseAim = BlocksAim;
        IVmapOp? op = Blocks.BuildPlaceOp(_document, releaseAim);
        Blocks.CancelDrag();
        InvalidateBlocksAimCache();

        if (op is null)
        {
            if (!string.IsNullOrEmpty(releaseAim.PlaceRefusal))
                hud?.ShowStatusToast(releaseAim.PlaceRefusal, EditorTone.Bad, durationSeconds: 2.2, icon: EditorIconId.StatusError);
            return false;
        }

        bool ok = Commit(op);
        if (ok)
        {
            LastBlocksBoxMin = releaseAim.BoxMin;
            LastBlocksBoxMax = releaseAim.BoxMax;
            UpdateBlocksAim();
        }
        return ok;
    }

    /// <summary>Handle MMB eyedropper in Blocks workspace: copies aimed block's material, shape, rotation, and flags into the active slot.</summary>
    public bool OnBlocksMiddleMouse(EditorHudShell? hud = null)
    {
        if (!_blocksWorkspaceActive || _document is null)
            return false;

        UpdateBlocksAim();
        if (BlocksAim.HitKind != BlocksHitKind.Block || BlocksAim.HitBlock.IsEmpty)
        {
            hud?.ShowStatusToast("Aim at a block to pick its material", EditorTone.Neutral, durationSeconds: 1.8);
            return false;
        }

        if (Blocks.PickFromBlock(_document.Blocks, BlocksAim.HitBlock))
        {
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            hud?.ShowStatusToast(
                $"Picked {Blocks.ActiveSlot.DisplayName} ({BlockBuildToolState.FormatShapeLabel(Blocks.ActiveShape, Blocks.ActiveFlags)})",
                EditorTone.Info,
                durationSeconds: 1.8,
                icon: EditorIconId.ToolShader);
            return true;
        }
        return false;
    }

    /// <summary>Handle mouse wheel in Blocks workspace: Fill mode while holding RMB, Shift+Wheel for shape, or plain wheel for hotbar slot.</summary>
    public void OnBlocksWheel(int direction, bool shiftHeld, EditorHudShell? hud = null)
    {
        if (!_blocksWorkspaceActive || direction == 0)
            return;

        if (Blocks.DragMode == BlocksDragMode.PlaceFill)
        {
            BlockFillMode next = Blocks.CycleFillMode(direction > 0 ? 1 : -1);
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            hud?.ShowStatusToast($"Fill mode: {next}", EditorTone.Accent, durationSeconds: 1.4, icon: EditorIconId.WorkspaceBlocks);
            return;
        }

        if (shiftHeld)
        {
            BlockShape nextShape = Blocks.CycleShape(direction > 0 ? 1 : -1);
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            hud?.ShowStatusToast($"Shape: {nextShape}", EditorTone.Info, durationSeconds: 1.4, icon: EditorIconId.WorkspaceBlocks);
            return;
        }

        Blocks.CycleSlot(direction > 0 ? -1 : 1);
        InvalidateBlocksAimCache();
        UpdateBlocksAim();
    }

    /// <summary>Cancel active Blocks drag or pending 2-click placement (Esc). Returns true if anything was cancelled.</summary>
    public bool CancelBlocksInteraction(EditorHudShell? hud = null)
    {
        if (Blocks.DragMode != BlocksDragMode.None)
        {
            Blocks.CancelDrag();
            InvalidateBlocksAimCache();
            hud?.ShowStatusToast("Cancelled block drag", EditorTone.Neutral, durationSeconds: 1.4);
            return true;
        }

        if (Blocks.PendingTwoClick is not null)
        {
            Blocks.CancelPendingTwoClick();
            PendingJumpPadPreviewArc = null;
            InvalidateBlocksAimCache();
            hud?.ShowStatusToast("Cancelled placement aiming", EditorTone.Neutral, durationSeconds: 1.4);
            return true;
        }

        return false;
    }

    // =========================================================================
    //  K6 Gameplay piece two-click helpers
    // =========================================================================

    private bool PlaceGameplayPieceClick1(string pieceId, EditorHudShell? hud)
    {
        if (_document is null || !EditorBlocksGameplay.TryGet(pieceId, out BlocksGameplayPiece? piece))
            return false;

        if (piece.PlacementMode == BlocksPlacementMode.SingleClick)
        {
            AddObjectsOp op = EditorBlocksGameplay.BuildSingleClickPlaceOp(_document, piece, BlocksAim.PlaceCell, Blocks.ActiveRotation);
            if (!Commit(op))
                return false;
            GeometryVersion++;
            InvalidateBlocksAimCache();
            hud?.ShowStatusToast($"Placed {piece.DisplayName}", EditorTone.Good, durationSeconds: 1.8, icon: piece.Icon);
            return true;
        }

        if (piece.PlacementMode == BlocksPlacementMode.TwoClickJumpPad)
        {
            AddObjectsOp padOp = EditorBlocksGameplay.BuildJumpPadStep1Op(_document, BlocksAim.PlaceCell, out string targetName, out NVec3 padCenter);
            if (!Commit(padOp))
                return false;
            GeometryVersion++;

            int createdPadId = padOp.CreatedEntityIds.Count > 0 ? padOp.CreatedEntityIds[0] : 0;
            Blocks.SetPendingTwoClick(new PendingTwoClickPlacement(
                BlocksPlacementMode.TwoClickJumpPad,
                piece.Id,
                targetName,
                BlocksAim.PlaceCell,
                padCenter,
                createdPadId));
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            hud?.ShowStatusToast("Jump Pad placed — aim at landing spot and click", EditorTone.Info, durationSeconds: 3.0, icon: EditorIconId.ToolWaypoint);
            return true;
        }

        if (piece.PlacementMode == BlocksPlacementMode.TwoClickTeleporter)
        {
            AddObjectsOp teleOp = EditorBlocksGameplay.BuildTeleporterStep1Op(_document, BlocksAim.PlaceCell, out string targetName, out NVec3 padCenter);
            if (!Commit(teleOp))
                return false;
            GeometryVersion++;

            int createdPadId = teleOp.CreatedEntityIds.Count > 0 ? teleOp.CreatedEntityIds[0] : 0;
            Blocks.SetPendingTwoClick(new PendingTwoClickPlacement(
                BlocksPlacementMode.TwoClickTeleporter,
                piece.Id,
                targetName,
                BlocksAim.PlaceCell,
                padCenter,
                createdPadId));
            InvalidateBlocksAimCache();
            UpdateBlocksAim();
            hud?.ShowStatusToast("Teleporter pad placed — click where players should exit", EditorTone.Info, durationSeconds: 3.0, icon: EditorIconId.ToolWaypoint);
            return true;
        }

        return false;
    }

    private bool ConfirmPendingTwoClick(EditorHudShell? hud)
    {
        if (_document is null || Blocks.PendingTwoClick is not { } pending)
            return false;

        if (!BlocksAim.CanPlace)
        {
            if (!string.IsNullOrEmpty(BlocksAim.PlaceRefusal))
                hud?.ShowStatusToast(BlocksAim.PlaceRefusal, EditorTone.Warn, durationSeconds: 2.0);
            return false;
        }

        AddObjectsOp op = pending.Mode == BlocksPlacementMode.TwoClickJumpPad
            ? EditorBlocksGameplay.BuildJumpPadStep2Op(_document, pending.TargetName, BlocksAim.HitPoint)
            : EditorBlocksGameplay.BuildTeleporterStep2Op(_document, pending.TargetName, BlocksAim.PlaceCell, Blocks.ActiveRotation);

        if (!Commit(op))
            return false;

        GeometryVersion++;
        Blocks.CancelPendingTwoClick();
        PendingJumpPadPreviewArc = null;
        InvalidateBlocksAimCache();
        UpdateBlocksAim();

        string label = pending.Mode == BlocksPlacementMode.TwoClickJumpPad
            ? $"Linked Jump Pad landing ({pending.TargetName})"
            : $"Linked Teleporter destination ({pending.TargetName})";
        hud?.ShowStatusToast(label, EditorTone.Good, durationSeconds: 2.4, icon: EditorIconId.StatusOk);
        return true;
    }

    // =========================================================================
    //  K8 Block Size, K7 Convert to Brushes & K5 Saved Builds (.vbuild)
    // =========================================================================

    /// <summary>Change <see cref="VmapBlockLayer.BlockSize"/> to 16, 32, or 64 Quake units undoably (backlog K8).</summary>
    public bool SetBlocksSize(int blockSize, CvarService? cvars = null, EditorHudShell? hud = null)
    {
        if (!VmapBlockLayer.IsValidBlockSize(blockSize))
        {
            Log.Help($"editor_block_size: invalid size {blockSize} (use 16, 32, or 64)");
            return false;
        }

        cvars?.Set(EditorCvarRegistry.CvarBlockSize, blockSize.ToString(CultureInfo.InvariantCulture));
        if (_document is null)
            return false;

        if (_document.Blocks.BlockSize == blockSize)
            return false;

        var op = new SetBlockSizeOp(blockSize);
        if (!Commit(op))
            return false;

        InvalidateBlocksAimCache();
        UpdateBlocksAim();
        Log.Info($"editor: block size set to {blockSize}u");
        hud?.ShowStatusToast($"Block size: {blockSize}u", EditorTone.Info, durationSeconds: 2.0, icon: EditorIconId.ActionGrid);
        return true;
    }

    /// <summary>Convert all blocks (or the last dragged fill box if selected) into minimal convex brushes in ONE undo step (K7/K8).</summary>
    public bool ConvertBlocksToBrushes(EditorHudShell? hud = null)
    {
        if (_document is null || _document.Blocks.TotalBlockCount == 0)
        {
            Log.Info("editor_block_convert: no blocks to convert");
            hud?.ShowStatusToast("No blocks to convert", EditorTone.Warn, durationSeconds: 2.0);
            return false;
        }

        int countBefore = _document.Blocks.TotalBlockCount;
        var op = new ConvertBlocksToBrushesOp();
        if (!Commit(op))
            return false;

        GeometryVersion++;
        InvalidateBlocksAimCache();
        UpdateBlocksAim();
        int created = op.CreatedBrushIds.Count;
        string msg = $"Converted {countBefore} blocks into {created} minimal brush{(created == 1 ? "" : "es")}";
        Log.Info($"editor: {msg}");
        hud?.ShowStatusToast(msg, EditorTone.Good, durationSeconds: 3.0, icon: EditorIconId.ToolBrush);
        return true;
    }

    /// <summary>Capture the recent fill box (or full occupied block bounds) as a reusable <c>.vbuild</c> stamp (backlog K5).</summary>
    public bool SaveBlocksAsBuild(string name, EditorHudShell? hud = null)
    {
        if (_document is null || _document.Blocks.TotalBlockCount == 0)
        {
            Log.Warn("editor_block_save_build: no blocks in map to save");
            hud?.ShowStatusToast("Place some blocks first to save a build", EditorTone.Warn, durationSeconds: 2.4);
            return false;
        }

        string cleanName = string.IsNullOrWhiteSpace(name) ? "Custom Build" : name.Trim();
        BlockCoord min;
        BlockCoord max;

        if (LastBlocksBoxMin.HasValue && LastBlocksBoxMax.HasValue)
        {
            min = LastBlocksBoxMin.Value;
            max = LastBlocksBoxMax.Value;
        }
        else if (_document.Blocks.TryGetWorldBounds(out NVec3 wMin, out NVec3 wMax))
        {
            int bs = _document.Blocks.BlockSize;
            min = _document.Blocks.WorldToCell(wMin + new NVec3(0.5f));
            max = _document.Blocks.WorldToCell(wMax - new NVec3(0.5f));
            _ = bs;
        }
        else
        {
            return false;
        }

        VmapSavedBuild build = VmapSavedBuild.CaptureRegion(_document, min, max, cleanName);
        if (build.Cells.Count == 0 && _document.Blocks.TryGetWorldBounds(out NVec3 fallbackMin, out NVec3 fallbackMax))
        {
            min = _document.Blocks.WorldToCell(fallbackMin + new NVec3(0.5f));
            max = _document.Blocks.WorldToCell(fallbackMax - new NVec3(0.5f));
            build = VmapSavedBuild.CaptureRegion(_document, min, max, cleanName);
        }

        if (build.Cells.Count == 0)
        {
            hud?.ShowStatusToast("Selected region contains no blocks", EditorTone.Warn, durationSeconds: 2.2);
            return false;
        }

        Blocks.AddOrUpdateSavedBuild(build);
        TryWriteSavedBuildToDisk(build);
        Blocks.AssignSavedBuildToSlot(build.Id);
        InvalidateBlocksAimCache();

        string msg = $"Saved build \"{build.Name}\" ({build.Summary})";
        Log.Info($"editor: {msg}");
        hud?.ShowStatusToast(msg, EditorTone.Good, durationSeconds: 2.8, icon: EditorIconId.ActionSave);
        return true;
    }

    private void EnsureUserBuildsLoaded()
    {
        if (_userBuildsLoaded)
            return;
        _userBuildsLoaded = true;

        try
        {
            string dir = ProjectSettings.GlobalizePath(UserBuildsVirtualDir);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            string[] files = Directory.GetFiles(dir, $"*{VmapSavedBuild.Extension}");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                string text = File.ReadAllText(files[i]);
                if (VmapSavedBuild.TryParse(text, out VmapSavedBuild? build, out _) && build is not null)
                    Blocks.AddOrUpdateSavedBuild(build);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"editor blocks: failed loading saved builds: {ex.Message}");
        }
    }

    private static void TryWriteSavedBuildToDisk(VmapSavedBuild build)
    {
        try
        {
            string dir = ProjectSettings.GlobalizePath(UserBuildsVirtualDir);
            if (string.IsNullOrWhiteSpace(dir))
                return;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, build.Id + VmapSavedBuild.Extension);
            File.WriteAllText(path, build.Serialize());
        }
        catch (Exception ex)
        {
            Log.Warn($"editor blocks: failed writing saved build '{build.Name}': {ex.Message}");
        }
    }

    // =========================================================================
    //  Console command registration (K4–K8)
    // =========================================================================

    /// <summary>Register all Phase 3 Blocks workspace console commands.</summary>
    public static void RegisterBlocksCommands(
        ConfigInterpreter interp,
        Func<EditorController?> controllerResolver,
        Action refreshWorld,
        Func<EditorHudShell?>? hudResolver = null)
    {
        ArgumentNullException.ThrowIfNull(interp);
        ArgumentNullException.ThrowIfNull(controllerResolver);
        ArgumentNullException.ThrowIfNull(refreshWorld);

        interp.RegisterCommand("editor_block_palette", args =>
        {
            EditorHudShell? hud = hudResolver?.Invoke();
            EditorController? ed = controllerResolver();
            if (hud is null || ed is null)
                return;

            if (args.Count <= 1 || args[1].Equals("toggle", StringComparison.OrdinalIgnoreCase))
            {
                hud.BlocksWorkspace.TogglePalette(ed);
                return;
            }

            string verb = args[1].Trim().ToLowerInvariant();
            if (verb is "open" or "show" or "1" or "on")
                hud.BlocksWorkspace.SetPaletteOpen(ed, true);
            else if (verb is "close" or "hide" or "0" or "off")
                hud.BlocksWorkspace.SetPaletteOpen(ed, false);
            else
                Log.Help("usage: editor_block_palette [open|close|toggle]");
        });

        interp.RegisterCommand("editor_block_slot", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            if (args.Count < 2
                || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot)
                || !ed.Blocks.SelectSlotOneBased(slot))
            {
                Log.Help("usage: editor_block_slot <1..9>");
                return;
            }
            ed.InvalidateBlocksAimCache();
        });

        interp.RegisterCommand("editor_block_shape", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            if (args.Count < 2)
            {
                ed.Blocks.CycleShape(+1);
                ed.InvalidateBlocksAimCache();
                Log.Info($"editor block shape: {ed.Blocks.ActiveShape}");
                return;
            }

            string token = args[1].Trim().ToLowerInvariant();
            if (token is "next" or "+")
                ed.Blocks.CycleShape(+1);
            else if (token is "prev" or "-")
                ed.Blocks.CycleShape(-1);
            else if (Enum.TryParse(token, ignoreCase: true, out BlockShape shape))
                ed.Blocks.SetShape(shape);
            else
            {
                Log.Help("usage: editor_block_shape <block|slab|ramp|stairs|pillar|arch|next|prev>");
                return;
            }

            ed.InvalidateBlocksAimCache();
            Log.Info($"editor block shape: {ed.Blocks.ActiveShape}");
        });

        interp.RegisterCommand("editor_block_rotate", args =>
        {
            if (controllerResolver() is not { } ed)
                return;

            EditorHudShell? hud = hudResolver?.Invoke();
            string arg = args.Count > 1 ? args[1].Trim().ToLowerInvariant() : string.Empty;
            if (arg is "flip" or "invert" or "top")
            {
                bool inv = ed.Blocks.ToggleInvertedFlag();
                ed.InvalidateBlocksAimCache();
                hud?.ShowStatusToast(inv ? "Flipped: Top / Inverted" : "Flipped: Bottom / Normal", EditorTone.Info, 1.5);
                return;
            }

            int turns = arg is "ccw" or "-1" or "left" ? 3 : 1;
            byte rot = ed.Blocks.Rotate(turns);
            ed.InvalidateBlocksAimCache();
            hud?.ShowStatusToast($"Turned: {BlockBuildToolState.FormatRotationDegrees(rot)}", EditorTone.Info, 1.3, EditorIconId.ModeRotate);
        });

        interp.RegisterCommand("editor_block_fillmode", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            if (args.Count < 2)
            {
                ed.Blocks.CycleFillMode(+1);
            }
            else
            {
                string tok = args[1].Trim().ToLowerInvariant();
                if (tok is "next" or "+") ed.Blocks.CycleFillMode(+1);
                else if (tok is "prev" or "-") ed.Blocks.CycleFillMode(-1);
                else if (Enum.TryParse(tok, ignoreCase: true, out BlockFillMode mode)) ed.Blocks.SetFillMode(mode);
                else
                {
                    Log.Help("usage: editor_block_fillmode <solid|hollow|frame|next|prev>");
                    return;
                }
            }

            ed.InvalidateBlocksAimCache();
            Log.Info($"editor block fill mode: {ed.Blocks.ActiveFillMode}");
            hudResolver?.Invoke()?.ShowStatusToast($"Fill mode: {ed.Blocks.ActiveFillMode}", EditorTone.Accent, 1.6);
        });

        interp.RegisterCommand("editor_block_size", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            if (args.Count < 2
                || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int size)
                || !VmapBlockLayer.IsValidBlockSize(size))
            {
                Log.Help("usage: editor_block_size <16|32|64>");
                return;
            }

            if (ed.SetBlocksSize(size, Menu.MenuState.Cvars, hudResolver?.Invoke()))
                refreshWorld();
        });

        interp.RegisterCommand("editor_block_convert", _ =>
        {
            if (controllerResolver() is not { } ed)
                return;
            if (ed.ConvertBlocksToBrushes(hudResolver?.Invoke()))
                refreshWorld();
        });

        interp.RegisterCommand("editor_block_save_build", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            string name = args.Count > 1 ? string.Join(' ', args, 1, args.Count - 1) : "Custom Build";
            EditorHudShell? hud = hudResolver?.Invoke();
            if (ed.SaveBlocksAsBuild(name, hud))
                hud?.BlocksWorkspace.Palette.RefreshIfOpen(ed.Blocks);
        });

        interp.RegisterCommand("editor_block_fly", args =>
        {
            if (controllerResolver() is not { } ed)
                return;
            bool next = !ed.Blocks.IsFlying;
            if (args.Count > 1)
            {
                string tok = args[1].Trim().ToLowerInvariant();
                if (tok is "1" or "on" or "true" or "fly") next = true;
                else if (tok is "0" or "off" or "false" or "walk") next = false;
            }

            ed.Blocks.IsFlying = next;
            ed.InvalidateBlocksAimCache();
            Log.Info($"editor blocks movement: {(next ? "flying" : "walking")}");
            hudResolver?.Invoke()?.ShowStatusToast(
                next ? "Blocks: Flying mode" : "Blocks: Walking mode (player hull guard active)",
                EditorTone.Info,
                durationSeconds: 1.8,
                icon: EditorIconId.WorkspaceFly);
        });
    }
}
