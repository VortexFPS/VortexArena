using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>What kind of item a hotbar slot holds in the Blocks workspace (backlog K4–K6).</summary>
public enum BlocksSlotKind : byte
{
    Material = 0,
    GameplayPiece = 1,
    SavedBuild = 2,
}

/// <summary>Category tabs inside the K5 Block Palette (<c>E</c>, overhaul plan §8 mockup 6).</summary>
public enum BlocksPaletteTab : byte
{
    Materials = 0,
    Shapes = 1,
    GameplayPieces = 2,
    Lights = 3,
    SavedBuilds = 4,
}

/// <summary>What kind of world surface the Blocks crosshair ray hit (backlog K4 &amp; K8).</summary>
public enum BlocksHitKind : byte
{
    None = 0,
    Block = 1,
    Brush = 2,
}

/// <summary>Active mouse-hold drag mode in the Blocks workspace (backlog K4).</summary>
public enum BlocksDragMode : byte
{
    None = 0,
    PlaceFill = 1,
    BreakBox = 2,
}

/// <summary>
/// One slot on the 9-slot Blocks hotbar (backlog K4–K6, mockup 5): holds a semantic block material,
/// a block-grid gameplay piece, or a saved <c>.vbuild</c> stamp.
/// </summary>
public sealed record BlocksHotbarSlot(
    BlocksSlotKind Kind,
    string ItemId,
    string DisplayName,
    BlockMeaning Meaning,
    uint PreviewRgba,
    EditorIconId Icon = EditorIconId.WorkspaceBlocks)
{
    public static BlocksHotbarSlot ForMaterial(BlockMaterialDef def)
    {
        ArgumentNullException.ThrowIfNull(def);
        return new BlocksHotbarSlot(
            BlocksSlotKind.Material,
            def.Id,
            def.DisplayName,
            def.Meaning,
            def.PreviewRgba,
            EditorIconId.WorkspaceBlocks);
    }

    public static BlocksHotbarSlot ForGameplay(BlocksGameplayPiece piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        return new BlocksHotbarSlot(
            BlocksSlotKind.GameplayPiece,
            piece.Id,
            piece.DisplayName,
            BlockMeaning.Generic,
            piece.PreviewRgba,
            piece.Icon);
    }

    public static BlocksHotbarSlot ForSavedBuild(VmapSavedBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return new BlocksHotbarSlot(
            BlocksSlotKind.SavedBuild,
            build.Id,
            build.Name,
            BlockMeaning.Generic,
            build.PreviewRgba,
            EditorIconId.ModePaste);
    }
}

/// <summary>
/// Formatted crosshair readout for the Blocks workspace (backlog K4, mockup 5).
/// </summary>
public sealed record BlocksAimReadout(
    string Title,
    string Subtitle,
    string HintLine,
    bool HasRefusal,
    string? RefusalText,
    EditorStatusTone Tone);

/// <summary>
/// Full result of evaluating the Blocks workspace crosshair ray against BOTH <see cref="VmapDocument.Blocks"/>
/// and <see cref="VmapDocument.Brushes"/> (backlog K4 &amp; K8).
/// </summary>
public sealed record BlocksAimResult(
    bool HasHit,
    BlocksHitKind HitKind,
    BlockCoord HitCell,
    BlockCoord PlaceCell,
    Vector3 FaceNormal,
    Vector3 HitPoint,
    float Distance,
    int HitBrushId,
    BlockCell HitBlock,
    string HitMaterialName,
    bool CanPlace,
    bool CanBreak,
    string? PlaceRefusal,
    string? BreakRefusal,
    bool IsDragActive,
    BlocksDragMode DragMode,
    BlockCoord BoxMin,
    BlockCoord BoxMax,
    int BoxWidthCells,
    int BoxDepthCells,
    int BoxHeightCells,
    Vector3 BoxWorldSize,
    int AffectedBlockCount,
    BlocksAimReadout Readout)
{
    public static readonly BlocksAimResult Empty = new(
        HasHit: false,
        HitKind: BlocksHitKind.None,
        HitCell: default,
        PlaceCell: default,
        FaceNormal: Vector3.UnitZ,
        HitPoint: Vector3.Zero,
        Distance: 0f,
        HitBrushId: 0,
        HitBlock: BlockCell.Empty,
        HitMaterialName: string.Empty,
        CanPlace: false,
        CanBreak: false,
        PlaceRefusal: "Nothing to place against",
        BreakRefusal: "Nothing to break here",
        IsDragActive: false,
        DragMode: BlocksDragMode.None,
        BoxMin: default,
        BoxMax: default,
        BoxWidthCells: 0,
        BoxDepthCells: 0,
        BoxHeightCells: 0,
        BoxWorldSize: Vector3.Zero,
        AffectedBlockCount: 0,
        Readout: new BlocksAimReadout(
            Title: "No target",
            Subtitle: string.Empty,
            HintLine: "Aim at a block or brush surface",
            HasRefusal: true,
            RefusalText: "Nothing to break here",
            Tone: EditorStatusTone.Neutral));
}

/// <summary>
/// Pure Godot-free Blocks workspace interaction state, hotbar, palette search, K4+K8 raycast/refusal solver,
/// Hold-RMB Fill &amp; Hold-LMB Box Break planner, K5 saved builds, and K6 gameplay placement state.
/// </summary>
public sealed class BlockBuildToolState
{
    public const int HotbarSlotCount = 9;
    public const float DefaultReachUnits = 512f;
    public const int MaxDragFillBlocks = 16_384;

    public const string RefusalTooFar = "Too far (move closer)";
    public const string RefusalPlayerStanding = "A player is standing there";
    public const string RefusalNothingToBreak = "Nothing to break here";
    public const string RefusalBrushBreak = "That is a brush — switch to Fly or Radiant to edit it";
    public const string RefusalNothingToPlace = "Nothing to place against";
    public const string RefusalFillTooLarge = "Fill too large (max 16384 blocks)";

    private static readonly BlockShape[] AllShapes =
    {
        BlockShape.Block,
        BlockShape.Slab,
        BlockShape.Ramp,
        BlockShape.Stairs,
        BlockShape.Pillar,
        BlockShape.Arch,
    };

    private static readonly BlockFillMode[] AllFillModes =
    {
        BlockFillMode.Solid,
        BlockFillMode.Hollow,
        BlockFillMode.Frame,
    };

    private readonly BlocksHotbarSlot[] _hotbar = new BlocksHotbarSlot[HotbarSlotCount];
    private readonly List<VmapSavedBuild> _savedBuilds = new();

    public BlockBuildToolState()
    {
        ResetDefaultHotbar();
        _savedBuilds.AddRange(VmapSavedBuildCatalog.BuiltIns);
    }

    /// <summary>All six architectural block shapes in strip order.</summary>
    public static IReadOnlyList<BlockShape> Shapes => AllShapes;

    /// <summary>All three fill patterns in wheel-cycle order (<c>Solid</c> -> <c>Hollow</c> -> <c>Frame</c>).</summary>
    public static IReadOnlyList<BlockFillMode> FillModes => AllFillModes;

    /// <summary>Current 9-slot hotbar.</summary>
    public IReadOnlyList<BlocksHotbarSlot> Hotbar => _hotbar;

    /// <summary>Zero-based active hotbar slot index (<c>0..8</c>).</summary>
    public int ActiveSlotIndex { get; private set; }

    /// <summary>Currently selected hotbar slot item.</summary>
    public BlocksHotbarSlot ActiveSlot => _hotbar[ActiveSlotIndex];

    /// <summary>Active architectural shape for Material slots.</summary>
    public BlockShape ActiveShape { get; private set; } = BlockShape.Block;

    /// <summary>Quarter-turn Z rotation (<c>0..3</c>, representing 0/90/180/270° CCW).</summary>
    public byte ActiveRotation { get; private set; }

    /// <summary>Active shape flags (e.g. <see cref="BlockCell.FlagTopHalf"/> for upper-half slabs).</summary>
    public byte ActiveFlags { get; private set; }

    /// <summary>Active multi-block fill pattern cycled by mouse wheel while holding RMB.</summary>
    public BlockFillMode ActiveFillMode { get; private set; } = BlockFillMode.Solid;

    /// <summary>Current drag mode (<see cref="BlocksDragMode.None"/>, <see cref="BlocksDragMode.PlaceFill"/>, or <see cref="BlocksDragMode.BreakBox"/>).</summary>
    public BlocksDragMode DragMode { get; private set; } = BlocksDragMode.None;

    /// <summary>Anchor cell where the active Hold-RMB Fill or Hold-LMB Box Break started.</summary>
    public BlockCoord? FillStartCell { get; private set; }

    /// <summary>True when flying in Blocks workspace (toggled by <c>F</c> / <c>editor_block_fly</c>).</summary>
    public bool IsFlying { get; set; } = true;

    /// <summary>True while the K5 palette overlay (<c>E</c>) is open.</summary>
    public bool PaletteOpen { get; set; }

    /// <summary>Active tab inside the K5 palette.</summary>
    public BlocksPaletteTab ActivePaletteTab { get; set; } = BlocksPaletteTab.Materials;

    /// <summary>Live search query inside the K5 palette.</summary>
    public string PaletteSearchQuery { get; set; } = string.Empty;

    /// <summary>Pending two-click gameplay placement (Jump Pad landing aim or Teleporter destination), or null.</summary>
    public PendingTwoClickPlacement? PendingTwoClick { get; private set; }

    /// <summary>Available saved builds (4 built-in starter stamps plus any user-saved <c>.vbuild</c> stamps).</summary>
    public IReadOnlyList<VmapSavedBuild> SavedBuilds => _savedBuilds;

    /// <summary>Monotonic revision bumped whenever hotbar, shape, rotation, fill mode, palette, or saved builds change.</summary>
    public int StateVersion { get; private set; }

    // =========================================================================
    //  Hotbar, shape, rotation & fill-mode controls
    // =========================================================================

    /// <summary>Populate the default 9-slot hotbar matching Mockup 5 (7 core materials + Spawn + Jump Pad).</summary>
    public void ResetDefaultHotbar()
    {
        string[] defaultMatIds = { "brick", "stone", "floor", "wood", "metal", "window", "lamp" };
        for (int i = 0; i < defaultMatIds.Length; i++)
        {
            BlockMaterialDef def = BlockMaterialCatalog.Resolve(defaultMatIds[i]);
            _hotbar[i] = BlocksHotbarSlot.ForMaterial(def);
        }

        _hotbar[7] = EditorBlocksGameplay.TryGet("spawn_dm", out BlocksGameplayPiece? spawn)
            ? BlocksHotbarSlot.ForGameplay(spawn)
            : BlocksHotbarSlot.ForMaterial(BlockMaterialCatalog.Resolve("frame"));

        _hotbar[8] = EditorBlocksGameplay.TryGet("jump_pad", out BlocksGameplayPiece? pad)
            ? BlocksHotbarSlot.ForGameplay(pad)
            : BlocksHotbarSlot.ForMaterial(BlockMaterialCatalog.Resolve("trim"));

        ActiveSlotIndex = 0;
        StateVersion++;
    }

    /// <summary>Select zero-based slot <c>0..8</c>.</summary>
    public bool SelectSlot(int index)
    {
        if (index < 0 || index >= HotbarSlotCount)
            return false;
        if (ActiveSlotIndex == index)
            return true;
        ActiveSlotIndex = index;
        CancelDrag();
        CancelPendingTwoClick();
        StateVersion++;
        return true;
    }

    /// <summary>Select one-based slot <c>1..9</c> (keyboard digits and <c>editor_block_slot</c>).</summary>
    public bool SelectSlotOneBased(int slotNumber) => SelectSlot(slotNumber - 1);

    /// <summary>Cycle active hotbar slot by <paramref name="delta"/> with wraparound.</summary>
    public int CycleSlot(int delta)
    {
        if (delta == 0)
            return ActiveSlotIndex;
        int next = ((ActiveSlotIndex + delta) % HotbarSlotCount + HotbarSlotCount) % HotbarSlotCount;
        SelectSlot(next);
        return ActiveSlotIndex;
    }

    /// <summary>Assign <paramref name="slot"/> to zero-based hotbar index <paramref name="index"/>.</summary>
    public bool AssignSlot(int index, BlocksHotbarSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (index < 0 || index >= HotbarSlotCount)
            return false;
        _hotbar[index] = slot;
        StateVersion++;
        return true;
    }

    /// <summary>Assign a material id to zero-based slot <paramref name="index"/> (or active slot when omitted).</summary>
    public bool AssignMaterialToSlot(string materialId, int? slotIndex = null)
    {
        int idx = slotIndex ?? ActiveSlotIndex;
        BlockMaterialDef def = BlockMaterialCatalog.Resolve(materialId);
        return AssignSlot(idx, BlocksHotbarSlot.ForMaterial(def));
    }

    /// <summary>Assign a gameplay piece id to zero-based slot <paramref name="index"/> (or active slot when omitted).</summary>
    public bool AssignGameplayPieceToSlot(string pieceId, int? slotIndex = null)
    {
        if (!EditorBlocksGameplay.TryGet(pieceId, out BlocksGameplayPiece? piece))
            return false;
        int idx = slotIndex ?? ActiveSlotIndex;
        return AssignSlot(idx, BlocksHotbarSlot.ForGameplay(piece));
    }

    /// <summary>Assign a saved build id to zero-based slot <paramref name="index"/> (or active slot when omitted).</summary>
    public bool AssignSavedBuildToSlot(string buildId, int? slotIndex = null)
    {
        VmapSavedBuild? build = FindSavedBuild(buildId);
        if (build is null)
            return false;
        int idx = slotIndex ?? ActiveSlotIndex;
        return AssignSlot(idx, BlocksHotbarSlot.ForSavedBuild(build));
    }

    /// <summary>Set active architectural shape (<see cref="BlockShape"/>).</summary>
    public void SetShape(BlockShape shape)
    {
        if (!Enum.IsDefined(shape) || ActiveShape == shape)
            return;
        ActiveShape = shape;
        StateVersion++;
    }

    /// <summary>Cycle active architectural shape (<c>Shift + Wheel</c>).</summary>
    public BlockShape CycleShape(int delta)
    {
        if (delta == 0)
            return ActiveShape;
        int cur = Array.IndexOf(AllShapes, ActiveShape);
        if (cur < 0) cur = 0;
        int next = ((cur + delta) % AllShapes.Length + AllShapes.Length) % AllShapes.Length;
        ActiveShape = AllShapes[next];
        StateVersion++;
        return ActiveShape;
    }

    /// <summary>Rotate active piece 90° around Z (<c>R</c>).</summary>
    public byte Rotate(int quarterTurns = 1)
    {
        ActiveRotation = (byte)((ActiveRotation + quarterTurns) & 3);
        StateVersion++;
        return ActiveRotation;
    }

    /// <summary>Toggle inverted / top-half flag (<c>Shift+R</c>, e.g. upper vs lower slab).</summary>
    public bool ToggleInvertedFlag()
    {
        ActiveFlags ^= BlockCell.FlagTopHalf;
        StateVersion++;
        return (ActiveFlags & BlockCell.FlagTopHalf) != 0;
    }

    /// <summary>Set active multi-block fill mode (<see cref="BlockFillMode"/>).</summary>
    public void SetFillMode(BlockFillMode mode)
    {
        if (!Enum.IsDefined(mode) || ActiveFillMode == mode)
            return;
        ActiveFillMode = mode;
        StateVersion++;
    }

    /// <summary>Cycle fill mode <c>Solid -> Hollow -> Frame</c> (wheel while holding RMB).</summary>
    public BlockFillMode CycleFillMode(int delta)
    {
        if (delta == 0)
            return ActiveFillMode;
        int cur = Array.IndexOf(AllFillModes, ActiveFillMode);
        if (cur < 0) cur = 0;
        int next = ((cur + delta) % AllFillModes.Length + AllFillModes.Length) % AllFillModes.Length;
        ActiveFillMode = AllFillModes[next];
        StateVersion++;
        return ActiveFillMode;
    }

    /// <summary>MMB eyedropper: sample aimed block's material, shape, rotation, and flags into the active hotbar slot.</summary>
    public bool PickFromBlock(VmapBlockLayer layer, BlockCell cell)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (cell.IsEmpty)
            return false;

        string matName = layer.GetMaterialName(cell.MaterialIndex);
        if (string.IsNullOrWhiteSpace(matName))
            return false;

        BlockMaterialDef def = BlockMaterialCatalog.Resolve(matName);
        _hotbar[ActiveSlotIndex] = BlocksHotbarSlot.ForMaterial(def);
        ActiveShape = cell.Shape;
        ActiveRotation = cell.NormalizedRotation;
        ActiveFlags = cell.Flags;
        CancelPendingTwoClick();
        StateVersion++;
        return true;
    }

    /// <summary>Register or replace a user saved build in <see cref="SavedBuilds"/>.</summary>
    public void AddOrUpdateSavedBuild(VmapSavedBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        for (int i = 0; i < _savedBuilds.Count; i++)
        {
            if (string.Equals(_savedBuilds[i].Id, build.Id, StringComparison.OrdinalIgnoreCase) && !_savedBuilds[i].IsBuiltIn)
            {
                _savedBuilds[i] = build;
                StateVersion++;
                return;
            }
        }
        _savedBuilds.Add(build);
        StateVersion++;
    }

    /// <summary>Look up a saved build by id or display name.</summary>
    public VmapSavedBuild? FindSavedBuild(string? idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
            return null;
        string key = idOrName.Trim();
        for (int i = 0; i < _savedBuilds.Count; i++)
        {
            if (string.Equals(_savedBuilds[i].Id, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(_savedBuilds[i].Name, key, StringComparison.OrdinalIgnoreCase))
            {
                return _savedBuilds[i];
            }
        }
        return null;
    }

    // =========================================================================
    //  Drag & two-click state management
    // =========================================================================

    public void BeginPlaceDrag(BlockCoord startCell)
    {
        DragMode = BlocksDragMode.PlaceFill;
        FillStartCell = startCell;
        StateVersion++;
    }

    public void BeginBreakDrag(BlockCoord startCell)
    {
        DragMode = BlocksDragMode.BreakBox;
        FillStartCell = startCell;
        StateVersion++;
    }

    public void CancelDrag()
    {
        if (DragMode == BlocksDragMode.None && !FillStartCell.HasValue)
            return;
        DragMode = BlocksDragMode.None;
        FillStartCell = null;
        StateVersion++;
    }

    public void SetPendingTwoClick(PendingTwoClickPlacement pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        PendingTwoClick = pending;
        CancelDrag();
        StateVersion++;
    }

    public void CancelPendingTwoClick()
    {
        if (PendingTwoClick is null)
            return;
        PendingTwoClick = null;
        StateVersion++;
    }

    // =========================================================================
    //  Palette search helpers (K5)
    // =========================================================================

    /// <summary>Search built-in semantic block materials by display name, id, meaning, or texture path.</summary>
    public static IReadOnlyList<BlockMaterialDef> SearchMaterials(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return BlockMaterialCatalog.All;

        string[] tokens = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<BlockMaterialDef>();
        IReadOnlyList<BlockMaterialDef> all = BlockMaterialCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            BlockMaterialDef def = all[i];
            string meaningName = def.Meaning.ToString();
            string meaningDesc = DecoratedAsDescription(def.Meaning);
            if (MatchesAllTokens(tokens, def.DisplayName, def.Id, meaningName, meaningDesc, def.TextureName))
                list.Add(def);
        }
        return list;
    }

    /// <summary>Search K6 gameplay pieces (optionally filtered to Lights tab or non-Lights).</summary>
    public static IReadOnlyList<BlocksGameplayPiece> SearchGameplayPieces(string? query, bool? lightsOnly = null)
    {
        string[] tokens = string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var list = new List<BlocksGameplayPiece>();
        IReadOnlyList<BlocksGameplayPiece> all = EditorBlocksGameplay.Catalog;
        for (int i = 0; i < all.Count; i++)
        {
            BlocksGameplayPiece p = all[i];
            if (lightsOnly.HasValue && p.IsLight != lightsOnly.Value)
                continue;
            if (tokens.Length == 0
                || MatchesAllTokens(tokens, p.DisplayName, p.Id, p.ClassName, p.Category.ToString(), p.Description))
            {
                list.Add(p);
            }
        }
        return list;
    }

    /// <summary>Search available saved builds by name, id, or tags.</summary>
    public IReadOnlyList<VmapSavedBuild> SearchSavedBuilds(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return _savedBuilds;

        string[] tokens = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<VmapSavedBuild>();
        for (int i = 0; i < _savedBuilds.Count; i++)
        {
            VmapSavedBuild b = _savedBuilds[i];
            string tagsJoined = string.Join(' ', b.Tags);
            if (MatchesAllTokens(tokens, b.Name, b.Id, tagsJoined, b.Summary))
                list.Add(b);
        }
        return list;
    }

    private static bool MatchesAllTokens(string[] tokens, params string[] fields)
    {
        for (int t = 0; t < tokens.Length; t++)
        {
            string tok = tokens[t];
            bool hit = false;
            for (int f = 0; f < fields.Length; f++)
            {
                if (!string.IsNullOrEmpty(fields[f])
                    && fields[f].Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
                return false;
        }
        return true;
    }

    // =========================================================================
    //  Exact O(1) fill count math (matches FillBlocksOp.IsIncludedInMode)
    // =========================================================================

    /// <summary>
    /// Exact number of cells that <see cref="FillBlocksOp"/> touches inside inclusive box
    /// <paramref name="cornerA"/>..<paramref name="cornerB"/> under <paramref name="mode"/>
    /// (<see cref="BlockFillMode.Solid"/>, <see cref="BlockFillMode.Hollow"/>, or <see cref="BlockFillMode.Frame"/>).
    /// </summary>
    public static long ComputeFillCount(BlockCoord cornerA, BlockCoord cornerB, BlockFillMode mode)
    {
        BlockCoord min = BlockCoord.Min(cornerA, cornerB);
        BlockCoord max = BlockCoord.Max(cornerA, cornerB);
        long w = (long)max.X - min.X + 1;
        long d = (long)max.Y - min.Y + 1;
        long h = (long)max.Z - min.Z + 1;
        if (w <= 0 || d <= 0 || h <= 0)
            return 0;

        long total = w * d * h;
        long ix = Math.Max(0L, w - 2);
        long iy = Math.Max(0L, d - 2);
        long iz = Math.Max(0L, h - 2);

        switch (mode)
        {
            case BlockFillMode.Solid:
                return total;

            case BlockFillMode.Hollow:
                return total - ix * iy * iz;

            case BlockFillMode.Frame:
            {
                long bx = w == 1 ? 1L : 2L;
                long by = d == 1 ? 1L : 2L;
                long bz = h == 1 ? 1L : 2L;
                long strictInterior = ix * iy * iz;
                long faceInteriors = bx * iy * iz + ix * by * iz + ix * iy * bz;
                return total - strictInterior - faceInteriors;
            }

            default:
                return 0;
        }
    }

    // =========================================================================
    //  K4 + K8 Crosshair Raycast, Placement & Refusal Solver
    // =========================================================================

    /// <summary>
    /// Evaluate the Blocks crosshair ray against BOTH <see cref="VmapDocument.Blocks"/> and
    /// <see cref="VmapDocument.Brushes"/> (K8 mixing blocks with brushes), resolve placement and break cells,
    /// check all K4 refusal conditions (reach, player hull overlap, open air, brush break refusal, drag cap),
    /// and compute live Hold-RMB Fill / Hold-LMB Box Break counts and crosshair readouts.
    /// </summary>
    public BlocksAimResult EvaluateAim(
        VmapDocument doc,
        Vector3 eyeOrigin,
        Vector3 eyeDir,
        Vector3? playerMins = null,
        Vector3? playerMaxs = null,
        float reachUnits = DefaultReachUnits,
        VmapPickIndex? pickIndex = null)
    {
        ArgumentNullException.ThrowIfNull(doc);

        float dirLenSq = eyeDir.LengthSquared();
        if (dirLenSq < 1e-12f || !float.IsFinite(dirLenSq))
            return BlocksAimResult.Empty;

        Vector3 dir = eyeDir / MathF.Sqrt(dirLenSq);
        float clampedReach = float.IsFinite(reachUnits) && reachUnits > 0f ? reachUnits : DefaultReachUnits;
        // Probe farther than reach so aiming at a distant wall gives "Too far (move closer)" instead of "Nothing".
        float probeDist = MathF.Max(clampedReach * 4f, 4096f);

        // 1) Raycast both the block layer and document brushes, taking the nearer surface.
        BlockRaycastHit blockHit = doc.Blocks.Raycast(eyeOrigin, dir, probeDist);
        bool hasBrushHit = TryRaycastBrushes(doc, pickIndex, eyeOrigin, dir, probeDist,
            out float brushDist, out Vector3 brushPoint, out Vector3 brushNormal, out int brushId, out string brushMat);

        BlocksHitKind hitKind = BlocksHitKind.None;
        float hitDist = float.MaxValue;
        Vector3 hitPoint = Vector3.Zero;
        Vector3 faceNormal = Vector3.UnitZ;
        BlockCoord hitCell = default;
        BlockCoord placeCell = default;
        BlockCell hitBlock = BlockCell.Empty;
        string hitMaterialName = string.Empty;
        int hitBrushId = 0;

        if (blockHit.Hit && (!hasBrushHit || blockHit.Distance <= brushDist))
        {
            hitKind = BlocksHitKind.Block;
            hitDist = blockHit.Distance;
            hitPoint = blockHit.HitPoint;
            faceNormal = blockHit.FaceNormal;
            hitCell = blockHit.Cell;
            placeCell = blockHit.PlaceCell;
            hitBlock = blockHit.Block;
            hitMaterialName = doc.Blocks.GetMaterialName(blockHit.Block.MaterialIndex);
        }
        else if (hasBrushHit)
        {
            hitKind = BlocksHitKind.Brush;
            hitDist = brushDist;
            hitPoint = brushPoint;
            faceNormal = brushNormal;
            hitBrushId = brushId;
            hitMaterialName = brushMat;

            // K8: Snap placement cell cleanly outside the hit brush face onto the block grid.
            int bs = doc.Blocks.BlockSize;
            Vector3 outsideProbe = brushPoint + brushNormal * (bs * 0.25f);
            placeCell = doc.Blocks.WorldToCell(outsideProbe);
            // If an existing block already occupies that border cell, step one cell along the dominant face axis.
            if (!doc.Blocks.GetCell(placeCell).IsEmpty)
                placeCell += DominantAxisStep(brushNormal);

            Vector3 insideProbe = brushPoint - brushNormal * (bs * 0.25f);
            hitCell = doc.Blocks.WorldToCell(insideProbe);
        }

        bool hasHit = hitKind != BlocksHitKind.None;
        bool withinReach = hasHit && hitDist <= clampedReach + 1e-3f;

        // 2) Evaluate two-click aiming mode (Jump Pad landing / Teleporter destination).
        if (PendingTwoClick is { } pending)
            return EvaluatePendingTwoClickAim(doc, pending, hasHit, hitKind, hitPoint, faceNormal, hitCell, placeCell, hitDist, clampedReach, hitBrushId, hitBlock, hitMaterialName);

        // 3) Evaluate active Hold-RMB Fill or Hold-LMB Box Break drag.
        if (DragMode != BlocksDragMode.None && FillStartCell is { } startCell)
        {
            return EvaluateDragAim(
                doc, startCell, DragMode,
                hasHit, withinReach, hitKind, hitCell, placeCell, faceNormal, hitPoint, hitDist,
                hitBrushId, hitBlock, hitMaterialName,
                playerMins, playerMaxs);
        }

        // 4) Resting single-block / gameplay / saved-build aim evaluation & refusal checks.
        bool canBreak = false;
        string? breakRefusal = null;
        if (!hasHit)
        {
            breakRefusal = RefusalNothingToBreak;
        }
        else if (!withinReach)
        {
            breakRefusal = RefusalTooFar;
        }
        else if (hitKind == BlocksHitKind.Brush)
        {
            breakRefusal = RefusalBrushBreak;
        }
        else
        {
            canBreak = true;
        }

        bool canPlace = false;
        string? placeRefusal = null;
        if (!hasHit)
        {
            placeRefusal = RefusalNothingToPlace;
        }
        else if (!withinReach)
        {
            placeRefusal = RefusalTooFar;
        }
        else if (ActiveSlot.Kind == BlocksSlotKind.Material
                 && CellOverlapsPlayer(doc.Blocks, placeCell, playerMins, playerMaxs))
        {
            placeRefusal = RefusalPlayerStanding;
        }
        else
        {
            canPlace = true;
        }

        int blockSize = doc.Blocks.BlockSize;
        var singleWorldSize = new Vector3(blockSize, blockSize, blockSize);
        BlocksAimReadout readout = BuildRestingReadout(
            doc, hitKind, hitDist, blockSize, canPlace, canBreak, placeRefusal, breakRefusal);

        return new BlocksAimResult(
            HasHit: hasHit,
            HitKind: hitKind,
            HitCell: hitCell,
            PlaceCell: placeCell,
            FaceNormal: faceNormal,
            HitPoint: hitPoint,
            Distance: hasHit ? hitDist : 0f,
            HitBrushId: hitBrushId,
            HitBlock: hitBlock,
            HitMaterialName: hitMaterialName,
            CanPlace: canPlace,
            CanBreak: canBreak,
            PlaceRefusal: placeRefusal,
            BreakRefusal: breakRefusal,
            IsDragActive: false,
            DragMode: BlocksDragMode.None,
            BoxMin: placeCell,
            BoxMax: placeCell,
            BoxWidthCells: hasHit ? 1 : 0,
            BoxDepthCells: hasHit ? 1 : 0,
            BoxHeightCells: hasHit ? 1 : 0,
            BoxWorldSize: hasHit ? singleWorldSize : Vector3.Zero,
            AffectedBlockCount: canPlace ? 1 : 0,
            Readout: readout);
    }

    private BlocksAimResult EvaluatePendingTwoClickAim(
        VmapDocument doc,
        PendingTwoClickPlacement pending,
        bool hasHit,
        BlocksHitKind hitKind,
        Vector3 hitPoint,
        Vector3 faceNormal,
        BlockCoord hitCell,
        BlockCoord placeCell,
        float hitDist,
        float clampedReach,
        int hitBrushId,
        BlockCell hitBlock,
        string hitMaterialName)
    {
        if (pending.Mode == BlocksPlacementMode.TwoClickJumpPad)
        {
            // Jump pad landing may be aimed anywhere in the world (no short reach cap — you often aim across a whole arena!).
            bool canConfirm = hasHit;
            Vector3 landingPos = hasHit ? hitPoint + faceNormal * 24f : Vector3.Zero;
            string title;
            string subtitle = string.Empty;
            string? refusal = null;
            EditorStatusTone tone = EditorStatusTone.Info;

            if (!hasHit)
            {
                title = "Aim Jump Pad Landing";
                refusal = "Aim at a floor or platform for the landing spot";
                tone = EditorStatusTone.Warn;
            }
            else
            {
                JumpPadArc preview = EditorBlocksGameplay.PreviewJumpPadArc(doc, pending, landingPos);
                string flightStr = preview.FlightTimeSeconds.ToString("0.00", CultureInfo.InvariantCulture);
                if (preview.HitsCeiling)
                {
                    title = $"Jump Pad Landing · {flightStr}s (Hits ceiling)";
                    subtitle = "Raise ceiling or aim lower";
                    tone = EditorStatusTone.Warn;
                }
                else if (preview.MissesTarget)
                {
                    title = $"Jump Pad Landing · {flightStr}s (Obstructed)";
                    subtitle = "Path clips geometry before target";
                    tone = EditorStatusTone.Warn;
                }
                else
                {
                    title = $"Jump Pad Landing · {flightStr}s";
                    subtitle = $"Clear arc · apex Z {preview.Apex.Z.ToString("0", CultureInfo.InvariantCulture)}";
                    tone = EditorStatusTone.Good;
                }
            }

            var readout = new BlocksAimReadout(
                Title: title,
                Subtitle: subtitle,
                HintLine: "Click to place landing target · Esc cancel",
                HasRefusal: refusal is not null,
                RefusalText: refusal,
                Tone: tone);

            return new BlocksAimResult(
                HasHit: hasHit,
                HitKind: hitKind,
                HitCell: hitCell,
                PlaceCell: placeCell,
                FaceNormal: faceNormal,
                HitPoint: landingPos,
                Distance: hasHit ? hitDist : 0f,
                HitBrushId: hitBrushId,
                HitBlock: hitBlock,
                HitMaterialName: hitMaterialName,
                CanPlace: canConfirm,
                CanBreak: false,
                PlaceRefusal: refusal,
                BreakRefusal: null,
                IsDragActive: false,
                DragMode: BlocksDragMode.None,
                BoxMin: placeCell,
                BoxMax: placeCell,
                BoxWidthCells: 1,
                BoxDepthCells: 1,
                BoxHeightCells: 1,
                BoxWorldSize: Vector3.Zero,
                AffectedBlockCount: canConfirm ? 1 : 0,
                Readout: readout);
        }

        // Two-click Teleporter destination
        bool teleOk = hasHit && hitDist <= MathF.Max(clampedReach * 4f, 4096f);
        string? teleRefusal = teleOk ? null : "Aim at a block or floor for the teleporter destination";
        var teleReadout = new BlocksAimReadout(
            Title: $"Teleporter Destination ({pending.TargetName})",
            Subtitle: $"Exit facing {(ActiveRotation * 90).ToString(CultureInfo.InvariantCulture)}°",
            HintLine: "Click to place destination · R turn exit · Esc cancel",
            HasRefusal: teleRefusal is not null,
            RefusalText: teleRefusal,
            Tone: teleOk ? EditorStatusTone.Info : EditorStatusTone.Warn);

        return new BlocksAimResult(
            HasHit: hasHit,
            HitKind: hitKind,
            HitCell: hitCell,
            PlaceCell: placeCell,
            FaceNormal: faceNormal,
            HitPoint: hitPoint,
            Distance: hasHit ? hitDist : 0f,
            HitBrushId: hitBrushId,
            HitBlock: hitBlock,
            HitMaterialName: hitMaterialName,
            CanPlace: teleOk,
            CanBreak: false,
            PlaceRefusal: teleRefusal,
            BreakRefusal: null,
            IsDragActive: false,
            DragMode: BlocksDragMode.None,
            BoxMin: placeCell,
            BoxMax: placeCell,
            BoxWidthCells: 1,
            BoxDepthCells: 1,
            BoxHeightCells: 1,
            BoxWorldSize: Vector3.Zero,
            AffectedBlockCount: teleOk ? 1 : 0,
            Readout: teleReadout);
    }

    private BlocksAimResult EvaluateDragAim(
        VmapDocument doc,
        BlockCoord startCell,
        BlocksDragMode dragMode,
        bool hasHit,
        bool withinReach,
        BlocksHitKind hitKind,
        BlockCoord hitCell,
        BlockCoord placeCell,
        Vector3 faceNormal,
        Vector3 hitPoint,
        float hitDist,
        int hitBrushId,
        BlockCell hitBlock,
        string hitMaterialName,
        Vector3? playerMins,
        Vector3? playerMaxs)
    {
        BlockCoord endCell = dragMode == BlocksDragMode.PlaceFill
            ? (hasHit && withinReach ? placeCell : startCell)
            : (hasHit && withinReach && hitKind == BlocksHitKind.Block ? hitCell : startCell);

        BlockCoord min = BlockCoord.Min(startCell, endCell);
        BlockCoord max = BlockCoord.Max(startCell, endCell);
        int w = max.X - min.X + 1;
        int d = max.Y - min.Y + 1;
        int h = max.Z - min.Z + 1;
        int bs = doc.Blocks.BlockSize;
        var worldSize = new Vector3(w * (float)bs, d * (float)bs, h * (float)bs);
        string sizeText = $"{(w * bs).ToString(CultureInfo.InvariantCulture)} × {(d * bs).ToString(CultureInfo.InvariantCulture)} × {(h * bs).ToString(CultureInfo.InvariantCulture)} u";

        if (dragMode == BlocksDragMode.PlaceFill)
        {
            long exactCount = ComputeFillCount(min, max, ActiveFillMode);
            bool tooLarge = exactCount > MaxDragFillBlocks;
            bool overlapsPlayer = !tooLarge && FillOverlapsPlayer(doc.Blocks, min, max, ActiveFillMode, playerMins, playerMaxs);

            bool canPlace = !tooLarge && !overlapsPlayer;
            string? refusal = tooLarge
                ? RefusalFillTooLarge
                : overlapsPlayer
                    ? RefusalPlayerStanding
                    : null;

            string modeLabel = ActiveFillMode.ToString();
            int clampedCount = (int)Math.Min(exactCount, int.MaxValue);
            string title = $"Fill {w}×{d}×{h} {modeLabel} ({clampedCount.ToString(CultureInfo.InvariantCulture)} {(clampedCount == 1 ? "block" : "blocks")})";

            var readout = new BlocksAimReadout(
                Title: title,
                Subtitle: sizeText,
                HintLine: "Wheel: mode · Release to place · LMB cancel",
                HasRefusal: refusal is not null,
                RefusalText: refusal,
                Tone: refusal is not null ? EditorStatusTone.Bad : EditorStatusTone.Accent);

            return new BlocksAimResult(
                HasHit: hasHit,
                HitKind: hitKind,
                HitCell: hitCell,
                PlaceCell: endCell,
                FaceNormal: faceNormal,
                HitPoint: hitPoint,
                Distance: hasHit ? hitDist : 0f,
                HitBrushId: hitBrushId,
                HitBlock: hitBlock,
                HitMaterialName: hitMaterialName,
                CanPlace: canPlace,
                CanBreak: false,
                PlaceRefusal: refusal,
                BreakRefusal: null,
                IsDragActive: true,
                DragMode: BlocksDragMode.PlaceFill,
                BoxMin: min,
                BoxMax: max,
                BoxWidthCells: w,
                BoxDepthCells: d,
                BoxHeightCells: h,
                BoxWorldSize: worldSize,
                AffectedBlockCount: clampedCount,
                Readout: readout);
        }

        // Hold-LMB Box Break
        long spanCells = (long)w * d * h;
        bool breakTooLarge = spanCells > MaxDragFillBlocks;
        int occupiedCount = 0;
        if (!breakTooLarge)
        {
            for (int z = min.Z; z <= max.Z; z++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int x = min.X; x <= max.X; x++)
            {
                if (!doc.Blocks.GetCell(x, y, z).IsEmpty)
                    occupiedCount++;
            }
        }

        string? breakRefusal = breakTooLarge
            ? RefusalFillTooLarge
            : occupiedCount == 0
                ? RefusalNothingToBreak
                : null;
        bool canBreak = breakRefusal is null;

        string breakTitle = $"Break {w}×{d}×{h} ({occupiedCount.ToString(CultureInfo.InvariantCulture)} {(occupiedCount == 1 ? "block" : "blocks")})";
        var breakReadout = new BlocksAimReadout(
            Title: breakTitle,
            Subtitle: sizeText,
            HintLine: "Release to break · RMB cancel",
            HasRefusal: breakRefusal is not null,
            RefusalText: breakRefusal,
            Tone: breakRefusal is not null ? EditorStatusTone.Warn : EditorStatusTone.Bad);

        return new BlocksAimResult(
            HasHit: hasHit,
            HitKind: hitKind,
            HitCell: endCell,
            PlaceCell: placeCell,
            FaceNormal: faceNormal,
            HitPoint: hitPoint,
            Distance: hasHit ? hitDist : 0f,
            HitBrushId: hitBrushId,
            HitBlock: hitBlock,
            HitMaterialName: hitMaterialName,
            CanPlace: false,
            CanBreak: canBreak,
            PlaceRefusal: null,
            BreakRefusal: breakRefusal,
            IsDragActive: true,
            DragMode: BlocksDragMode.BreakBox,
            BoxMin: min,
            BoxMax: max,
            BoxWidthCells: w,
            BoxDepthCells: d,
            BoxHeightCells: h,
            BoxWorldSize: worldSize,
            AffectedBlockCount: occupiedCount,
            Readout: breakReadout);
    }

    private BlocksAimReadout BuildRestingReadout(
        VmapDocument doc,
        BlocksHitKind hitKind,
        float hitDist,
        int blockSize,
        bool canPlace,
        bool canBreak,
        string? placeRefusal,
        string? breakRefusal)
    {
        BlocksHotbarSlot slot = ActiveSlot;
        string itemTitle = slot.Kind switch
        {
            BlocksSlotKind.Material => $"{slot.DisplayName} ({FormatShapeLabel(ActiveShape, ActiveFlags)})",
            BlocksSlotKind.GameplayPiece => slot.DisplayName,
            BlocksSlotKind.SavedBuild => $"Stamp: {slot.DisplayName}",
            _ => slot.DisplayName,
        };

        string subtitle = slot.Kind switch
        {
            BlocksSlotKind.Material => $"{slot.Meaning} · {blockSize.ToString(CultureInfo.InvariantCulture)}u",
            BlocksSlotKind.GameplayPiece => "Gameplay piece · snaps to grid",
            BlocksSlotKind.SavedBuild => FindSavedBuild(slot.ItemId)?.Summary ?? "Saved build",
            _ => string.Empty,
        };

        if (hitKind == BlocksHitKind.None)
        {
            return new BlocksAimReadout(
                Title: itemTitle,
                Subtitle: subtitle,
                HintLine: "Aim at a block or brush surface",
                HasRefusal: true,
                RefusalText: RefusalNothingToBreak,
                Tone: EditorStatusTone.Neutral);
        }

        if (!canPlace && !canBreak)
        {
            string reason = placeRefusal ?? breakRefusal ?? RefusalTooFar;
            return new BlocksAimReadout(
                Title: itemTitle,
                Subtitle: $"{(int)MathF.Round(hitDist / MathF.Max(1f, blockSize))} blocks away",
                HintLine: "Move closer to build",
                HasRefusal: true,
                RefusalText: reason,
                Tone: EditorStatusTone.Warn);
        }

        if (!canPlace && placeRefusal is not null)
        {
            return new BlocksAimReadout(
                Title: itemTitle,
                Subtitle: subtitle,
                HintLine: canBreak ? "LMB Break · Step back to place" : "Step back to place",
                HasRefusal: true,
                RefusalText: placeRefusal,
                Tone: EditorStatusTone.Bad);
        }

        if (hitKind == BlocksHitKind.Brush)
        {
            return new BlocksAimReadout(
                Title: itemTitle,
                Subtitle: $"{subtitle} · against brush",
                HintLine: "RMB Place · LMB: Brush (edit in Fly/Radiant)",
                HasRefusal: false,
                RefusalText: breakRefusal,
                Tone: EditorStatusTone.Info);
        }

        string hint = slot.Kind switch
        {
            BlocksSlotKind.Material => "LMB Break · RMB Place · Hold RMB Fill · MMB Pick",
            BlocksSlotKind.GameplayPiece => "RMB Place piece · LMB Break block · R Turn",
            BlocksSlotKind.SavedBuild => "RMB Stamp build · R Turn · LMB Break block",
            _ => "LMB Break · RMB Place",
        };

        return new BlocksAimReadout(
            Title: itemTitle,
            Subtitle: subtitle,
            HintLine: hint,
            HasRefusal: false,
            RefusalText: null,
            Tone: EditorStatusTone.Neutral);
    }

    // =========================================================================
    //  Op builders (Place, Fill, Break, Stamp)
    // =========================================================================

    /// <summary>
    /// Build the undoable edit op corresponding to confirming the current placement/fill/stamp action
    /// for <paramref name="aim"/>. Returns null if refused or not applicable.
    /// </summary>
    public IVmapOp? BuildPlaceOp(VmapDocument doc, BlocksAimResult aim)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(aim);

        if (!aim.CanPlace)
            return null;

        if (aim.IsDragActive && aim.DragMode == BlocksDragMode.PlaceFill)
        {
            if (ActiveSlot.Kind != BlocksSlotKind.Material)
                return null;

            if (aim.BoxMin == aim.BoxMax)
                return SetBlockOp.Place(aim.BoxMin, ActiveSlot.ItemId, ActiveShape, ActiveRotation, ActiveFlags);

            return new FillBlocksOp(
                aim.BoxMin,
                aim.BoxMax,
                ActiveFillMode,
                ActiveSlot.ItemId,
                ActiveShape,
                ActiveRotation,
                ActiveFlags);
        }

        switch (ActiveSlot.Kind)
        {
            case BlocksSlotKind.Material:
                return SetBlockOp.Place(aim.PlaceCell, ActiveSlot.ItemId, ActiveShape, ActiveRotation, ActiveFlags);

            case BlocksSlotKind.GameplayPiece:
                if (!EditorBlocksGameplay.TryGet(ActiveSlot.ItemId, out BlocksGameplayPiece? piece))
                    return null;
                if (piece.PlacementMode == BlocksPlacementMode.SingleClick)
                    return EditorBlocksGameplay.BuildSingleClickPlaceOp(doc, piece, aim.PlaceCell, ActiveRotation);
                return null; // Two-click pieces use BeginTwoClick* helpers so targetName & padId are tracked.

            case BlocksSlotKind.SavedBuild:
                if (FindSavedBuild(ActiveSlot.ItemId) is not { } build)
                    return null;
                return VmapSavedBuild.BuildStampOp(doc, build, aim.PlaceCell, ActiveRotation);

            default:
                return null;
        }
    }

    /// <summary>
    /// Build the undoable break op (single <see cref="SetBlockOp.Break"/> or multi-cell <see cref="FillBlocksOp"/>)
    /// for <paramref name="aim"/>. Returns null when breaking is refused (e.g. brush or open air).
    /// </summary>
    public IVmapBlockOp? BuildBreakOp(BlocksAimResult aim)
    {
        ArgumentNullException.ThrowIfNull(aim);
        if (!aim.CanBreak)
            return null;

        if (aim.IsDragActive && aim.DragMode == BlocksDragMode.BreakBox)
        {
            if (aim.BoxMin == aim.BoxMax)
                return SetBlockOp.Break(aim.BoxMin);
            return new FillBlocksOp(aim.BoxMin, aim.BoxMax, BlockFillMode.Solid, string.Empty);
        }

        return SetBlockOp.Break(aim.HitCell);
    }

    // =========================================================================
    //  Display & "Materials are meanings" copy (Mockup 6)
    // =========================================================================

    public static string FormatShapeLabel(BlockShape shape, byte flags = 0)
    {
        if (shape == BlockShape.Slab && (flags & BlockCell.FlagTopHalf) != 0)
            return "Top Slab";
        return shape.ToString();
    }

    public static string FormatRotationDegrees(byte rotation) => (rotation & 3) switch
    {
        1 => "90°",
        2 => "180°",
        3 => "270°",
        _ => "0°",
    };

    /// <summary>Plain-English description of what this <see cref="BlockMeaning"/> becomes when Phase 4 Decorate runs.</summary>
    public static string DecoratedAsDescription(BlockMeaning meaning) => meaning switch
    {
        BlockMeaning.Wall => "Primary theme wall with trim & wear",
        BlockMeaning.Stone => "Masonry / rock architecture",
        BlockMeaning.Floor => "Walkable floor deck & tilework",
        BlockMeaning.Roof => "Roofing, ceiling vault, or cornice",
        BlockMeaning.Window => "Window in the theme's frame",
        BlockMeaning.Glass => "Clear glazed pane / skylight",
        BlockMeaning.Lamp => "Theme light fixture & warm glow",
        BlockMeaning.Frame => "Structural beam, girder, or archway frame",
        BlockMeaning.Trim => "Accent trim band & edge moulding",
        BlockMeaning.Wood => "Timber deck, rafters, or planking",
        BlockMeaning.Metal => "Industrial metal plating & ribs",
        BlockMeaning.Sand => "Natural sandstone / earthen bank",
        BlockMeaning.Foliage => "Moss, vines, or terrain greenery",
        BlockMeaning.Water => "Swimmable water basin & ripples",
        _ => "General structural solid",
    };

    /// <summary>Plain-English functional note for a built-in block material shown in the K5 palette inspector.</summary>
    public static string MaterialNote(BlockMaterialDef def)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (def.IsLiquid)
            return "Swimmable water volume. Light passes through; players can swim inside.";
        if (def.IsTranslucent)
            return "See-through and solid. Light passes; shots and players do not.";
        if (def.IsEmissive)
            return "Glowing light block. Tells the decorator and light baker to place a bright fixture here.";
        return $"Solid architectural block tagged as '{def.Meaning}'. Decorate reads this meaning automatically.";
    }

    // =========================================================================
    //  Internal geometry helpers (K8 brush raycast + player hull overlap)
    // =========================================================================

    private static bool CellOverlapsPlayer(
        VmapBlockLayer blocks,
        BlockCoord cell,
        Vector3? playerMins,
        Vector3? playerMaxs)
    {
        if (!playerMins.HasValue || !playerMaxs.HasValue)
            return false;

        const float inset = 0.05f;
        Vector3 cMin = blocks.CellToWorldMin(cell) + new Vector3(inset, inset, inset);
        Vector3 cMax = blocks.CellToWorldMax(cell) - new Vector3(inset, inset, inset);
        Vector3 pMin = playerMins.Value;
        Vector3 pMax = playerMaxs.Value;

        return cMin.X < pMax.X && cMax.X > pMin.X
            && cMin.Y < pMax.Y && cMax.Y > pMin.Y
            && cMin.Z < pMax.Z && cMax.Z > pMin.Z;
    }

    private static bool FillOverlapsPlayer(
        VmapBlockLayer blocks,
        BlockCoord min,
        BlockCoord max,
        BlockFillMode mode,
        Vector3? playerMins,
        Vector3? playerMaxs)
    {
        if (!playerMins.HasValue || !playerMaxs.HasValue)
            return false;

        // Coarse AABB reject first so fills far from the player cost ~6 float comparisons.
        const float inset = 0.05f;
        Vector3 boxMin = blocks.CellToWorldMin(min) + new Vector3(inset, inset, inset);
        Vector3 boxMax = blocks.CellToWorldMax(max) - new Vector3(inset, inset, inset);
        Vector3 pMin = playerMins.Value;
        Vector3 pMax = playerMaxs.Value;

        if (boxMax.X <= pMin.X || boxMin.X >= pMax.X
            || boxMax.Y <= pMin.Y || boxMin.Y >= pMax.Y
            || boxMax.Z <= pMin.Z || boxMin.Z >= pMax.Z)
        {
            return false;
        }

        if (mode == BlockFillMode.Solid)
            return true;

        // For Hollow / Frame, check only cells intersecting the player's AABB so building walls around yourself works!
        BlockCoord pCellMin = BlockCoord.Max(min, blocks.WorldToCell(pMin + new Vector3(inset)));
        BlockCoord pCellMax = BlockCoord.Min(max, blocks.WorldToCell(pMax - new Vector3(inset)));

        for (int z = pCellMin.Z; z <= pCellMax.Z; z++)
        for (int y = pCellMin.Y; y <= pCellMax.Y; y++)
        for (int x = pCellMin.X; x <= pCellMax.X; x++)
        {
            var c = new BlockCoord(x, y, z);
            if (FillBlocksOp.IsIncludedInMode(c, min, max, mode)
                && CellOverlapsPlayer(blocks, c, playerMins, playerMaxs))
            {
                return true;
            }
        }
        return false;
    }

    private static BlockCoord DominantAxisStep(Vector3 normal)
    {
        float ax = MathF.Abs(normal.X);
        float ay = MathF.Abs(normal.Y);
        float az = MathF.Abs(normal.Z);
        if (ax >= ay && ax >= az)
            return new BlockCoord(normal.X >= 0f ? 1 : -1, 0, 0);
        if (ay >= az)
            return new BlockCoord(0, normal.Y >= 0f ? 1 : -1, 0);
        return new BlockCoord(0, 0, normal.Z >= 0f ? 1 : -1);
    }

    private static bool TryRaycastBrushes(
        VmapDocument doc,
        VmapPickIndex? pickIndex,
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        out float bestDist,
        out Vector3 bestPoint,
        out Vector3 bestNormal,
        out int bestBrushId,
        out string bestMaterial)
    {
        bestDist = maxDist;
        bestPoint = Vector3.Zero;
        bestNormal = Vector3.UnitZ;
        bestBrushId = 0;
        bestMaterial = string.Empty;

        if (doc.Brushes.Count == 0)
            return false;

        if (pickIndex is not null && pickIndex.Entries.Count > 0)
        {
            VmapPickResult pick = VmapPicking.Pick(
                pickIndex, origin, dir, VmapSelectionKind.Face, grabRadius: 0f, maxDistance: maxDist);
            if (pick.Hit && pick.Selection.Kind is VmapSelectionKind.Brush or VmapSelectionKind.Face
                && pick.Distance <= maxDist)
            {
                bestDist = pick.Distance;
                bestPoint = pick.Point;
                bestNormal = pick.Normal;
                bestBrushId = pick.Selection.BrushId;
                if (doc.FindBrush(bestBrushId) is { } b
                    && pick.Selection.FaceIndex >= 0
                    && pick.Selection.FaceIndex < b.Faces.Count)
                {
                    bestMaterial = b.Faces[pick.Selection.FaceIndex].Material;
                }
                return true;
            }
            return false;
        }

        // Direct convex half-space raycast against doc.Brushes (zero VmapPickIndex allocation for tests/tools).
        bool hit = false;
        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            VmapBrush b = doc.Brushes[i];
            if (b.IsToolBrush || b.Faces.Count < 4)
                continue;

            if (!IntersectRayConvexBrush(b, origin, dir, bestDist, out float tEnter, out Vector3 normal, out string mat))
                continue;

            bestDist = tEnter;
            bestPoint = origin + dir * tEnter;
            bestNormal = normal;
            bestBrushId = b.Id;
            bestMaterial = mat;
            hit = true;
        }
        return hit;
    }

    private static bool IntersectRayConvexBrush(
        VmapBrush brush,
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        out float enterT,
        out Vector3 enterNormal,
        out string enterMaterial)
    {
        enterT = 0f;
        float exitT = maxDist;
        enterNormal = Vector3.UnitZ;
        enterMaterial = string.Empty;
        bool crossedEntry = false;

        for (int i = 0; i < brush.Faces.Count; i++)
        {
            VmapFace face = brush.Faces[i];
            VmapPlane p = face.Plane;
            float dist = p.Distance(origin);
            float denom = Vector3.Dot(p.Normal, dir);

            if (MathF.Abs(denom) < 1e-8f)
            {
                if (dist > 1e-4f)
                    return false;
                continue;
            }

            float t = -dist / denom;
            if (denom < 0f)
            {
                // Entering half-space (front face)
                if (t > enterT)
                {
                    enterT = t;
                    enterNormal = p.Normal;
                    enterMaterial = face.Material;
                    crossedEntry = true;
                }
            }
            else
            {
                // Leaving half-space (back face)
                if (t < exitT)
                    exitT = t;
            }

            if (enterT > exitT)
                return false;
        }

        return crossedEntry && enterT >= 0f && enterT <= exitT && enterT <= maxDist;
    }
}
