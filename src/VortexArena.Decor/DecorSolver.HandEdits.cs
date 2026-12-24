using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using VortexArena.Formats;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Which kind of surface a decoration sits on, and so where it can be put by hand.</summary>
public enum DecorMount
{
    Floor,
    Wall,
    Ceiling,
}

/// <summary>
/// Edits by hand are laid over what the generator made: it settles every piece as if nobody had touched the free-standing
/// ones, and this step then takes pieces out, moves them and adds new ones. Editing one vine therefore never shifts another,
/// and an edit can be shown at once by repeating only this step.
/// </summary>
public static partial class DecorSolver
{
    private const string PinnedNote = " (Pinned by user.)";

    /// <summary>Smallest and largest size a piece can be given by hand, relative to its usual one.</summary>
    public const float MinHandScale = .25f, MaxHandScale = 4f;

    /// <summary>Everything needed to repeat the last step of a solve with other edits.</summary>
    internal sealed class HandEditBase
    {
        private readonly VmapDocument _doc;
        private readonly InterpretedMap _map;
        private readonly DecorFairnessSettings? _fairness;
        private readonly DecorVariantSpec _variant;
        private readonly DecorThemePack _theme;
        private readonly DecorThemeCatalog? _catalog;
        private readonly Dictionary<int, RoomSolveContext> _rooms;
        private readonly Dictionary<string, string> _matches;
        private readonly Dictionary<string, (DecorPieceOverride Edit, DecorSolvedPiece From, DecorSolvedPiece Piece)> _edited = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Kit, DecorSolvedPiece From, DecorSolvedPiece Piece, DecorSolvedLight? Light)> _swapped = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (DecorPlacedPiece Placed, DecorSolvedPiece Piece, DecorSolvedLight? Light)> _placed = new(StringComparer.OrdinalIgnoreCase);

        public HandEditBase(VmapDocument doc, InterpretedMap map, DecorFieldSampler sampler, List<RoomSolveContext> rooms, DecorVariantSpec variant,
            DecorThemePack theme, DecorThemeCatalog? catalog, DecorFairnessSettings? fairness, OverrideIndex overrides, DecorRecipeState recipe)
        {
            _doc = doc;
            _map = map;
            Sampler = sampler;
            _rooms = rooms.ToDictionary(r => r.Room.Id);
            _variant = variant;
            _theme = theme;
            _catalog = catalog;
            _fairness = fairness;
            _matches = overrides.Matches;
            Recipe = recipe.Clone();
        }

        public DecorFieldSampler Sampler { get; }

        /// <summary>The recipe the generator followed.</summary>
        public DecorRecipeState Recipe { get; }
        public List<DecorSolvedPiece> Pieces { get; private set; } = [];
        public List<DecorSolvedLight> Lights { get; private set; } = [];

        /// <summary>Pieces that the fairness check turned down. One that a person put somewhere else stands all the same.</summary>
        public List<DecorSolvedPiece> Refused { get; private set; } = [];
        public List<DecorSolvedLight> RefusedLights { get; private set; } = [];

        /// <summary>Runs the fairness check and remembers its outcome.</summary>
        /// <param name="pieces">The pieces of the room to check, or of every room.</param>
        /// <param name="lights">The lamps of every room, since those next door add to the light of this one.</param>
        /// <param name="elsewhere">The pieces of the other rooms, which mouldings of this one can continue.</param>
        public DecorFairnessReport Settle(List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, int? onlyRoom, DecorVariantSpec variant,
            IReadOnlySet<string>? elsewhere = null)
        {
            bool Here(DecorSolvedLight l) => onlyRoom is not { } room || l.RoomId == room;
            DecorSolvedPiece[] all = [.. pieces];
            DecorSolvedLight[] lit = [.. lights.Where(Here)];
            var report = DecorFairnessChecker.CheckAndRemediate(_map, pieces, lights, variant, _doc, _fairness, onlyRoom, elsewhere);
            var kept = pieces.Select(p => p.PieceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Pieces = [.. pieces];
            Lights = [.. lights.Where(Here)];
            Refused = [.. all.Where(p => !kept.Contains(p.PieceId))];
            _bySeed = null;
            RefusedLights = [.. lit.Where(l => l.SourcePieceId.Length > 0 && !kept.Contains(l.SourcePieceId))];
            return report;
        }

        /// <summary>After a solve of one room, takes over what the generator made in the others.</summary>
        public void AdoptOtherRooms(HandEditBase before, int room)
        {
            Pieces = [.. before.Pieces.Where(p => p.RoomId != room), .. Pieces];
            Lights = [.. before.Lights.Where(l => l.RoomId != room), .. Lights];
            Refused = [.. before.Refused.Where(p => p.RoomId != room), .. Refused];
            _bySeed = null;
            RefusedLights = [.. before.RefusedLights.Where(l => l.RoomId != room), .. RefusedLights];
            foreach (var (piece, edit) in before._matches) _matches.TryAdd(piece, edit);
        }

        private Dictionary<(string Kit, int Seed), DecorSolvedPiece>? _bySeed;

        /// <summary>The number that chose the shape of a generated piece.</summary>
        public int SeedOf(DecorSolvedPiece piece)
            => _rooms.TryGetValue(piece.RoomId, out var room) ? DecorDeterministicHash.DerivePieceSeed(room.Seed, piece.RoomId, piece.AnchorKey) : 0;

        // A copy of a generated piece carries its seed. While the generator still makes that piece, the copy takes its exact
        // shape, which also depends on the wall it was grown for.
        private DecorSolvedPiece? OriginalOf(DecorPlacedPiece placed)
        {
            if (_bySeed == null)
            {
                _bySeed = [];
                foreach (var piece in Pieces.Concat(Refused))
                    if (IsFreeStanding(piece.LayerKind)) _bySeed.TryAdd((piece.ProfileOrModuleId, SeedOf(piece)), piece);
            }
            return _bySeed.GetValueOrDefault((placed.KitId.Trim().ToLowerInvariant(), placed.Seed));
        }

        /// <summary>The override a generated piece answers to. After a style switch it can carry the name of its predecessor.</summary>
        public string OverrideIdOf(string pieceId) => _matches.GetValueOrDefault(pieceId, pieceId);

        public void Apply(DecorRecipeState recipe, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, int? onlyRoom)
        {
            var edits = new Dictionary<string, DecorPieceOverride>(StringComparer.OrdinalIgnoreCase);
            foreach (var edit in recipe.PieceOverrides)
                if (!string.IsNullOrWhiteSpace(edit.PieceId) && !edit.IsDefault) edits[edit.PieceId.Trim()] = edit;
            var clear = recipe.PaintedMasks.Where(m => IsNoDecorationChannel(m.Channel) && m.Strength >= .35f && m.Radius > 0).ToArray();
            if (edits.Count == 0 && recipe.PlacedPieces.Count == 0 && clear.Length == 0) return;

            DecorPieceOverride? EditOf(DecorSolvedPiece p) => edits.GetValueOrDefault(p.PieceId)
                ?? (_matches.TryGetValue(p.PieceId, out var other) ? edits.GetValueOrDefault(other) : null);
            var lamps = lights.Where(l => l.SourcePieceId.Length > 0).ToLookup(l => l.SourcePieceId, StringComparer.OrdinalIgnoreCase);
            var refusedLamps = RefusedLights.ToLookup(l => l.SourcePieceId, StringComparer.OrdinalIgnoreCase);
            var stale = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fresh = new List<DecorSolvedLight>();
            var relit = new SortedSet<int>();
            var result = new List<DecorSolvedPiece>(pieces.Count + recipe.PlacedPieces.Count);

            void Lamps(DecorSolvedPiece from, DecorSolvedPiece? to, DecorPieceOverride edit, IEnumerable<DecorSolvedLight> own)
            {
                foreach (var light in own)
                {
                    relit.Add(light.RoomId);
                    stale.Add(from.PieceId);
                }
                if (to == null) return;
                var (basis, lamp) = Swapped(from, edit);
                foreach (var light in ReferenceEquals(basis, from) ? own : lamp == null ? [] : [lamp])
                {
                    relit.Add(light.RoomId);
                    if (Relight(light, basis, edit) is { } moved) fresh.Add(moved);
                }
            }

            foreach (var piece in pieces)
            {
                var own = EditOf(piece);
                if (own is not ({ Pinned: true } or { IsPlacedByHand: true }) && Array.Exists(clear, m => Touches(m, piece)))
                {
                    Lamps(piece, null, own ?? new DecorPieceOverride(), lamps[piece.PieceId]);
                    continue;
                }
                if (own is not { } edit) { result.Add(piece); continue; }
                if (edit.Removed) { Lamps(piece, null, edit, lamps[piece.PieceId]); continue; }
                var now = Edited(piece, edit);
                result.Add(now);
                if (edit.IsPlacedByHand || edit.LightIntensityOverride != null || now.IsUserSwapped) Lamps(piece, now, edit, lamps[piece.PieceId]);
            }
            foreach (var piece in Refused)
            {
                if (EditOf(piece) is not { Removed: false, IsPlacedByHand: true } edit) continue;
                if (onlyRoom is { } only && piece.RoomId != only) continue;
                var now = Edited(piece, edit);
                result.Add(now);
                Lamps(piece, now, edit, refusedLamps[piece.PieceId]);
            }
            foreach (var placed in recipe.PlacedPieces)
            {
                var (piece, light) = Build(placed);
                if (piece == null) continue;
                if (onlyRoom is { } only && piece.RoomId != only) continue;
                result.Add(piece);
                if (light == null) continue;
                fresh.Add(light);
                relit.Add(light.RoomId);
            }

            pieces.Clear();
            pieces.AddRange(result);
            if (relit.Count == 0) return;
            lights.RemoveAll(l => stale.Contains(l.SourcePieceId));
            lights.AddRange(fresh);
            // A room that lost its lamps still has to be bright enough to play in.
            foreach (int room in relit)
                DecorFairnessChecker.CheckAndRemediate(_map, [], lights, _variant, _doc, _fairness, room);
        }

        // The generator goes by the point a piece hangs from. A vine that reaches into a place kept clear from above has to go too.
        private bool Touches(DecorPaintedMaskChannel mask, DecorSolvedPiece piece)
        {
            if (!IsFreeStanding(piece.LayerKind)) return false;
            var near = Vector3.Clamp(mask.Center, piece.BoundsMin, piece.BoundsMax);
            float reach = mask.Radius;
            // The generator cuts a long curtain back to the edge of the brush, and a few leaves still hang over it.
            if (Vector3.Distance(piece.BoundsMin, piece.BoundsMax) > 2 * reach && Recipe.PaintedMasks.Exists(m => m.ContentEquals(mask))) reach *= .5f;
            if (Vector3.DistanceSquared(near, mask.Center) > reach * reach) return false;
            if (piece.LayerKind == DecorKitRuleKind.FoliageCluster && !piece.Mesh.Vertices.Exists(v => Vector3.DistanceSquared(v, mask.Center) < reach * reach)) return false;
            // The next room starts behind a wall, or in an open doorway.
            if (_rooms.TryGetValue(piece.RoomId, out var room) && MaskTargetsRoom(mask, room.Room.Key)) return true;
            var way = piece.AnchorPos + piece.AnchorNormal * 4 - mask.Center;
            float far = way.Length();
            return far < 8 || !Sampler.TraceRay(mask.Center + way / far * 4, way / far, far - 4, out _, out _, out _);
        }

        private DecorSolvedPiece Edited(DecorSolvedPiece piece, DecorPieceOverride edit)
        {
            var basis = Swapped(piece, edit).Piece;
            if (!edit.IsPlacedByHand && edit.LightIntensityOverride == null && edit.Pinned == basis.IsPinned) return basis;
            if (_edited.TryGetValue(piece.PieceId, out var known) && ReferenceEquals(known.From, piece) && known.Edit.ContentEquals(edit))
                return known.Piece;
            var now = Transformed(basis, edit);
            _edited[piece.PieceId] = (edit.Clone(), piece, now);
            return now;
        }

        /// <summary>
        /// What stands in for a free-standing piece that was swapped: the other kind of thing, on the same spot and under the
        /// same name. The piece itself when it was not swapped.
        /// </summary>
        public (DecorSolvedPiece Piece, DecorSolvedLight? Light) Swapped(DecorSolvedPiece piece, DecorPieceOverride edit)
        {
            string kit = edit.SwapModuleOrPropId.Trim().ToLowerInvariant();
            if (kit.Length == 0 || !IsFreeStanding(piece.LayerKind) || !DecorKitGeometry.IsKnownProp(kit) ||
                kit.Equals(piece.ProfileOrModuleId, StringComparison.OrdinalIgnoreCase)) return (piece, null);
            if (_swapped.TryGetValue(piece.PieceId, out var known) && ReferenceEquals(known.From, piece) && known.Kit == kit) return (known.Piece, known.Light);
            if (!_rooms.TryGetValue(piece.RoomId, out var room)) return (piece, null);
            var there = new DecorPlacedPiece
            {
                Id = piece.PieceId,
                KitId = kit,
                Position = piece.AnchorPos,
                Normal = piece.AnchorNormal,
                Seed = DecorDeterministicHash.DerivePieceSeed(room.Seed, room.Room.Id, piece.AnchorKey),
            };
            var made = new List<DecorSolvedPiece>(1);
            var lit = new List<DecorSolvedLight>(1);
            BuildPlaced(room, RuleFor(room.Theme, kit), there, Sampler, made, lit, piece.AnchorKey, instead: piece);
            if (made.Count == 0) return (piece, null);
            _swapped[piece.PieceId] = (kit, piece, made[0], lit.FirstOrDefault());
            return (made[0], lit.FirstOrDefault());
        }

        /// <summary>The piece, and the light it gives if any, that belong to a hand placement. Null outside of every room.</summary>
        public (DecorSolvedPiece? Piece, DecorSolvedLight? Light) Build(DecorPlacedPiece placed)
        {
            if (_placed.TryGetValue(placed.Id, out var known) && known.Placed.ContentEquals(placed)) return (known.Piece, known.Light);
            if (RoomOf(placed) is not { } room || !DecorKitGeometry.IsKnownProp(placed.KitId) || !Finite(placed.Position)) return default;
            var made = new List<DecorSolvedPiece>(1);
            var lit = new List<DecorSolvedLight>(1);
            DecorMeshData? shape = null;
            if (OriginalOf(placed) is { } original)
                shape = Transformed(original, new DecorPieceOverride
                    { MovedTo = placed.Position, MovedNormal = placed.Normal, YawOffsetDeg = placed.YawDeg, Scale = placed.Scale }).Mesh;
            BuildPlaced(room, RuleFor(room.Theme, placed.KitId), placed, Sampler, made, lit, shape: shape);
            if (made.Count == 0) return default;
            var light = lit.FirstOrDefault();
            if (placed.LightIntensity is { } brightness)
            {
                var edit = new DecorPieceOverride { LightIntensityOverride = brightness };
                made[0].LightIntensity = Math.Max(0, brightness);
                if (light != null) light = Relight(light, made[0], edit);
            }
            _placed[placed.Id] = (placed.Clone(), made[0], light);
            return (made[0], light);
        }

        private RoomSolveContext? RoomOf(DecorPlacedPiece placed)
        {
            var at = placed.Position + DecorKitGeometry.SafeNormalize(placed.Normal, Vector3.UnitZ) * 12;
            if (_map.FindRoomAt(at) is { } room && _rooms.TryGetValue(room.Id, out var here)) return here;
            return DecorWorkspaceModel.FindRoomAtPoint(_map, at) is { } near ? _rooms.GetValueOrDefault(near.Id) : null;
        }

        // The style in force decides colour and light. A piece from another style keeps the settings it has there.
        private DecorKitRule RuleFor(DecorThemePack theme, string kit)
        {
            DecorKitRule? In(DecorThemePack pack) => pack.KitRules.FirstOrDefault(r =>
                r.Kind is DecorKitRuleKind.Prop or DecorKitRuleKind.LightFixture or DecorKitRuleKind.FoliageCluster &&
                r.ProfileOrModuleId.Equals(kit, StringComparison.OrdinalIgnoreCase));
            var rule = In(theme) ?? In(_theme) ?? _catalog?.Packs.Select(In).FirstOrDefault(r => r != null);
            bool soft = DecorKitGeometry.IsSoftProp(kit);
            bool lamp = DecorWorkspaceModel.LightFixtureKitIds.Contains(kit, StringComparer.OrdinalIgnoreCase);
            return rule ?? new DecorKitRule
            {
                RuleId = "hand",
                Kind = lamp ? DecorKitRuleKind.LightFixture : soft ? DecorKitRuleKind.FoliageCluster : DecorKitRuleKind.Prop,
                TargetClass = DecorTargetClass.FloorMargin,
                ProfileOrModuleId = kit,
                MaterialRole = lamp ? SurfaceRole.MetalAccent : SurfaceRole.Detail,
                SoftPiece = soft,
                EmitsLight = lamp,
                LightColor = new(1, .86f, .66f),
                LightIntensity = 1.2f,
                LightRadius = 300,
            };
        }

        /// <summary>Repeats the last step of the solve for <paramref name="recipe"/>.</summary>
        public DecorSolution Resolve(DecorSolution shown, DecorRecipeState recipe)
        {
            List<DecorSolvedPiece> pieces = [.. Pieces];
            List<DecorSolvedLight> lights = [.. Lights];
            Apply(recipe, pieces, lights, null);
            pieces.Sort(static (a, b) => a.RoomId != b.RoomId ? a.RoomId.CompareTo(b.RoomId) : StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
            lights.Sort(static (a, b) => a.RoomId != b.RoomId ? a.RoomId.CompareTo(b.RoomId) : StringComparer.Ordinal.Compare(a.LightId, b.LightId));
            using var hasher = new BufferedHash();
            DecorDeterministicHash.WriteString(hasher, "hand edits over " + shown.SolutionFingerprint);
            DecorDeterministicHash.WriteString(hasher, DecorCacheHelper.ComputeRecipeFingerprint(recipe));
            return new DecorSolution
            {
                ThemeId = shown.ThemeId,
                VariantId = shown.VariantId,
                Seed = shown.Seed,
                InterpretedMapFingerprint = shown.InterpretedMapFingerprint,
                ThemeContentHash = shown.ThemeContentHash,
                Surfaces = shown.Surfaces,
                Pieces = pieces,
                Lights = lights,
                OrphanedOverrides = shown.OrphanedOverrides,
                Fairness = shown.Fairness,
                EffectiveVariant = shown.EffectiveVariant,
                FloorPlan = shown.FloorPlan,
                SolutionFingerprint = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(),
                HandBase = this,
                Samples = shown.Samples,
                Draft = shown.Draft,
            };
        }
    }

    private static void ApplyHandEdits(HandEditBase made, DecorRecipeState recipe, List<DecorSolvedPiece> pieces,
        List<DecorSolvedLight> lights, int? onlyRoom) => made.Apply(recipe, pieces, lights, onlyRoom);

    // =============================================================================================
    //  Entry points of the editor
    // =============================================================================================

    /// <summary>
    /// Shows <paramref name="recipe"/> on top of <paramref name="shown"/> without a new solve. That works when the two differ
    /// only in what was moved, resized, relit, removed or added by hand. Shadows and bounced light stay as they were until the
    /// next full solve. False when only a full solve can show the change.
    /// </summary>
    public static bool TryApplyHandEdits(DecorSolution? shown, DecorRecipeState recipe, [NotNullWhen(true)] out DecorSolution? result)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        result = null;
        if (shown?.HandBase is not { } made || !DiffersOnlyByHand(made.Recipe, recipe)) return false;
        result = made.Resolve(shown, recipe);
        return true;
    }

    /// <summary>True when one solution came from the other through hand edits alone, so surfaces and most pieces are the same objects.</summary>
    public static bool IsEditOf(DecorSolution? a, DecorSolution? b)
        => a?.HandBase != null && ReferenceEquals(a.HandBase, b?.HandBase) && ReferenceEquals(a.Surfaces, b!.Surfaces);

    /// <summary>True when going from one recipe to the other changes nothing but edits by hand.</summary>
    internal static bool DiffersOnlyByHand(DecorRecipeState a, DecorRecipeState b)
    {
        static DecorRecipeState Bare(DecorRecipeState r)
        {
            var bare = r.Clone();
            bare.PieceOverrides.Clear();
            bare.PlacedPieces.Clear();
            // Takes free-standing pieces out at once. Mouldings follow with the next solve, which comes after every edit by hand.
            bare.PaintedMasks.RemoveAll(m => IsNoDecorationChannel(m.Channel));
            return bare;
        }
        if (!Bare(a).ContentEquals(Bare(b))) return false;
        // Mouldings and modules meet their neighbours, so swapping one or bringing one back refits those too. One that became
        // brushes still has its place among them, and comes back at once.
        static Dictionary<string, (string Swap, bool Gone)> Structure(DecorRecipeState r)
        {
            var found = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in r.PieceOverrides)
            {
                if (DecorPieceAnchorId.TryParse(o.PieceId, out var id) && DecorKitGeometry.IsKnownProp(id.ProfileOrModuleId)) continue;
                bool gone = o.Removed && !o.BecameBrushes;
                if (o.SwapModuleOrPropId.Length > 0 || gone) found[o.PieceId] = (o.SwapModuleOrPropId, gone);
            }
            return found;
        }
        var before = Structure(a);
        var after = Structure(b);
        foreach (var (id, was) in before)
        {
            var (swap, gone) = after.GetValueOrDefault(id, (string.Empty, false));
            if (swap != was.Swap || was.Gone && !gone) return false;
        }
        return after.All(n => before.GetValueOrDefault(n.Key, (string.Empty, false)).Item1 == n.Value.Swap);
    }

    /// <summary>
    /// The piece as it would stand after <paramref name="edit"/>, for showing it under the pointer before anything is stored.
    /// </summary>
    public static DecorSolvedPiece? PreviewEdit(DecorSolution? shown, string pieceId, DecorPieceOverride edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (GeneratedPiece(shown, pieceId) is not { } piece) return null;
        return Transformed(shown!.HandBase!.Swapped(piece, edit).Piece, edit);
    }

    /// <summary>The piece that <paramref name="placed"/> would add. Null when it lies outside of every room.</summary>
    public static DecorSolvedPiece? PreviewPlaced(DecorSolution? shown, DecorPlacedPiece placed)
    {
        ArgumentNullException.ThrowIfNull(placed);
        return shown?.HandBase?.Build(placed).Piece;
    }

    /// <summary>The piece as the generator made it, before anybody touched it.</summary>
    public static DecorSolvedPiece? GeneratedPiece(DecorSolution? shown, string? pieceId)
    {
        if (shown?.HandBase is not { } made || string.IsNullOrWhiteSpace(pieceId)) return null;
        return made.Pieces.Find(p => p.PieceId.Equals(pieceId, StringComparison.OrdinalIgnoreCase))
            ?? made.Refused.Find(p => p.PieceId.Equals(pieceId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The number that chose the shape of a generated piece. Null when the generator did not make it.</summary>
    public static int? ShapeSeedOf(DecorSolution? shown, string? pieceId)
        => GeneratedPiece(shown, pieceId) is { } made ? shown!.HandBase!.SeedOf(made) : null;

    /// <summary>
    /// The edit a piece answers to. After a style switch that can be stored under the name its predecessor had in the old style.
    /// </summary>
    public static DecorPieceOverride? FindEdit(DecorSolution? shown, DecorRecipeState recipe, string pieceId)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        DecorPieceOverride? Of(string id) => recipe.PieceOverrides.Find(o => o.PieceId.Trim().Equals(id, StringComparison.OrdinalIgnoreCase));
        return Of(pieceId) ?? (shown?.HandBase?.OverrideIdOf(pieceId) is { } other && other != pieceId ? Of(other) : null);
    }

    /// <summary>Free-standing pieces can be moved. Mouldings and modules are cut to fit the wall they are on.</summary>
    public static bool IsFreeStanding(DecorKitRuleKind kind)
        => kind is DecorKitRuleKind.Prop or DecorKitRuleKind.LightFixture or DecorKitRuleKind.FoliageCluster;

    /// <summary>What a kit prop is made to sit on.</summary>
    public static DecorMount MountOf(string kitId) => kitId?.Trim().ToLowerInvariant() switch
    {
        "ceiling_pendant" => DecorMount.Ceiling,
        "hanging_vines" or "alien_tendrils" or "spider_web" => DecorMount.Wall,
        var id => IsWallMountedProp(id) ? DecorMount.Wall : DecorMount.Floor,
    };

    /// <summary>The kind of surface that faces <paramref name="normal"/>.</summary>
    public static DecorMount MountOf(Vector3 normal)
        => normal.Z > .6f ? DecorMount.Floor : normal.Z < -.6f ? DecorMount.Ceiling : DecorMount.Wall;

    // =============================================================================================
    //  Geometry
    // =============================================================================================

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // Rows are right, outward and up on a wall. On floors and ceilings pieces stand upright.
    private static Matrix4x4 MountFrame(Vector3 normal)
    {
        if (MountOf(normal) != DecorMount.Wall) return Matrix4x4.Identity;
        var right = Vector3.Normalize(Vector3.Cross(normal, Vector3.UnitZ));
        var up = Vector3.Cross(right, normal);
        return new(right.X, right.Y, right.Z, 0, normal.X, normal.Y, normal.Z, 0, up.X, up.Y, up.Z, 0, 0, 0, 0, 1);
    }

    private static Matrix4x4 Turn(Vector3 normal, float degrees)
        => Matrix4x4.CreateFromAxisAngle(MountOf(normal) == DecorMount.Wall ? normal : Vector3.UnitZ, degrees * (MathF.PI / 180));

    private static (Matrix4x4 Move, Matrix4x4 Rotation, Vector3 Position, Vector3 Normal) HandTransform(DecorSolvedPiece piece, DecorPieceOverride edit)
    {
        var from = DecorKitGeometry.SafeNormalize(piece.AnchorNormal, Vector3.UnitZ);
        var normal = edit.MovedTo != null ? DecorKitGeometry.SafeNormalize(edit.MovedNormal, from) : from;
        var at = edit.MovedTo is { } moved && Finite(moved) ? moved : piece.AnchorPos;
        if (Finite(edit.NudgeOffset)) at += edit.NudgeOffset;
        float turn = float.IsFinite(edit.YawOffsetDeg) ? edit.YawOffsetDeg : 0;
        float size = float.IsFinite(edit.Scale) ? Math.Clamp(edit.Scale, MinHandScale, MaxHandScale) : 1;
        var rotation = Turn(normal, turn);
        if (Vector3.DistanceSquared(from, normal) > 1e-8f)
            rotation = Matrix4x4.Transpose(MountFrame(from)) * MountFrame(normal) * rotation;
        return (Matrix4x4.CreateTranslation(-piece.AnchorPos) * Matrix4x4.CreateScale(size) * rotation * Matrix4x4.CreateTranslation(at),
            rotation, at, normal);
    }

    private static DecorSolvedPiece Transformed(DecorSolvedPiece piece, DecorPieceOverride edit)
    {
        string reason = piece.PlainReason.Replace(PinnedNote, string.Empty, StringComparison.Ordinal) + (edit.Pinned ? PinnedNote : string.Empty);
        var mesh = piece.Mesh;
        if (edit.IsPlacedByHand)
        {
            mesh = DecorMeshData.MergeAll([piece.Mesh], piece.Mesh.MaterialName, piece.Mesh.ColorGrade, piece.Mesh.IsSoft, piece.Mesh.IsGlass);
            mesh.Transform(HandTransform(piece, edit).Move);
        }
        var now = piece.Copy(mesh, edit.Pinned, reason);
        if (edit.IsPlacedByHand)
        {
            var (move, _, at, normal) = HandTransform(piece, edit);
            now.AnchorPos = at;
            now.AnchorNormal = normal;
            now.BoundsMin = mesh.BoundsMin;
            now.BoundsMax = mesh.BoundsMax;
            // The lining of a doorway only fits the doorway.
            now.PortalReveal = Vector3.Zero;
            if (piece.EmitsLight) now.LightPos = Vector3.Transform(piece.LightPos, move);
        }
        if (edit.LightIntensityOverride is { } brightness && piece.EmitsLight) now.LightIntensity = Math.Max(0, brightness);
        return now;
    }

    private static DecorSolvedLight? Relight(DecorSolvedLight light, DecorSolvedPiece from, DecorPieceOverride edit)
    {
        float intensity = edit.LightIntensityOverride is { } brightness ? Math.Max(0, brightness) : light.Intensity;
        if (intensity <= .001f) return null;
        var (move, rotation, _, _) = HandTransform(from, edit);
        return new()
        {
            LightId = light.LightId,
            SourcePieceId = light.SourcePieceId,
            RoomId = light.RoomId,
            SourceKind = light.SourceKind,
            Position = edit.IsPlacedByHand ? Vector3.Transform(light.Position, move) : light.Position,
            Direction = edit.IsPlacedByHand ? Vector3.TransformNormal(light.Direction, rotation) : light.Direction,
            Color = light.Color,
            Intensity = intensity,
            Radius = light.Radius,
            IsStainedGlass = light.IsStainedGlass,
            PlainReason = light.PlainReason,
        };
    }

    private static void BuildPlaced(RoomSolveContext ctx, DecorKitRule rule, DecorPlacedPiece placed, DecorFieldSampler sampler,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, string? swappedAt = null, DecorMeshData? shape = null, DecorSolvedPiece? instead = null)
    {
        if (IsLayerHidden(ctx.HiddenLayers, rule.Kind)) return;
        string kit = placed.KitId.Trim().ToLowerInvariant();
        var normal = DecorKitGeometry.SafeNormalize(placed.Normal, Vector3.UnitZ);
        var mesh = shape ?? GrowPlaced(ctx, rule, placed, kit, normal, sampler, instead);
        FinalizeAndAddPiece(ctx, rule, placed.Id, swappedAt ?? placed.Id, kit, isPinned: false, isSwapped: swappedAt != null, mesh, placed.Position, normal, pieces, lights,
            isWorn: shape != null);
    }

    private static DecorMeshData GrowPlaced(RoomSolveContext ctx, DecorKitRule rule, DecorPlacedPiece placed, string kit, Vector3 normal, DecorFieldSampler sampler,
        DecorSolvedPiece? instead)
    {
        bool wall = MountOf(normal) == DecorMount.Wall;
        float size = float.IsFinite(placed.Scale) ? Math.Clamp(placed.Scale, MinHandScale, MaxHandScale) : 1;
        float turn = float.IsFinite(placed.YawDeg) ? placed.YawDeg : 0;
        var at = placed.Position;
        ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out var grade);

        // Beds and litter are laid out over the ground they lie on, the same way the generator does it.
        if (MountOf(normal) == DecorMount.Floor && (kit == "moss_clump" || DecorKitGeometry.IsScatterProp(kit)))
        {
            var facing = Vector3.TransformNormal(Vector3.UnitY, Turn(normal, turn));
            var resize = Matrix4x4.CreateTranslation(-at) * Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(at);
            bool Supported(Vector3 point, float radius) => sampler.HasLevelSeat(Vector3.Transform(point, resize));
            var bed = kit == "moss_clump"
                ? DecorKitGeometry.GenerateThicket(at, facing, 120, placed.Seed, material, grade, Supported)
                : DecorKitGeometry.GenerateScatter(kit, at, facing, 120, placed.Seed, material, grade, Supported, ctx.Theme.Joinery);
            if (!bed.IsEmpty)
            {
                if (size != 1) bed.Transform(resize);
                return bed;
            }
        }

        var forward = wall ? normal : Vector3.UnitY;
        Vector2? hanging = null;
        // What stands in for a hanging plant takes up the same stretch of wall, from the edge it hangs from down.
        if (wall && instead != null && IsHanging(instead.ProfileOrModuleId) && !instead.Mesh.IsEmpty && (kit == "ivy_patch" || IsHanging(kit)))
        {
            var right = Vector3.Normalize(Vector3.Cross(normal, Vector3.UnitZ));
            float low = instead.Mesh.Vertices.Min(v => Vector3.Dot(v - at, right)), high = instead.Mesh.Vertices.Max(v => Vector3.Dot(v - at, right));
            var space = new Vector2(MathF.Max(24, high - low), MathF.Max(22, at.Z - instead.BoundsMin.Z));
            at += right * ((low + high) * .5f);
            if (kit == "ivy_patch")
            {
                var cover = CoverWithIvy(at, normal, right, space, placed.Seed, material, grade, sampler);
                if (!cover.IsEmpty) return cover;
                at -= Vector3.UnitZ * MathF.Min(40, space.Y);
            }
            else hanging = space;
        }
        else if (IsHanging(kit))
        {
            // Growth is as wide as its support and stops short of whatever is beneath it.
            var rng = new DecorKitGeometry.DecorRng(placed.Seed ^ 0x51f3);
            var extent = new Vector2(112 * rng.Range(.85f, 1.2f), 128 * rng.Range(.8f, 1.25f)) * size;
            var out8 = at + (wall ? normal : -Vector3.UnitZ) * 8;
            extent.Y = MathF.Max(20 * size, MathF.Min(extent.Y, sampler.AvailableDrop(out8, extent.Y + 8) - 6));
            if (wall)
            {
                var right = Vector3.Normalize(Vector3.Cross(normal, Vector3.UnitZ));
                float left = Support(-1), rightward = Support(1);
                at += right * ((rightward - left) * .5f);
                extent.X = MathF.Max(24 * size, left + rightward);
                float Support(int side)
                {
                    float reach = 0;
                    for (float x = 8; x <= extent.X * .5f && sampler.HasBacking(at + right * (side * x), normal); x += 8) reach = x;
                    return reach + 4;
                }
            }
            hanging = extent;
        }

        // Larger growth has more leaves, not leaves the size of a player.
        float detail = hanging != null ? Math.Clamp(size, .5f, 1.35f) : size;
        var mesh = DecorKitGeometry.GenerateProp(kit, at, forward, Vector3.UnitZ, detail, placed.Seed, material, grade,
            hanging, fixtureTheme: ctx.Theme.Joinery);
        if (MathF.Abs(turn) > 1e-3f)
            mesh.Transform(Matrix4x4.CreateTranslation(-placed.Position) * Turn(normal, turn) * Matrix4x4.CreateTranslation(placed.Position));
        return mesh;
    }

    private static bool IsHanging(string kit) => MountOf(kit) == DecorMount.Wall && !IsWallMountedProp(kit);

    // Single patches climb a hand's breadth. Overlapping ones cover a whole stretch of wall, thinning out towards the ground.
    private static DecorMeshData CoverWithIvy(Vector3 top, Vector3 normal, Vector3 right, Vector2 space, int seed, string material,
        DecorColorGrade grade, DecorFieldSampler sampler)
    {
        const float across = 22, down = 20, tall = 34;
        var rng = new DecorKitGeometry.DecorRng(seed ^ 0x2b91);
        int columns = Math.Clamp((int)MathF.Round(space.X / across), 1, 40), rows = Math.Clamp((int)MathF.Round((space.Y - tall) / down) + 1, 1, 12);
        var patches = new List<DecorMeshData>(columns * rows);
        for (int c = 0; c < columns; c++)
        {
            float reach = rng.Range(.45f, 1);
            for (int r = 0; r < rows; r++)
            {
                float x = ((c + .5f) / columns - .5f) * space.X + rng.Range(-6, 6), z = tall + r * down + rng.Range(-4, 4);
                int own = (int)(rng.NextUInt() & 0x7fffffff);
                if (r > 0 && r >= rows * reach) continue;
                var at = top + right * x - Vector3.UnitZ * z;
                if (!sampler.HasBacking(at, normal) || !sampler.HasBacking(at + Vector3.UnitZ * (tall - 8), normal)) continue;
                patches.Add(DecorKitGeometry.GenerateProp("ivy_patch", at, normal, Vector3.UnitZ, 1, own, material, grade));
            }
        }
        return patches.Count == 0 ? new DecorMeshData() : DecorMeshData.MergeAll(patches, material, grade, patches[0].IsSoft, patches[0].IsGlass);
    }
}
