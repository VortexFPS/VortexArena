using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>Logical grouping for block-grid gameplay pieces in the K5 palette (backlog K6).</summary>
public enum BlocksGameplayCategory : byte
{
    Spawns = 0,
    Pickups = 1,
    Weapons = 2,
    Movement = 3,
    Objectives = 4,
    Lights = 5,
}

/// <summary>Placement workflow for a <see cref="BlocksGameplayPiece"/>.</summary>
public enum BlocksPlacementMode : byte
{
    /// <summary>Single click places the entity immediately on the snapped block cell.</summary>
    SingleClick = 0,

    /// <summary>First click places <c>trigger_push</c> on the cell; second click places <c>target_position</c> anywhere in the world with a live ballistic arc preview.</summary>
    TwoClickJumpPad = 1,

    /// <summary>First click places <c>trigger_teleport</c> on the cell; second click places <c>misc_teleporter_dest</c> linked by auto-generated <c>target</c>/<c>targetname</c>.</summary>
    TwoClickTeleporter = 2,
}

/// <summary>
/// Definition of one block-grid-snapped gameplay piece available in the Blocks workspace (backlog K6,
/// overhaul plan §8, mockups 5–6).
/// </summary>
public sealed record BlocksGameplayPiece(
    string Id,
    string DisplayName,
    string ClassName,
    BlocksGameplayCategory Category,
    BlocksPlacementMode PlacementMode,
    string Description,
    uint PreviewRgba,
    EditorIconId Icon,
    float FloorClearanceUnits,
    IReadOnlyDictionary<string, string>? DefaultFields = null)
{
    /// <summary>True when this piece belongs to the Lights tab of the Blocks palette.</summary>
    public bool IsLight => Category == BlocksGameplayCategory.Lights;
}

/// <summary>
/// Active in-progress two-click placement state for a Jump Pad (<c>trigger_push</c> -> <c>target_position</c>)
/// or Teleporter Pair (<c>trigger_teleport</c> -> <c>misc_teleporter_dest</c>) (backlog K6).
/// </summary>
public sealed record PendingTwoClickPlacement(
    BlocksPlacementMode Mode,
    string PieceId,
    string TargetName,
    BlockCoord PadCell,
    Vector3 PadOrigin,
    int PadEntityId,
    float JumpPadHeight = 64f);

/// <summary>
/// Catalog and placement op builders for K6 Gameplay Pieces on the Block Grid.
///
/// Every placement produces a standard, undoable, wire-replicable <see cref="AddObjectsOp"/> whose entities
/// (and trigger brush volumes for jump pads / teleporters) work immediately on <c>F9</c> playtest.
/// </summary>
public static class EditorBlocksGameplay
{
    private const int Q3ContentsTrigger = 0x40000000;
    private const string TriggerMaterial = "textures/common/trigger";

    private static readonly IReadOnlyDictionary<string, string> EmptyFields =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static readonly BlocksGameplayPiece[] Entries =
    {
        // ---- Spawns ----
        new(
            Id: "spawn_dm",
            DisplayName: "Deathmatch Spawn",
            ClassName: "info_player_deathmatch",
            Category: BlocksGameplayCategory.Spawns,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Free-for-all player spawn point snapped cleanly onto the block floor.",
            PreviewRgba: 0x5CE07EFFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 24f),
        new(
            Id: "spawn_red",
            DisplayName: "Red Spawn",
            ClassName: "info_player_team1",
            Category: BlocksGameplayCategory.Spawns,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Red team spawn point for TDM, CTF, and team modes.",
            PreviewRgba: 0xF05252FFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 24f),
        new(
            Id: "spawn_blue",
            DisplayName: "Blue Spawn",
            ClassName: "info_player_team2",
            Category: BlocksGameplayCategory.Spawns,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Blue team spawn point for TDM, CTF, and team modes.",
            PreviewRgba: 0x4B8DF8FFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 24f),

        // ---- Pickups ----
        new(
            Id: "item_armor",
            DisplayName: "Armor",
            ClassName: "item_armor_big",
            Category: BlocksGameplayCategory.Pickups,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Big armor pickup (+50 armor) snapped to the block cell center.",
            PreviewRgba: 0xE6B830FFu,
            Icon: EditorIconId.StatusOk,
            FloorClearanceUnits: 16f),
        new(
            Id: "item_mega",
            DisplayName: "Mega Health",
            ClassName: "item_health_mega",
            Category: BlocksGameplayCategory.Pickups,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Mega health orb (+100 health overstack) for key arena control points.",
            PreviewRgba: 0x4CC9F0FFu,
            Icon: EditorIconId.StatusOk,
            FloorClearanceUnits: 16f),
        new(
            Id: "item_health",
            DisplayName: "Health",
            ClassName: "item_health_medium",
            Category: BlocksGameplayCategory.Pickups,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Medium health pack (+25 health) snapped to the block cell.",
            PreviewRgba: 0x6FD08CFFu,
            Icon: EditorIconId.StatusOk,
            FloorClearanceUnits: 16f),

        // ---- Weapons ----
        new(
            Id: "weapon_rocket",
            DisplayName: "Rocket Launcher",
            ClassName: "weapon_devastator",
            Category: BlocksGameplayCategory.Weapons,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Devastator rocket launcher pickup with splash rockets.",
            PreviewRgba: 0xF0731CFFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),
        new(
            Id: "weapon_vortex",
            DisplayName: "Railgun / Vortex",
            ClassName: "weapon_vortex",
            Category: BlocksGameplayCategory.Weapons,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Vortex hitscan energy sniper railgun pickup.",
            PreviewRgba: 0x52C4FFFFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),
        new(
            Id: "weapon_electro",
            DisplayName: "Electro",
            ClassName: "weapon_electro",
            Category: BlocksGameplayCategory.Weapons,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Electro plasma beam and combo-orb launcher pickup.",
            PreviewRgba: 0x6E8BFFFFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),
        new(
            Id: "weapon_shotgun",
            DisplayName: "Shotgun",
            ClassName: "weapon_shotgun",
            Category: BlocksGameplayCategory.Weapons,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Close-quarters shotgun pickup.",
            PreviewRgba: 0xD4A373FFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),

        // ---- Movement (two-click linked pads) ----
        new(
            Id: "jump_pad",
            DisplayName: "Jump Pad",
            ClassName: "trigger_push",
            Category: BlocksGameplayCategory.Movement,
            PlacementMode: BlocksPlacementMode.TwoClickJumpPad,
            Description: "Click 1 places the launch pad; Click 2 aims the landing spot with a live ballistic arc.",
            PreviewRgba: 0x36E2B0FFu,
            Icon: EditorIconId.ToolWaypoint,
            FloorClearanceUnits: 4f,
            DefaultFields: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["noise"] = "misc/jumppad.wav",
            }),
        new(
            Id: "teleporter",
            DisplayName: "Teleporter Pad",
            ClassName: "trigger_teleport",
            Category: BlocksGameplayCategory.Movement,
            PlacementMode: BlocksPlacementMode.TwoClickTeleporter,
            Description: "Click 1 places the entrance pad; Click 2 places the linked destination.",
            PreviewRgba: 0xC77DFFFFu,
            Icon: EditorIconId.ToolWaypoint,
            FloorClearanceUnits: 4f),

        // ---- Objectives ----
        new(
            Id: "flag_red",
            DisplayName: "Red Flag",
            ClassName: "item_flag_team1",
            Category: BlocksGameplayCategory.Objectives,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Capture the Flag red team flag base.",
            PreviewRgba: 0xFF4D5AFFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),
        new(
            Id: "flag_blue",
            DisplayName: "Blue Flag",
            ClassName: "item_flag_team2",
            Category: BlocksGameplayCategory.Objectives,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Capture the Flag blue team flag base.",
            PreviewRgba: 0x3B82F6FFu,
            Icon: EditorIconId.ToolEntity,
            FloorClearanceUnits: 16f),

        // ---- Lights ----
        new(
            Id: "light_point",
            DisplayName: "Point Light",
            ClassName: "light",
            Category: BlocksGameplayCategory.Lights,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Neutral white point light fixture illuminating the surrounding area.",
            PreviewRgba: 0xFFF7DCFFu,
            Icon: EditorIconId.ToolLight,
            FloorClearanceUnits: 16f,
            DefaultFields: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["light"] = "300",
                ["_color"] = "1 1 1",
            }),
        new(
            Id: "light_torch",
            DisplayName: "Warm Torch Light",
            ClassName: "light",
            Category: BlocksGameplayCategory.Lights,
            PlacementMode: BlocksPlacementMode.SingleClick,
            Description: "Warm amber torch/lantern light for atmosphere and highlights.",
            PreviewRgba: 0xFFB84DFFu,
            Icon: EditorIconId.ToolLight,
            FloorClearanceUnits: 16f,
            DefaultFields: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["light"] = "220",
                ["_color"] = "1 0.72 0.35",
            }),
    };

    private static readonly Dictionary<string, BlocksGameplayPiece> ById = BuildLookup();

    /// <summary>All 16 block-grid gameplay pieces in palette display order.</summary>
    public static IReadOnlyList<BlocksGameplayPiece> Catalog => Entries;

    /// <summary>Look up a gameplay piece by its stable id (e.g. <c>"spawn_dm"</c>, <c>"jump_pad"</c>).</summary>
    public static bool TryGet(string? id, out BlocksGameplayPiece piece)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            piece = null!;
            return false;
        }
        return ById.TryGetValue(id.Trim(), out piece!);
    }

    /// <summary>Compute the exact Quake-space world origin for <paramref name="piece"/> snapped to <paramref name="cell"/>.</summary>
    public static Vector3 ComputeCellAnchorOrigin(VmapBlockLayer blocks, BlockCoord cell, BlocksGameplayPiece piece)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(piece);

        float bs = blocks.BlockSize;
        float zOffset = piece.IsLight ? bs * 0.5f : piece.FloorClearanceUnits;
        return new Vector3(
            (cell.X + 0.5f) * bs,
            (cell.Y + 0.5f) * bs,
            cell.Z * bs + zOffset);
    }

    /// <summary>
    /// Build an atomic, undoable, wire-replicable <see cref="AddObjectsOp"/> placing a single-click
    /// gameplay piece snapped to <paramref name="cell"/>.
    /// </summary>
    public static AddObjectsOp BuildSingleClickPlaceOp(
        VmapDocument doc,
        BlocksGameplayPiece piece,
        BlockCoord cell,
        byte rotation = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(piece);

        Vector3 origin = ComputeCellAnchorOrigin(doc.Blocks, cell, piece);
        var entity = new VmapEntity { ClassName = piece.ClassName };
        entity.Fields["classname"] = piece.ClassName;

        IReadOnlyDictionary<string, string> defaults = piece.DefaultFields ?? EmptyFields;
        foreach (KeyValuePair<string, string> kv in defaults)
            entity.Fields[kv.Key] = kv.Value;

        entity.SetOrigin(origin);

        // Oriented pieces (spawns, flags, weapons) receive the quarter-turn yaw angle.
        if (piece.Category is BlocksGameplayCategory.Spawns or BlocksGameplayCategory.Objectives)
        {
            int angle = (rotation & 3) * 90;
            entity.Fields["angle"] = angle.ToString(CultureInfo.InvariantCulture);
        }

        return new AddObjectsOp(Array.Empty<VmapBrush>(), Array.Empty<VmapPatch>(), new[] { entity });
    }

    /// <summary>
    /// Step 1 of two-click Jump Pad placement: creates a <c>trigger_push</c> brush entity snapped neatly to
    /// <paramref name="padCell"/> with an auto-generated unique <c>target</c> name, immediately ready for
    /// Step 2 (<see cref="BuildJumpPadStep2Op"/>).
    /// </summary>
    public static AddObjectsOp BuildJumpPadStep1Op(
        VmapDocument doc,
        BlockCoord padCell,
        out string targetName,
        out Vector3 padCenter)
    {
        ArgumentNullException.ThrowIfNull(doc);

        targetName = MakeUniqueTargetName(doc, "block_jumppad");
        int bs = doc.Blocks.BlockSize;
        Vector3 min = doc.Blocks.CellToWorldMin(padCell);
        // Trigger volume spans the cell footprint with a generous half-cell/16u launch height so walking onto it always triggers.
        float padHeight = MathF.Max(16f, bs * 0.5f);
        Vector3 max = new(min.X + bs, min.Y + bs, min.Z + padHeight);
        padCenter = (min + max) * 0.5f;

        VmapBrush triggerBrush = MakeTriggerBoxBrush(min, max);
        var entity = new VmapEntity { ClassName = "trigger_push" };
        entity.Fields["classname"] = "trigger_push";
        entity.Fields["target"] = targetName;
        entity.Fields["noise"] = "misc/jumppad.wav";
        entity.SetOrigin(padCenter);

        return new AddObjectsOp(
            brushes: new[] { triggerBrush },
            patches: Array.Empty<VmapPatch>(),
            entities: new[] { entity },
            entityBrushes: new[] { new[] { 0 } });
    }

    /// <summary>
    /// Preview the live ballistic jump-pad arc from a pending pad toward <paramref name="landingPos"/> using
    /// <see cref="VmapEntityLinks.ComputeJumpPadArcPreview"/> (matching Xonotic's exact
    /// <c>trigger_push_calculatevelocity</c> physics!).
    /// </summary>
    public static JumpPadArc PreviewJumpPadArc(
        VmapDocument doc,
        PendingTwoClickPlacement pending,
        Vector3 landingPos,
        float gravity = VmapEntityLinks.DefaultGravity)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(pending);

        Vector3 startPos = pending.PadOrigin;
        if (pending.PadEntityId != 0 && doc.FindEntity(pending.PadEntityId) is { } livePad)
            startPos = VmapEntityLinks.GetEntityPosition(doc, livePad);

        return VmapEntityLinks.ComputeJumpPadArcPreview(
            doc,
            startPos,
            landingPos,
            height: 0f,
            padEntityId: pending.PadEntityId,
            gravity: gravity);
    }

    /// <summary>
    /// Step 2 of two-click Jump Pad placement: places the linked <c>target_position</c> at
    /// <paramref name="landingPos"/> (raised slightly off floor if desired) via <see cref="AddObjectsOp"/>.
    /// </summary>
    public static AddObjectsOp BuildJumpPadStep2Op(
        VmapDocument doc,
        string targetName,
        Vector3 landingPos)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(targetName))
            throw new ArgumentException("Target name must not be empty.", nameof(targetName));

        var target = new VmapEntity { ClassName = "target_position" };
        target.Fields["classname"] = "target_position";
        target.Fields["targetname"] = targetName.Trim();
        target.SetOrigin(landingPos);

        return new AddObjectsOp(Array.Empty<VmapBrush>(), Array.Empty<VmapPatch>(), new[] { target });
    }

    /// <summary>
    /// Step 1 of two-click Teleporter Pair placement: creates a <c>trigger_teleport</c> brush entity snapped
    /// to <paramref name="padCell"/> with an auto-generated unique <c>target</c> name.
    /// </summary>
    public static AddObjectsOp BuildTeleporterStep1Op(
        VmapDocument doc,
        BlockCoord padCell,
        out string targetName,
        out Vector3 padCenter)
    {
        ArgumentNullException.ThrowIfNull(doc);

        targetName = MakeUniqueTargetName(doc, "block_tele");
        int bs = doc.Blocks.BlockSize;
        Vector3 min = doc.Blocks.CellToWorldMin(padCell);
        // Full standing-height trigger volume (min 64u or 2 blocks tall) so a player walks right through it cleanly.
        float triggerHeight = MathF.Max(64f, bs * 2f);
        Vector3 max = new(min.X + bs, min.Y + bs, min.Z + triggerHeight);
        padCenter = (min + max) * 0.5f;

        VmapBrush triggerBrush = MakeTriggerBoxBrush(min, max);
        var entity = new VmapEntity { ClassName = "trigger_teleport" };
        entity.Fields["classname"] = "trigger_teleport";
        entity.Fields["target"] = targetName;
        entity.SetOrigin(padCenter);

        return new AddObjectsOp(
            brushes: new[] { triggerBrush },
            patches: Array.Empty<VmapPatch>(),
            entities: new[] { entity },
            entityBrushes: new[] { new[] { 0 } });
    }

    /// <summary>
    /// Step 2 of two-click Teleporter Pair placement: places <c>misc_teleporter_dest</c> snapped to
    /// <paramref name="destCell"/> with matching <c>targetname</c> and quarter-turn exit facing <paramref name="rotation"/>.
    /// </summary>
    public static AddObjectsOp BuildTeleporterStep2Op(
        VmapDocument doc,
        string targetName,
        BlockCoord destCell,
        byte rotation = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(targetName))
            throw new ArgumentException("Target name must not be empty.", nameof(targetName));

        float bs = doc.Blocks.BlockSize;
        // +24u above cell floor matches Xonotic player feet offset (-24u) so exiting never clips into the floor.
        var origin = new Vector3(
            (destCell.X + 0.5f) * bs,
            (destCell.Y + 0.5f) * bs,
            destCell.Z * bs + 24f);

        int angle = (rotation & 3) * 90;
        var dest = new VmapEntity { ClassName = "misc_teleporter_dest" };
        dest.Fields["classname"] = "misc_teleporter_dest";
        dest.Fields["targetname"] = targetName.Trim();
        dest.Fields["angle"] = angle.ToString(CultureInfo.InvariantCulture);
        dest.SetOrigin(origin);

        return new AddObjectsOp(Array.Empty<VmapBrush>(), Array.Empty<VmapPatch>(), new[] { dest });
    }

    /// <summary>Generate a unique <c>target</c>/<c>targetname</c> string not already used by any entity in <paramref name="doc"/>.</summary>
    public static string MakeUniqueTargetName(VmapDocument doc, string prefix)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string baseName = string.IsNullOrWhiteSpace(prefix) ? "block_link" : prefix.Trim();

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity e = doc.Entities[i];
            if (e.Fields.TryGetValue("targetname", out string? tn) && !string.IsNullOrWhiteSpace(tn))
                used.Add(tn.Trim());
            if (e.Fields.TryGetValue("target", out string? t) && !string.IsNullOrWhiteSpace(t))
                used.Add(t.Trim());
        }

        for (int n = 1; n < 100_000; n++)
        {
            string candidate = $"{baseName}_{n.ToString(CultureInfo.InvariantCulture)}";
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"{baseName}_{Guid.NewGuid():N}";
    }

    private static VmapBrush MakeTriggerBoxBrush(Vector3 mins, Vector3 maxs)
    {
        var brush = new VmapBrush
        {
            Id = 0,
            ContentFlags = Q3ContentsTrigger,
            IsToolBrush = true,
        };
        void AddFace(Vector3 n, float d) => brush.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = TriggerMaterial,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsTrigger,
        });

        AddFace(new Vector3( 1,  0,  0),  maxs.X);
        AddFace(new Vector3(-1,  0,  0), -mins.X);
        AddFace(new Vector3( 0,  1,  0),  maxs.Y);
        AddFace(new Vector3( 0, -1,  0), -mins.Y);
        AddFace(new Vector3( 0,  0,  1),  maxs.Z);
        AddFace(new Vector3( 0,  0, -1), -mins.Z);
        return brush;
    }

    private static Dictionary<string, BlocksGameplayPiece> BuildLookup()
    {
        var map = new Dictionary<string, BlocksGameplayPiece>(Entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Entries.Length; i++)
            map[Entries[i].Id] = Entries[i];
        return map;
    }
}
