using System.Numerics;
using System.Security.Cryptography;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Where a decoration stands, which way it faces and how large it is.</summary>
/// <param name="Turn">Degrees around the surface normal on a wall, around the vertical on a floor or ceiling.</param>
public readonly record struct DecorPose(Vector3 Position, Vector3 Normal, float Turn, float Scale);

/// <summary>
/// Undoable edits of single decorations. Pieces from the generator and pieces added by hand are edited in the same way:
/// callers name a piece and never need to know where it came from.
/// </summary>
public static class DecorHandEdits
{
    /// <summary>The decorations that can be added by hand, by the group they are offered in.</summary>
    public static IReadOnlyList<(string Group, IReadOnlyList<string> KitIds)> Palette { get; } =
    [
        ("Plants", ["hanging_vines", "ivy_patch", "fern_cluster", "grass_tuft", "moss_clump", "forest_litter", "autumn_drift"]),
        ("Lamps", ["torch_sconce", "wall_lamp_tech", "steampunk_lantern", "neon_strip", "glow_rune", "bio_pod_lamp", "ceiling_pendant", "brazier"]),
        ("Objects", ["crate_box", "crate_stack", "barrel_cyl", "wall_banner", "console_panel", "vent_grate", "pipe_valve", "steam_gauge", "rune_tablet"]),
        ("Remains", ["rubble_fan", "workshop_spill", "spider_web", "alien_tendrils", "spore_cluster", "spore_litter"]),
    ];

    public static bool IsMovable(DecorSolvedPiece? piece) => piece != null &&
        (DecorPlacedPiece.IsPlacedId(piece.PieceId) || DecorSolver.IsFreeStanding(piece.LayerKind));

    /// <summary>Where a piece stands now. Null when it is not on the map.</summary>
    public static DecorPose? PoseOf(DecorSolution? shown, DecorRecipeState recipe, string pieceId)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (FindPlaced(recipe, pieceId) is { } placed) return new(placed.Position, placed.Normal, placed.YawDeg, placed.Scale);
        var made = DecorSolver.GeneratedPiece(shown, pieceId);
        if (made == null) return null;
        var edit = DecorSolver.FindEdit(shown, recipe, pieceId);
        return edit == null ? new(made.AnchorPos, made.AnchorNormal, 0, 1)
            : new((edit.MovedTo ?? made.AnchorPos) + edit.NudgeOffset, edit.MovedTo == null ? made.AnchorNormal : edit.MovedNormal,
                edit.YawOffsetDeg, edit.Scale);
    }

    /// <summary>The piece as it would look in <paramref name="pose"/>. Nothing is stored.</summary>
    public static DecorSolvedPiece? Preview(DecorSolution? shown, DecorRecipeState recipe, string pieceId, DecorPose pose)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (FindPlaced(recipe, pieceId) is { } placed)
        {
            var moved = placed.Clone();
            // Not under its own name, or the picture would stand in for the stored piece.
            moved.Id += ":preview";
            Put(moved, pose);
            return DecorSolver.PreviewPlaced(shown, moved);
        }
        if (DecorSolver.GeneratedPiece(shown, pieceId) is not { } made) return null;
        var edit = DecorSolver.FindEdit(shown, recipe, pieceId)?.Clone() ?? new DecorPieceOverride { PieceId = pieceId };
        Put(edit, made, pose);
        return DecorSolver.PreviewEdit(shown, pieceId, edit);
    }

    /// <summary>A new piece of <paramref name="kitId"/>. Every call gives it another shape.</summary>
    public static DecorPlacedPiece NewPlaced(string kitId, Vector3 position, Vector3 normal, float turn = 0, float scale = 1)
        => new()
        {
            // Two people can add pieces at the same moment, so the name cannot be a count.
            Id = DecorPlacedPiece.IdPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant(),
            KitId = kitId,
            Position = position,
            Normal = normal,
            YawDeg = turn,
            Scale = scale,
            Seed = RandomNumberGenerator.GetInt32(1, int.MaxValue),
        };

    /// <summary>The same piece once more, at <paramref name="pose"/>. Null for mouldings and modules.</summary>
    public static DecorPlacedPiece? CopyOf(DecorSolution? shown, DecorRecipeState recipe, string pieceId, DecorPose pose)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var placed = FindPlaced(recipe, pieceId);
        string? kit = placed?.KitId;
        if (kit == null && DecorWorkspaceModel.FindPieceById(shown, pieceId) is { } piece && IsMovable(piece)) kit = piece.ProfileOrModuleId;
        if (kit == null || !DecorKitGeometry.IsKnownProp(kit)) return null;
        var copy = NewPlaced(kit, pose.Position, pose.Normal, pose.Turn, pose.Scale);
        copy.Seed = placed?.Seed ?? DecorSolver.ShapeSeedOf(shown, pieceId) ?? copy.Seed;
        copy.LightIntensity = placed != null ? placed.LightIntensity : DecorSolver.FindEdit(shown, recipe, pieceId)?.LightIntensityOverride;
        return copy;
    }

    public static SetDecorStateOp Add(VmapDocument doc, IReadOnlyList<DecorPlacedPiece> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        return Change(doc, $"Add {Count(pieces.Count)}", next =>
        {
            foreach (var piece in pieces) next.PlacedPieces.Add(piece.Clone());
        });
    }

    public static SetDecorStateOp Move(VmapDocument doc, DecorSolution? shown, IReadOnlyDictionary<string, DecorPose> poses, string verb = "Move")
    {
        ArgumentNullException.ThrowIfNull(poses);
        return Change(doc, $"{verb} {Count(poses.Count)}", next =>
        {
            foreach (var (id, pose) in poses)
            {
                if (FindPlaced(next, id) is { } placed) Put(placed, pose);
                else if (DecorSolver.GeneratedPiece(shown, id) is { } made && IsMovable(made)) Put(EditOf(shown, next, id), made, pose);
            }
        });
    }

    /// <summary>Takes pieces off the map. Generated ones stay off after another seed, dial or style, and can be brought back.</summary>
    public static SetDecorStateOp Remove(VmapDocument doc, DecorSolution? shown, IReadOnlyCollection<string> pieceIds)
    {
        ArgumentNullException.ThrowIfNull(pieceIds);
        return Change(doc, $"Remove {Count(pieceIds.Count)}", next =>
        {
            foreach (string id in pieceIds)
            {
                if (DecorPlacedPiece.IsPlacedId(id)) { next.PlacedPieces.RemoveAll(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)); continue; }
                var edit = EditOf(shown, next, id);
                edit.Removed = true;
                edit.Pinned = false;
            }
        });
    }

    /// <summary>Gives generated pieces back the place, size, shape and brightness they were generated with.</summary>
    public static SetDecorStateOp Reset(VmapDocument doc, DecorSolution? shown, IReadOnlyCollection<string> pieceIds)
    {
        ArgumentNullException.ThrowIfNull(pieceIds);
        return Change(doc, $"Reset {Count(pieceIds.Count)}", next =>
        {
            foreach (string id in pieceIds)
            {
                if (FindPlaced(next, id) is { } placed)
                {
                    (placed.YawDeg, placed.Scale, placed.LightIntensity) = (0, 1, null);
                    continue;
                }
                if (DecorSolver.FindEdit(shown, next, id) is { } edit) next.PieceOverrides.Remove(edit);
            }
        });
    }

    /// <summary>Brings back every removed piece, of one room or of the whole map.</summary>
    public static SetDecorStateOp RestoreRemoved(VmapDocument doc, DecorSolution? shown, int? roomId = null)
        => Change(doc, "Bring back removed decorations", next =>
        {
            foreach (var edit in next.PieceOverrides)
            {
                if (!edit.Removed || edit.BecameBrushes || !InRoom(edit, roomId)) continue;
                // Unless another shape was grown in its place.
                if (PoseOf(shown, next, edit.PieceId) is { } pose &&
                    next.PlacedPieces.Exists(p => Vector3.DistanceSquared(p.Position, pose.Position) < 1)) continue;
                edit.Removed = false;
            }
        });

    public static int CountRemoved(DecorRecipeState recipe, int? roomId = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return recipe.PieceOverrides.Count(o => o.Removed && !o.BecameBrushes && InRoom(o, roomId));
    }

    /// <summary>Drops every edit by hand on the map: moves, removals, swaps, pins and added pieces.</summary>
    public static SetDecorStateOp Clear(VmapDocument doc) => Change(doc, "Drop all edits by hand", next =>
    {
        next.PieceOverrides.Clear();
        next.PlacedPieces.Clear();
    });

    /// <summary>Grows another shape of the same kind in the same place. Generated pieces become pieces added by hand.</summary>
    public static SetDecorStateOp Reshape(VmapDocument doc, DecorSolution? shown, string pieceId, out string newId)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string id = pieceId;
        var op = Change(doc, "Grow another shape", next =>
        {
            if (FindPlaced(next, pieceId) is { } placed) { placed.Seed = RandomNumberGenerator.GetInt32(1, int.MaxValue); return; }
            if (PoseOf(shown, next, pieceId) is not { } pose || CopyOf(shown, next, pieceId, pose) is not { } copy) return;
            copy.Seed = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var edit = EditOf(shown, next, pieceId);
            edit.Removed = true;
            edit.Pinned = false;
            next.PlacedPieces.Add(copy);
            id = copy.Id;
        });
        newId = id;
        return op;
    }

    /// <summary>Brightness of lamps. Null gives them back what the style says.</summary>
    public static SetDecorStateOp SetBrightness(VmapDocument doc, DecorSolution? shown, IReadOnlyCollection<string> pieceIds, float? brightness)
    {
        ArgumentNullException.ThrowIfNull(pieceIds);
        float? value = brightness is { } b && float.IsFinite(b) ? Math.Clamp(b, 0, 6) : null;
        return Change(doc, "Set lamp brightness", next =>
        {
            foreach (string id in pieceIds)
            {
                if (FindPlaced(next, id) is { } placed) placed.LightIntensity = value;
                else EditOf(shown, next, id).LightIntensityOverride = value;
            }
        });
    }

    /// <summary>
    /// Makes pieces another kind in the same place. An empty <paramref name="kitId"/> gives generated pieces their own kind back.
    /// Pieces that <paramref name="kitId"/> cannot stand in for stay as they are.
    /// </summary>
    public static SetDecorStateOp Swap(VmapDocument doc, DecorSolution? shown, IReadOnlyCollection<string> pieceIds, string? kitId)
    {
        ArgumentNullException.ThrowIfNull(pieceIds);
        string kit = (kitId ?? "").Trim().ToLowerInvariant();
        return Change(doc, "Swap decorations", next =>
        {
            foreach (string id in pieceIds)
            {
                if (FindPlaced(next, id) is { } placed) { if (DecorKitGeometry.IsKnownProp(kit)) placed.KitId = kit; continue; }
                if (DecorWorkspaceModel.FindPieceById(shown, id) is not { } piece) continue;
                if (kit.Length > 0 && !DecorKitGeometry.IsKnownKitId(piece.LayerKind, kit)) continue;
                EditOf(shown, next, id).SwapModuleOrPropId = kit;
            }
        });
    }

    /// <summary>Keeps generated pieces through another seed or style. Pieces added by hand always stay.</summary>
    public static SetDecorStateOp Pin(VmapDocument doc, DecorSolution? shown, IReadOnlyCollection<string> pieceIds, bool pinned)
    {
        ArgumentNullException.ThrowIfNull(pieceIds);
        return Change(doc, pinned ? $"Pin {Count(pieceIds.Count)}" : $"Unpin {Count(pieceIds.Count)}", next =>
        {
            foreach (string id in pieceIds)
                if (!DecorPlacedPiece.IsPlacedId(id)) EditOf(shown, next, id).Pinned = pinned;
        });
    }

    /// <summary>True when somebody changed or added this piece.</summary>
    public static bool IsEdited(DecorSolution? shown, DecorRecipeState recipe, string pieceId)
        => DecorPlacedPiece.IsPlacedId(pieceId) || DecorSolver.FindEdit(shown, recipe, pieceId) is { IsDefault: false };

    /// <summary>The pieces an eraser of <paramref name="radius"/> touches. Mouldings and modules are left alone.</summary>
    public static IReadOnlyList<string> Within(DecorSolution? shown, Vector3 center, float radius, string? onlyKit = null)
    {
        if (shown == null) return [];
        var found = new List<string>();
        foreach (var piece in shown.Pieces)
        {
            if (!IsMovable(piece) || onlyKit != null && piece.ProfileOrModuleId != onlyKit) continue;
            var near = Vector3.Clamp(center, piece.BoundsMin, piece.BoundsMax);
            if (Vector3.DistanceSquared(near, center) <= radius * radius) found.Add(piece.PieceId);
        }
        return found;
    }

    public static DecorPlacedPiece? FindPlaced(DecorRecipeState recipe, string? pieceId)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return DecorPlacedPiece.IsPlacedId(pieceId)
            ? recipe.PlacedPieces.Find(p => p.Id.Equals(pieceId, StringComparison.OrdinalIgnoreCase)) : null;
    }

    private static void Put(DecorPlacedPiece piece, DecorPose pose)
    {
        piece.Position = pose.Position;
        piece.Normal = pose.Normal;
        piece.YawDeg = Degrees(pose.Turn);
        piece.Scale = Size(pose.Scale);
    }

    private static void Put(DecorPieceOverride edit, DecorSolvedPiece made, DecorPose pose)
    {
        bool home = Vector3.DistanceSquared(pose.Position, made.AnchorPos) < 1e-4f && Vector3.DistanceSquared(pose.Normal, made.AnchorNormal) < 1e-6f;
        edit.MovedTo = home ? null : pose.Position;
        edit.MovedNormal = home ? Vector3.Zero : pose.Normal;
        edit.NudgeOffset = Vector3.Zero;
        edit.YawOffsetDeg = Degrees(pose.Turn);
        edit.Scale = Size(pose.Scale);
    }

    private static float Degrees(float turn)
    {
        if (!float.IsFinite(turn)) return 0;
        turn = MathF.IEEERemainder(turn, 360);
        return MathF.Abs(turn) < .01f ? 0 : turn;
    }

    private static float Size(float scale)
    {
        if (!float.IsFinite(scale)) return 1;
        scale = Math.Clamp(scale, DecorSolver.MinHandScale, DecorSolver.MaxHandScale);
        return MathF.Abs(scale - 1) < .005f ? 1 : scale;
    }

    // An edit made in another style keeps applying, so it takes the name of the piece it now applies to.
    private static DecorPieceOverride EditOf(DecorSolution? shown, DecorRecipeState recipe, string pieceId)
    {
        var edit = DecorSolver.FindEdit(shown, recipe, pieceId);
        if (edit == null) recipe.PieceOverrides.Add(edit = new DecorPieceOverride());
        edit.PieceId = pieceId;
        return edit;
    }

    private static bool InRoom(DecorPieceOverride edit, int? roomId)
        => roomId == null || DecorPieceAnchorId.TryParse(edit.PieceId, out var id) && id.RoomId == roomId;

    private static string Count(int pieces) => pieces == 1 ? "a decoration" : $"{pieces} decorations";

    private static SetDecorStateOp Change(VmapDocument doc, string label, Action<DecorRecipeState> change)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var next = doc.Decor.Clone();
        change(next.Recipe);
        next.Recipe.PieceOverrides.RemoveAll(static o => string.IsNullOrWhiteSpace(o.PieceId) || o.IsDefault);
        next.Recipe.PieceOverrides.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
        return new SetDecorStateOp(next, label);
    }
}
