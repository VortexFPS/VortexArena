using System.Globalization;
using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Fairness invariant enforced by <see cref="DecorFairnessChecker"/> (backlog D14, plan §11.6).</summary>
public enum DecorFairnessRuleKind
{
    TouchZoneRelief = 0,
    UpperZoneRelief = 1,
    DoorwayClearance = 2,
    GameplayEntityClearance = 3,
    SoftConcealment = 4,
    PlayableLaneObstruction = 5,
    MinimumRoomBrightness = 6,
    ConnectedTrim = 7,
}

/// <summary>Remediation action taken by <see cref="DecorFairnessChecker"/> when a piece or room violates a rule.</summary>
public enum DecorFairnessAction
{
    Clamped = 0,
    Lifted = 1,
    Thinned = 2,
    Dropped = 3,
    FillLightAdded = 4,
    Warning = 5,
}

/// <summary>
/// Configurable fairness limits (plan §11.6: "The relief limits are settings, with these values as defaults").
/// </summary>
public sealed class DecorFairnessSettings
{
    public static DecorFairnessSettings Default { get; } = new();

    /// <summary>Height above local floor considered touchable by players (Quake units; default 96).</summary>
    public float TouchHeightLimit { get; init; } = 96f;

    /// <summary>Maximum outward relief protrusion from a backing solid in the touch zone (Quake units; default 8).</summary>
    public float MaxTouchRelief { get; init; } = 8f;

    /// <summary>Maximum outward relief protrusion above <see cref="TouchHeightLimit"/> (Quake units; default 24).</summary>
    public float MaxUpperRelief { get; init; } = 24f;

    /// <summary>Player standing head height below which soft foliage/banners cannot conceal a player (Quake units; default 72).</summary>
    public float SoftHeadHeight { get; init; } = 72f;

    /// <summary>Maximum fraction of a room's walkable footprint covered by low-height soft pieces (default 0.16).</summary>
    public float MaxLowSoftRoomCoverage { get; init; } = 0.16f;

    /// <summary>Maximum low-height soft pieces allowed within <see cref="SoftClusterRadius"/> (default 2).</summary>
    public int MaxLowSoftLocalCluster { get; init; } = 2;

    /// <summary>Horizontal radius used to detect dense concealment clusters of low-height soft pieces (Quake units; default 72).</summary>
    public float SoftClusterRadius { get; init; } = 72f;

    /// <summary>Maximum height of an un-liftable soft piece inside playable air below head height (Quake units; default 36).</summary>
    public float MaxLowSoftPieceHeight { get; init; } = 36f;

    /// <summary>Minimum unobstructed walkable lane width that heavy solid-looking props may never pinch below (Quake units; default 32).</summary>
    public float MinWalkableLaneWidth { get; init; } = 32f;

    /// <summary>Minimum acceptable Rec.709 luminance in any reachable room so styles never create pitch-black hiding corners (default 0.14).</summary>
    public float MinRoomLuminance { get; init; } = 0.14f;
}

/// <summary>One concrete fairness issue detected and (where possible) auto-remediated by <see cref="DecorFairnessChecker"/>.</summary>
public sealed record DecorFairnessFinding(
    DecorFairnessRuleKind Rule,
    DecorFairnessAction Action,
    string PieceId,
    int RoomId,
    Vector3 WorldPos,
    string Message);

/// <summary>Structured result returned by <see cref="DecorFairnessChecker"/> (backlog D14).</summary>
public sealed class DecorFairnessReport
{
    public bool Passed { get; init; } = true;
    public int RemediatedCount { get; init; }
    public int DroppedCount { get; init; }
    public IReadOnlyList<DecorFairnessFinding> Findings { get; init; } = Array.Empty<DecorFairnessFinding>();
    public string SummaryBadge { get; init; } = "Fair · 0 issues";

    public static DecorFairnessReport Clean() => new()
    {
        Passed = true,
        RemediatedCount = 0,
        DroppedCount = 0,
        Findings = Array.Empty<DecorFairnessFinding>(),
        SummaryBadge = "Fair · 0 issues",
    };

    public static DecorFairnessReport FromFindings(bool passed, IReadOnlyList<DecorFairnessFinding> findings)
    {
        DecorFairnessFinding[] sorted = findings.ToArray();
        Array.Sort(sorted, static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            if (c != 0) return c;
            c = a.Rule.CompareTo(b.Rule);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.PieceId, b.PieceId);
            if (c != 0) return c;
            return StringComparer.Ordinal.Compare(a.Message, b.Message);
        });

        int remediated = 0;
        int dropped = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            switch (sorted[i].Action)
            {
                case DecorFairnessAction.Dropped:
                    dropped++;
                    break;
                case DecorFairnessAction.Clamped:
                case DecorFairnessAction.Lifted:
                case DecorFairnessAction.Thinned:
                case DecorFairnessAction.FillLightAdded:
                    remediated++;
                    break;
            }
        }

        string badge;
        if (!passed)
        {
            badge = $"Review · {sorted.Length} {(sorted.Length == 1 ? "issue" : "issues")}";
        }
        else if (remediated == 0 && dropped == 0)
        {
            badge = "Fair · 0 issues";
        }
        else if (remediated > 0 && dropped == 0)
        {
            badge = $"Fair · {remediated} {(remediated == 1 ? "piece" : "pieces")} adjusted";
        }
        else if (remediated == 0 && dropped > 0)
        {
            badge = $"Fair · {dropped} {(dropped == 1 ? "piece" : "pieces")} removed";
        }
        else
        {
            badge = $"Fair · {remediated} adjusted, {dropped} removed";
        }

        return new DecorFairnessReport
        {
            Passed = passed,
            RemediatedCount = remediated,
            DroppedCount = dropped,
            Findings = sorted,
            SummaryBadge = badge,
        };
    }
}

/// <summary>
/// Pure Godot-free competitive fairness validator and auto-remediator for procedural decoration
/// (backlog D14, overhaul plan §11.6).
///
/// Guarantees that decoration stays strictly render-only and never lies about collision, blocks doorways,
/// crowds spawns/pickups, conceals players in low foliage, obstructs walkable lanes, or leaves reachable
/// rooms pitch-black.
/// </summary>
public static class DecorFairnessChecker
{
    private static readonly Vector3 Rec709Luma = new(0.2126f, 0.7152f, 0.0722f);

    private static readonly HashSet<string> HeavyFloorProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "crate_box",
        "crate_stack",
        "barrel_cyl",
        "brazier",
    };

    private static readonly HashSet<string> LiftableHangingProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "hanging_vines",
        "alien_tendrils",
        "spider_web",
        "wall_banner",
        "ceiling_pendant",
    };

    /// <summary>
    /// Validate and auto-remediate all pieces and lights across the entire <paramref name="map"/>.
    /// Mutates <paramref name="pieces"/> and <paramref name="lights"/> in-place and returns a
    /// deterministic <see cref="DecorFairnessReport"/>.
    /// </summary>
    public static DecorFairnessReport CheckAndRemediate(
        InterpretedMap map,
        List<DecorSolvedPiece> pieces,
        List<DecorSolvedLight> lights,
        DecorVariantSpec effectiveVariant,
        VmapDocument? doc = null,
        DecorFairnessSettings? settings = null,
        int? onlyRoomId = null,
        IReadOnlySet<string>? elsewhere = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(pieces);
        ArgumentNullException.ThrowIfNull(lights);
        ArgumentNullException.ThrowIfNull(effectiveVariant);

        DecorFairnessSettings cfg = settings ?? DecorFairnessSettings.Default;
        var findings = new List<DecorFairnessFinding>();
        var droppedPieceIds = new HashSet<string>(StringComparer.Ordinal);

        // Pre-index features for O(1)/fast lookup
        var doorways = new List<InterpretedFeature>();
        var pillarsByRoom = new Dictionary<int, List<InterpretedFeature>>();
        var alcovesByRoom = new Dictionary<int, List<InterpretedFeature>>();
        var stairsAndRamps = new List<InterpretedFeature>();
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            if (f.Ignored)
                continue;
            switch (f.Kind)
            {
                case InterpretedFeatureKind.Doorway:
                case InterpretedFeatureKind.Passage:
                    doorways.Add(f);
                    break;
                case InterpretedFeatureKind.Pillar:
                    AddToBucket(pillarsByRoom, f.RoomId, f);
                    break;
                case InterpretedFeatureKind.Alcove:
                    AddToBucket(alcovesByRoom, f.RoomId, f);
                    break;
                case InterpretedFeatureKind.Stairs:
                case InterpretedFeatureKind.Ramp:
                    stairsAndRamps.Add(f);
                    break;
            }
        }

        var gameplayEntities = new List<InterpretedEntityAttachment>();
        var authoredLightsByRoom = new Dictionary<int, List<(Vector3 Origin, float Intensity)>>();
        for (int i = 0; i < map.Entities.Count; i++)
        {
            InterpretedEntityAttachment e = map.Entities[i];
            if (e.Kind == GameplayEntityKind.Light)
            {
                float lightVal = ReadAuthoredLightStrength(doc, e.EntityId);
                if (!authoredLightsByRoom.TryGetValue(e.RoomId, out List<(Vector3, float)>? bucket))
                {
                    bucket = new List<(Vector3, float)>();
                    authoredLightsByRoom[e.RoomId] = bucket;
                }
                bucket.Add((e.Origin, lightVal));
            }
            else if (NeedsClearance(e))
            {
                gameplayEntities.Add(e);
            }
        }

        // Sort pieces canonically before checking so thinning/dropping decisions are 100% deterministic.
        pieces.Sort(static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.PieceId, b.PieceId);
        });

        var keptPieces = new List<DecorSolvedPiece>(pieces.Count);
        var lowSoftByRoom = new Dictionary<int, List<DecorSolvedPiece>>();

        for (int i = 0; i < pieces.Count; i++)
        {
            DecorSolvedPiece piece = pieces[i];
            if (onlyRoomId.HasValue && piece.RoomId != onlyRoomId.Value)
            {
                keptPieces.Add(piece);
                continue;
            }

            if (piece.Mesh is null || piece.Mesh.IsEmpty)
            {
                droppedPieceIds.Add(piece.PieceId);
                continue;
            }

            InterpretedRoom? room = map.FindRoom(piece.RoomId);
            float localFloorZ = ResolveLocalFloorZ(map, room, piece);

            // ---------------------------------------------------------------------------------
            // Rule 2: Doorway Clear-Width Protection (ZERO vertices or edges inside ClearMin..ClearMax)
            // ---------------------------------------------------------------------------------
            if (ViolatesAnyDoorway(piece, doorways, out InterpretedFeature? hitDoor))
            {
                droppedPieceIds.Add(piece.PieceId);
                findings.Add(new DecorFairnessFinding(
                    DecorFairnessRuleKind.DoorwayClearance,
                    DecorFairnessAction.Dropped,
                    piece.PieceId,
                    piece.RoomId,
                    piece.AnchorPos,
                    $"Removed '{piece.ProfileOrModuleId}' because it intruded into doorway '{hitDoor!.TargetKey}' clear width."));
                continue;
            }

            // ---------------------------------------------------------------------------------
            // Rule 3: Gameplay Entity Clearance (spawns, items, weapons, flags, jump pads, teleporters)
            // ---------------------------------------------------------------------------------
            if (!piece.IsSoft && ViolatesGameplayEntity(piece, gameplayEntities, out InterpretedEntityAttachment? hitEnt))
            {
                droppedPieceIds.Add(piece.PieceId);
                findings.Add(new DecorFairnessFinding(
                    DecorFairnessRuleKind.GameplayEntityClearance,
                    DecorFairnessAction.Dropped,
                    piece.PieceId,
                    piece.RoomId,
                    piece.AnchorPos,
                    $"Removed '{piece.ProfileOrModuleId}' to protect {hitEnt!.ClassName} clearance ({hitEnt.ClearanceRadius:0}u)."));
                continue;
            }

            // ---------------------------------------------------------------------------------
            // Rule 5: Solid-Looking Unreachable / Playable Lane Guard (heavy floor props)
            // ---------------------------------------------------------------------------------
            bool isHeavyFloorProp = !piece.IsSoft && !piece.IsGlass && IsHeavyFloorProp(piece);
            if (isHeavyFloorProp)
            {
                if (ViolatesPlayableLane(map, room, piece, alcovesByRoom, stairsAndRamps, cfg, out string laneReason))
                {
                    droppedPieceIds.Add(piece.PieceId);
                    findings.Add(new DecorFairnessFinding(
                        DecorFairnessRuleKind.PlayableLaneObstruction,
                        DecorFairnessAction.Dropped,
                        piece.PieceId,
                        piece.RoomId,
                        piece.AnchorPos,
                        $"Removed solid prop '{piece.ProfileOrModuleId}': {laneReason}"));
                    continue;
                }
            }

            // ---------------------------------------------------------------------------------
            // Rule 1: Touch-Zone (<= 8u below 96u) & Upper-Zone (<= 24u above 96u) Relief Cap
            // ---------------------------------------------------------------------------------
            if (!piece.IsSoft && !piece.IsGlass && !isHeavyFloorProp)
            {
                bool touchable = (piece.BoundsMin.Z - localFloorZ) <= cfg.TouchHeightLimit;
                float limit = touchable ? cfg.MaxTouchRelief : cfg.MaxUpperRelief;
                DecorFairnessRuleKind ruleKind = touchable
                    ? DecorFairnessRuleKind.TouchZoneRelief
                    : DecorFairnessRuleKind.UpperZoneRelief;

                if (piece.TargetClass == DecorTargetClass.Pillar && piece.LayerKind == DecorKitRuleKind.Module)
                {
                    InterpretedFeature? hostPillar = FindPillar(pillarsByRoom, piece);
                    if (hostPillar is not null)
                    {
                        float maxRel = MeasurePillarRelief(piece.Mesh, hostPillar);
                        if (maxRel > limit + 0.05f)
                        {
                            if (ClampPillarRelief(piece, hostPillar, limit))
                            {
                                findings.Add(new DecorFairnessFinding(
                                    ruleKind,
                                    DecorFairnessAction.Clamped,
                                    piece.PieceId,
                                    piece.RoomId,
                                    piece.AnchorPos,
                                    $"Clamped '{piece.ProfileOrModuleId}' pillar relief from {maxRel:0.#}u to {limit:0.#}u."));
                            }
                            else
                            {
                                droppedPieceIds.Add(piece.PieceId);
                                findings.Add(new DecorFairnessFinding(
                                    ruleKind,
                                    DecorFairnessAction.Dropped,
                                    piece.PieceId,
                                    piece.RoomId,
                                    piece.AnchorPos,
                                    $"Removed '{piece.ProfileOrModuleId}' because pillar relief ({maxRel:0.#}u) exceeded {limit:0.#}u and could not be safely clamped."));
                                continue;
                            }
                        }
                    }
                }
                else
                {
                    Vector3 normal = DecorKitGeometry.SafeNormalize(piece.AnchorNormal, Vector3.UnitY);
                    float maxRel = piece.Relief > 0 ? piece.Relief : MeasureSurfaceRelief(piece.Mesh, piece.AnchorPos, normal);
                    if (maxRel > limit + 0.05f)
                    {
                        if (ClampSurfaceRelief(piece, normal, limit))
                        {
                            findings.Add(new DecorFairnessFinding(
                                ruleKind,
                                DecorFairnessAction.Clamped,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Clamped '{piece.ProfileOrModuleId}' relief from {maxRel:0.#}u to {limit:0.#}u ({(touchable ? "touch zone" : "upper zone")})."));
                        }
                        else
                        {
                            droppedPieceIds.Add(piece.PieceId);
                            findings.Add(new DecorFairnessFinding(
                                ruleKind,
                                DecorFairnessAction.Dropped,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Removed '{piece.ProfileOrModuleId}' because relief ({maxRel:0.#}u) exceeded {limit:0.#}u and could not be safely clamped."));
                            continue;
                        }
                    }
                }
            }

            // ---------------------------------------------------------------------------------
            // Rule 4 (Phase A): Soft Piece Lift / Single-Piece Height Check below Head Height (72u)
            // ---------------------------------------------------------------------------------
            if (piece.IsSoft)
            {
                float headZ = localFloorZ + cfg.SoftHeadHeight;
                bool dipsBelowHead = piece.BoundsMin.Z < headZ - 0.5f && piece.BoundsMax.Z > localFloorZ + 10f;
                if (dipsBelowHead)
                {
                    if (LiftableHangingProps.Contains(piece.ProfileOrModuleId))
                    {
                        float neededLift = headZ - piece.BoundsMin.Z;
                        float ceilLimit = room is not null ? room.CeilingZ - 2f : piece.BoundsMax.Z + neededLift;
                        // A wall-rooted curtain cannot be translated to the ceiling of
                        // a multilevel room. Shorten it from the tip or omit it entirely.
                        bool rooted = DecorKitGeometry.IsOrganicProp(piece.ProfileOrModuleId);
                        if (rooted) ceilLimit = piece.BoundsMax.Z;
                        float availHeadroom = ceilLimit - piece.BoundsMax.Z;

                        if (!rooted && availHeadroom >= neededLift - 0.5f)
                        {
                            TranslatePieceZ(piece, neededLift);
                            findings.Add(new DecorFairnessFinding(
                                DecorFairnessRuleKind.SoftConcealment,
                                DecorFairnessAction.Lifted,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Lifted soft '{piece.ProfileOrModuleId}' by {neededLift:0.#}u to clear player head height ({cfg.SoftHeadHeight:0}u)."));
                        }
                        else if (ceilLimit > headZ + 12f)
                        {
                            // Compress vertical drop so piece hangs strictly above headZ and below ceilLimit.
                            float targetTop = MathF.Min(ceilLimit, MathF.Max(piece.BoundsMax.Z, headZ + 16f));
                            CompressPieceVerticalRange(piece, headZ, targetTop);
                            findings.Add(new DecorFairnessFinding(
                                DecorFairnessRuleKind.SoftConcealment,
                                DecorFairnessAction.Thinned,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Shortened hanging '{piece.ProfileOrModuleId}' above {cfg.SoftHeadHeight:0}u to prevent head-height concealment."));
                        }
                        else
                        {
                            // Low ceiling: drop hanging banner/vine that cannot clear head height.
                            droppedPieceIds.Add(piece.PieceId);
                            findings.Add(new DecorFairnessFinding(
                                DecorFairnessRuleKind.SoftConcealment,
                                DecorFairnessAction.Dropped,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Removed hanging '{piece.ProfileOrModuleId}' in low-ceiling space to avoid concealing players."));
                            continue;
                        }
                    }
                    else
                    {
                        // Floor / low-wall soft foliage (ferns, ivy, tall moss): enforce max height and track for density pass.
                        float lowSpan = MathF.Min(piece.BoundsMax.Z, headZ) - MathF.Max(piece.BoundsMin.Z, localFloorZ);
                        if (lowSpan > cfg.MaxLowSoftPieceHeight)
                        {
                            float scale = Math.Clamp((cfg.MaxLowSoftPieceHeight * 0.85f) / lowSpan, 0.35f, 0.9f);
                            ScalePieceAroundAnchor(piece, scale);
                            findings.Add(new DecorFairnessFinding(
                                DecorFairnessRuleKind.SoftConcealment,
                                DecorFairnessAction.Thinned,
                                piece.PieceId,
                                piece.RoomId,
                                piece.AnchorPos,
                                $"Thinned low-height soft '{piece.ProfileOrModuleId}' ({scale:0.##}x) so it cannot conceal crouched players."));
                        }

                        // Re-check doorway after any scale/lift, then queue for room/cluster concealment check.
                        if (!lowSoftByRoom.TryGetValue(piece.RoomId, out List<DecorSolvedPiece>? softList))
                        {
                            softList = new List<DecorSolvedPiece>();
                            lowSoftByRoom[piece.RoomId] = softList;
                        }
                        softList.Add(piece);
                    }
                }
            }

            keptPieces.Add(piece);
        }

        // ---------------------------------------------------------------------------------
        // Rule 4 (Phase B): Soft Foliage Local Cluster & Room Density Concealment Guard
        // ---------------------------------------------------------------------------------
        foreach (int roomId in lowSoftByRoom.Keys.OrderBy(static k => k))
        {
            List<DecorSolvedPiece> softList = lowSoftByRoom[roomId];
            InterpretedRoom? room = map.FindRoom(roomId);
            float roomArea = MathF.Max(64f * 64f, room?.FootprintArea ?? 16384f);
            float maxTotalArea = roomArea * cfg.MaxLowSoftRoomCoverage;
            float accumArea = 0f;
            float clusterRadiusSq = cfg.SoftClusterRadius * cfg.SoftClusterRadius;
            var acceptedSoft = new List<DecorSolvedPiece>(softList.Count);

            for (int i = 0; i < softList.Count; i++)
            {
                DecorSolvedPiece p = softList[i];
                float dx = MathF.Max(4f, p.BoundsMax.X - p.BoundsMin.X);
                float dy = MathF.Max(4f, p.BoundsMax.Y - p.BoundsMin.Y);
                float area = dx * dy;

                int nearby = 0;
                Vector3 center = (p.BoundsMin + p.BoundsMax) * 0.5f;
                for (int j = 0; j < acceptedSoft.Count; j++)
                {
                    Vector3 oc = (acceptedSoft[j].BoundsMin + acceptedSoft[j].BoundsMax) * 0.5f;
                    float distSq = (center.X - oc.X) * (center.X - oc.X) + (center.Y - oc.Y) * (center.Y - oc.Y);
                    if (distSq <= clusterRadiusSq)
                        nearby++;
                }

                if (nearby >= cfg.MaxLowSoftLocalCluster || accumArea + area > maxTotalArea)
                {
                    // Try thinning once if room budget permits and local cluster isn't already saturated.
                    if (nearby < cfg.MaxLowSoftLocalCluster && accumArea + area * 0.36f <= maxTotalArea)
                    {
                        ScalePieceAroundAnchor(p, 0.6f);
                        accumArea += area * 0.36f;
                        acceptedSoft.Add(p);
                        findings.Add(new DecorFairnessFinding(
                            DecorFairnessRuleKind.SoftConcealment,
                            DecorFairnessAction.Thinned,
                            p.PieceId,
                            p.RoomId,
                            p.AnchorPos,
                            $"Thinned soft '{p.ProfileOrModuleId}' to keep low-height foliage coverage readable."));
                    }
                    else
                    {
                        droppedPieceIds.Add(p.PieceId);
                        keptPieces.Remove(p);
                        findings.Add(new DecorFairnessFinding(
                            DecorFairnessRuleKind.SoftConcealment,
                            DecorFairnessAction.Dropped,
                            p.PieceId,
                            p.RoomId,
                            p.AnchorPos,
                            $"Removed excess low-height soft '{p.ProfileOrModuleId}' to prevent player concealment."));
                    }
                }
                else
                {
                    accumArea += area;
                    acceptedSoft.Add(p);
                }
            }
        }

        // A pickup or doorway can invalidate just one chord of a round. Keep the
        // straight ends capped and omit the entire connector before reconciling lights.
        var keptById = new Dictionary<string, DecorSolvedPiece>(keptPieces.Count, StringComparer.Ordinal);
        foreach (var piece in keptPieces) keptById[piece.PieceId] = piece;
        keptPieces.RemoveAll(piece =>
        {
            if (piece.RoundSupports is not { } supports) return false;
            piece.RoundSupports = null;
            foreach (var id in supports)
            {
                if (keptById.ContainsKey(id) || elsewhere?.Contains(id) == true) continue;
                droppedPieceIds.Add(piece.PieceId);
                findings.Add(new DecorFairnessFinding(DecorFairnessRuleKind.ConnectedTrim,
                    DecorFairnessAction.Dropped, piece.PieceId, piece.RoomId, piece.AnchorPos,
                    $"Removed incomplete trim because '{id}' was unavailable."));
                return true;
            }
            return false;
        });
        pieces.Clear();
        pieces.AddRange(keptPieces);

        for (int i = lights.Count - 1; i >= 0; i--)
        {
            DecorSolvedLight l = lights[i];
            if (onlyRoomId.HasValue && l.RoomId != onlyRoomId.Value)
                continue;
            if (!string.IsNullOrEmpty(l.SourcePieceId) && droppedPieceIds.Contains(l.SourcePieceId))
            {
                lights.RemoveAt(i);
            }
            else if (!string.IsNullOrEmpty(l.SourcePieceId)
                     && l.SourceKind == DecorLightSourceKind.Fixture
                     && keptById.TryGetValue(l.SourcePieceId, out DecorSolvedPiece? owner))
            {
                if (owner.LightPos != l.Position)
                {
                    lights[i] = new DecorSolvedLight
                    {
                        LightId = l.LightId,
                        SourcePieceId = l.SourcePieceId,
                        RoomId = l.RoomId,
                        SourceKind = l.SourceKind,
                        Position = owner.LightPos,
                        Direction = l.Direction,
                        Color = l.Color,
                        Intensity = l.Intensity,
                        Radius = l.Radius,
                        IsStainedGlass = l.IsStainedGlass,
                        PlainReason = l.PlainReason,
                    };
                }
            }
        }

        // Remove stale FairnessFill lights in the checked room(s) before re-evaluating Rule 6.
        for (int i = lights.Count - 1; i >= 0; i--)
        {
            if (lights[i].SourceKind == DecorLightSourceKind.FairnessFill
                && (!onlyRoomId.HasValue || lights[i].RoomId == onlyRoomId.Value))
            {
                lights.RemoveAt(i);
            }
        }

        // ---------------------------------------------------------------------------------
        // Rule 6: Minimum Reachable Room Brightness Check
        // ---------------------------------------------------------------------------------
        for (int i = 0; i < map.Rooms.Count; i++)
        {
            InterpretedRoom room = map.Rooms[i];
            if (room.Ignored || room.VoxelCount <= 0)
                continue;
            if (onlyRoomId.HasValue && room.Id != onlyRoomId.Value)
                continue;

            float minLuma = EvaluateRoomMinLuminance(room, effectiveVariant, lights, authoredLightsByRoom);
            if (minLuma < cfg.MinRoomLuminance)
            {
                float deficit = cfg.MinRoomLuminance - minLuma;
                Vector3 sz = room.Size;
                float diag = MathF.Sqrt(sz.X * sz.X + sz.Y * sz.Y + sz.Z * sz.Z);
                float radius = MathF.Max(320f, diag * 1.35f);
                float fillZ = MathF.Min(room.CeilingZ - 16f, room.FloorZ + MathF.Max(96f, room.AverageHeight * 0.72f));
                Vector3 fillPos = new(room.Center.X, room.Center.Y, MathF.Max(room.FloorZ + 32f, fillZ));

                // Compute intensity analytically so even the farthest room corner clears MinRoomLuminance cleanly.
                float worstDist = MathF.Max(1f, diag * 0.55f);
                float cornerAtten = MathF.Max(0.18f, MathF.Pow(Math.Clamp(1f - worstDist / radius, 0f, 1f), 2f));
                Vector3 fillColor = new(0.95f, 0.96f, 1.00f);
                float fillColorLuma = Vector3.Dot(fillColor, Rec709Luma);
                float needed = (deficit + 0.03f) / MathF.Max(0.05f, cornerAtten * 0.42f * fillColorLuma);
                float intensity = Math.Clamp(needed, 0.35f, 4.0f);
                string fillId = $"light:fairness:room:{room.Id}";

                lights.Add(new DecorSolvedLight
                {
                    LightId = fillId,
                    SourcePieceId = string.Empty,
                    RoomId = room.Id,
                    SourceKind = DecorLightSourceKind.FairnessFill,
                    Position = fillPos,
                    Direction = Vector3.Zero,
                    Color = fillColor,
                    Intensity = intensity,
                    Radius = radius,
                    IsStainedGlass = false,
                    PlainReason = $"Fairness readability fill light added so room {room.Id} never drops below minimum playable brightness.",
                });

                findings.Add(new DecorFairnessFinding(
                    DecorFairnessRuleKind.MinimumRoomBrightness,
                    DecorFairnessAction.FillLightAdded,
                    $"room:{room.Id}",
                    room.Id,
                    fillPos,
                    $"Added gentle fill light in '{room.Name}' (luminance was {minLuma:0.00} < {cfg.MinRoomLuminance:0.00})."));
            }
        }

        // Canonical sort on lights after any additions.
        lights.Sort(static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.LightId, b.LightId);
        });

        // Final verification pass: confirm zero unresolved hard violations remain.
        bool passed = VerifyPostRemediation(map, keptPieces, lights, doorways, effectiveVariant, authoredLightsByRoom, cfg, onlyRoomId, findings);
        return DecorFairnessReport.FromFindings(passed, findings);
    }

    // =============================================================================================
    //  Rule Helpers
    // =============================================================================================

    private static bool IsHeavyFloorProp(DecorSolvedPiece piece)
        => piece.LayerKind == DecorKitRuleKind.Prop && HeavyFloorProps.Contains(piece.ProfileOrModuleId)
           || (piece.LayerKind == DecorKitRuleKind.LightFixture
               && string.Equals(piece.ProfileOrModuleId, "brazier", StringComparison.OrdinalIgnoreCase));

    private static float ResolveLocalFloorZ(InterpretedMap map, InterpretedRoom? room, DecorSolvedPiece piece)
    {
        VoxelCoord vc = map.Voxels.WorldToVoxel(piece.AnchorPos);
        if (map.Voxels.TryGetCell(vc, out PlayableAirCell cell))
            return map.Voxels.VoxelCenter(vc).Z - cell.FloorHeight;
        if (room is not null)
            return room.FloorZ;
        return piece.BoundsMin.Z;
    }

    private static float MeasureSurfaceRelief(DecorMeshData mesh, Vector3 anchorPos, Vector3 outwardNormal)
    {
        float maxD = 0f;
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            float d = Vector3.Dot(mesh.Vertices[i] - anchorPos, outwardNormal);
            if (d > maxD)
                maxD = d;
        }
        return maxD;
    }

    private static bool ClampSurfaceRelief(DecorSolvedPiece piece, Vector3 outwardNormal, float maxAllowed)
    {
        DecorMeshData mesh = piece.Mesh;
        float maxD = MeasureSurfaceRelief(mesh, piece.AnchorPos, outwardNormal);
        if (maxD <= maxAllowed + 1e-4f)
            return true;
        if (maxD <= 1e-4f || maxAllowed < 0.5f)
            return false;

        float scale = maxAllowed / maxD;
        // Guard against extreme squashing that would collapse geometry into zero-area slivers.
        if (scale < 0.12f)
            return false;

        float invScale = 1f / scale;
        Vector3 anchor = piece.AnchorPos;

        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            Vector3 v = mesh.Vertices[i];
            float d = Vector3.Dot(v - anchor, outwardNormal);
            if (d > 0f)
                mesh.Vertices[i] = v - outwardNormal * (d * (1f - scale));

            Vector3 n = mesh.Normals[i];
            float nd = Vector3.Dot(n, outwardNormal);
            Vector3 scaledN = n + outwardNormal * (nd * (invScale - 1f));
            mesh.Normals[i] = DecorKitGeometry.SafeNormalize(scaledN, n);
        }

        mesh.RecalculateBounds();
        piece.BoundsMin = mesh.BoundsMin;
        piece.BoundsMax = mesh.BoundsMax;

        if (piece.EmitsLight)
        {
            float ld = Vector3.Dot(piece.LightPos - anchor, outwardNormal);
            if (ld > maxAllowed + 4f)
                piece.LightPos = anchor + outwardNormal * (maxAllowed + 4f)
                    + (piece.LightPos - anchor - outwardNormal * ld);
        }

        return mesh.ValidateGeometry(out _);
    }

    private static float MeasurePillarRelief(DecorMeshData mesh, InterpretedFeature pillar)
    {
        float maxRel = 0f;
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            Vector3 v = mesh.Vertices[i] - pillar.Center;
            float rx = MathF.Abs(Vector3.Dot(v, pillar.TangentRight)) - pillar.Width * 0.5f;
            float ry = MathF.Abs(Vector3.Dot(v, pillar.FacingNormal)) - pillar.Depth * 0.5f;
            float r = MathF.Max(rx, ry);
            if (r > maxRel)
                maxRel = r;
        }
        return maxRel;
    }

    private static bool ClampPillarRelief(DecorSolvedPiece piece, InterpretedFeature pillar, float maxAllowed)
    {
        DecorMeshData mesh = piece.Mesh;
        float maxRel = MeasurePillarRelief(mesh, pillar);
        if (maxRel <= maxAllowed + 1e-4f)
            return true;
        if (maxRel <= 1e-4f || maxAllowed < 0.5f)
            return false;

        float scale = maxAllowed / maxRel;
        if (scale < 0.12f)
            return false;

        // Compress only the material outside the actual column, in its local frame.
        // World-axis clamping would shear diagonal wraps and miss their inner corners.
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            Vector3 v = mesh.Vertices[i] - pillar.Center;
            float x = Vector3.Dot(v, pillar.TangentRight);
            float y = Vector3.Dot(v, pillar.FacingNormal);
            float dx = x - Math.Clamp(x, -pillar.Width * 0.5f, pillar.Width * 0.5f);
            float dy = y - Math.Clamp(y, -pillar.Depth * 0.5f, pillar.Depth * 0.5f);
            mesh.Vertices[i] -= (1 - scale) * (dx * pillar.TangentRight + dy * pillar.FacingNormal);
        }

        mesh.RecalculateBounds();
        piece.BoundsMin = mesh.BoundsMin;
        piece.BoundsMax = mesh.BoundsMax;
        return mesh.ValidateGeometry(out _);
    }

    private static bool ViolatesAnyDoorway(
        DecorSolvedPiece piece,
        List<InterpretedFeature> doorways,
        out InterpretedFeature? hitDoor)
    {
        const float eps = 0.08f;
        DecorMeshData mesh = piece.Mesh;

        for (int d = 0; d < doorways.Count; d++)
        {
            InterpretedFeature door = doorways[d];
            Vector3 cMin = door.ClearMin + new Vector3(eps);
            Vector3 cMax = door.ClearMax - new Vector3(eps);
            if (cMin.X >= cMax.X || cMin.Y >= cMax.Y || cMin.Z >= cMax.Z)
                continue;

            // Fast AABB rejection
            if (piece.BoundsMax.X <= cMin.X || piece.BoundsMin.X >= cMax.X
                || piece.BoundsMax.Y <= cMin.Y || piece.BoundsMin.Y >= cMax.Y
                || piece.BoundsMax.Z <= cMin.Z || piece.BoundsMin.Z >= cMax.Z)
            {
                continue;
            }

            // 1. Direct vertex-in-opening check
            for (int v = 0; v < mesh.Vertices.Count; v++)
            {
                Vector3 p = mesh.Vertices[v];
                if (p.X > cMin.X && p.X < cMax.X
                    && p.Y > cMin.Y && p.Y < cMax.Y
                    && p.Z > cMin.Z && p.Z < cMax.Z)
                {
                    hitDoor = door;
                    return true;
                }
            }

            // 2. Triangle-edge penetration check (catches long sweeps bridging across an opening)
            for (int t = 0; t + 2 < mesh.Indices.Count; t += 3)
            {
                Vector3 a = mesh.Vertices[mesh.Indices[t]];
                Vector3 b = mesh.Vertices[mesh.Indices[t + 1]];
                Vector3 c = mesh.Vertices[mesh.Indices[t + 2]];
                if (SegmentIntersectsAabb(a, b, cMin, cMax)
                    || SegmentIntersectsAabb(b, c, cMin, cMax)
                    || SegmentIntersectsAabb(c, a, cMin, cMax))
                {
                    hitDoor = door;
                    return true;
                }
            }
        }

        hitDoor = null;
        return false;
    }

    private static bool SegmentIntersectsAabb(Vector3 a, Vector3 b, Vector3 bMin, Vector3 bMax)
    {
        Vector3 dir = b - a;
        float tMin = 0f;
        float tMax = 1f;

        if (!SlabIntersect(a.X, dir.X, bMin.X, bMax.X, ref tMin, ref tMax)) return false;
        if (!SlabIntersect(a.Y, dir.Y, bMin.Y, bMax.Y, ref tMin, ref tMax)) return false;
        if (!SlabIntersect(a.Z, dir.Z, bMin.Z, bMax.Z, ref tMin, ref tMax)) return false;
        return tMax > tMin + 1e-5f;
    }

    private static bool SlabIntersect(float start, float delta, float lo, float hi, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(delta) < 1e-8f)
            return start > lo && start < hi;
        float inv = 1f / delta;
        float t0 = (lo - start) * inv;
        float t1 = (hi - start) * inv;
        if (t0 > t1) (t0, t1) = (t1, t0);
        if (t0 > tMin) tMin = t0;
        if (t1 < tMax) tMax = t1;
        return tMin <= tMax;
    }

    internal static bool NeedsClearance(InterpretedEntityAttachment e) =>
        e.Kind is GameplayEntityKind.Spawn or GameplayEntityKind.Weapon or GameplayEntityKind.Item
            or GameplayEntityKind.Flag or GameplayEntityKind.JumpPad or GameplayEntityKind.Teleporter;

    /// <summary>
    /// The part of a wall moulding that would run through a pickup or spawn, as distances from <paramref name="start"/>
    /// along it, or null when the moulding clears it. A moulding hugs the wall. Behind an item that floats in front of it
    /// it stays whole, for a notch in a skirting draws more attention than the skirting does.
    /// </summary>
    internal static (float From, float To)? PickupSpan(InterpretedEntityAttachment e, Vector3 start, Vector3 normal,
        Vector3 along, float relief)
    {
        float radius = MathF.Min(e.ClearanceRadius > 0f ? e.ClearanceRadius : 32f, 5f);
        float flat = MathF.Sqrt(along.X * along.X + along.Y * along.Y);
        if (flat < 0.01f) return null;
        float x = e.Origin.X - start.X, y = e.Origin.Y - start.Y;
        float off = x * normal.X + y * normal.Y;
        off = off < 0 ? -off : MathF.Max(0, off - relief);
        if (off >= radius) return null;
        float half = MathF.Sqrt(radius * radius - off * off);
        float at = (x * along.X + y * along.Y) / flat;
        return ((at - half) / flat, (at + half) / flat);
    }

    /// <summary>Whether a rigid fitting in this box would stand in a doorway, or in the space of a spawn, an item or a flag.</summary>
    internal static bool Crowds(InterpretedMap map, Vector3 min, Vector3 max)
    {
        foreach (var f in map.Features)
            if (!f.Ignored && f.Kind is InterpretedFeatureKind.Doorway or InterpretedFeatureKind.Passage && max.X > f.ClearMin.X && min.X < f.ClearMax.X && max.Y > f.ClearMin.Y && min.Y < f.ClearMax.Y
                && max.Z > f.ClearMin.Z && min.Z < f.ClearMax.Z) return true;
        foreach (var e in map.Entities)
        {
            if (!NeedsClearance(e) || max.Z < e.Origin.Z - 24 || min.Z > e.Origin.Z + 72) continue;
            float r = e.ClearanceRadius > 0 ? e.ClearanceRadius : 32;
            var gap = new Vector2(e.Origin.X - Math.Clamp(e.Origin.X, min.X, max.X), e.Origin.Y - Math.Clamp(e.Origin.Y, min.Y, max.Y));
            if (gap.LengthSquared() < r * r) return true;
        }
        return false;
    }

    private static bool ViolatesGameplayEntity(
        DecorSolvedPiece piece,
        List<InterpretedEntityAttachment> entities,
        out InterpretedEntityAttachment? hitEntity)
    {
        bool isFlushWallTrim = piece.LayerKind is DecorKitRuleKind.Sweep or DecorKitRuleKind.Module;

        for (int i = 0; i < entities.Count; i++)
        {
            InterpretedEntityAttachment ent = entities[i];
            float rawRadius = ent.ClearanceRadius > 0f ? ent.ClearanceRadius : 32f;
            // A field and its piers stand no further out than the skirting below them.
            float checkRadius = piece.TargetClass == DecorTargetClass.WallField ? MathF.Min(rawRadius, 8f)
                : isFlushWallTrim ? MathF.Min(rawRadius, 18f) : rawRadius;

            float zLo = ent.Origin.Z - 24f;
            float zHi = ent.Origin.Z + 72f;
            if (piece.BoundsMax.Z < zLo || piece.BoundsMin.Z > zHi)
                continue;

            // The box round a long moulding on a diagonal wall covers most of the room in front of it.
            if (piece.Trim is { } trim)
            {
                if (PickupSpan(ent, trim.A, trim.Normal, trim.Along, trim.Relief) is not { } hole ||
                    hole.To < 0.05f || hole.From > trim.Length - 0.05f) continue;
                hitEntity = ent;
                return true;
            }

            float cx = Math.Clamp(ent.Origin.X, piece.BoundsMin.X, piece.BoundsMax.X);
            float cy = Math.Clamp(ent.Origin.Y, piece.BoundsMin.Y, piece.BoundsMax.Y);
            float dx = ent.Origin.X - cx;
            float dy = ent.Origin.Y - cy;
            if (dx * dx + dy * dy < checkRadius * checkRadius)
            {
                // The box round a panel on a diagonal or a curved wall covers floor that the panel is nowhere near.
                if (piece.TargetClass is DecorTargetClass.WallField or DecorTargetClass.Panel && !Reaches(piece.Mesh, ent.Origin, checkRadius, zLo, zHi)) continue;
                hitEntity = ent;
                return true;
            }
        }

        hitEntity = null;
        return false;
    }

    private static bool Reaches(DecorMeshData mesh, Vector3 centre, float radius, float zLo, float zHi)
    {
        var at = new Vector2(centre.X, centre.Y);
        for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
            for (int k = 0; k < 3; k++)
            {
                Vector3 a = mesh.Vertices[mesh.Indices[i + k]], b = mesh.Vertices[mesh.Indices[i + (k + 1) % 3]];
                if (Math.Max(a.Z, b.Z) < zLo || Math.Min(a.Z, b.Z) > zHi) continue;
                Vector2 p = new(a.X, a.Y), d = new Vector2(b.X, b.Y) - p;
                float t = Math.Clamp(Vector2.Dot(at - p, d) / Math.Max(1e-4f, d.LengthSquared()), 0, 1);
                if (Vector2.DistanceSquared(at, p + d * t) < radius * radius) return true;
            }
        return false;
    }

    private static bool ViolatesPlayableLane(
        InterpretedMap map,
        InterpretedRoom? room,
        DecorSolvedPiece piece,
        Dictionary<int, List<InterpretedFeature>> alcovesByRoom,
        List<InterpretedFeature> stairsAndRamps,
        DecorFairnessSettings cfg,
        out string reason)
    {
        // Never allow heavy solid props on stairs or ramps.
        for (int i = 0; i < stairsAndRamps.Count; i++)
        {
            InterpretedFeature sr = stairsAndRamps[i];
            if (BoxesOverlapExpanded(piece.BoundsMin, piece.BoundsMax, sr.BoundsMin, sr.BoundsMax, 8f))
            {
                reason = $"overlaps {sr.Kind.ToString().ToLowerInvariant()} '{sr.TargetKey}'.";
                return true;
            }
        }

        // Pieces inside a dedicated Alcove feature/room are permitted as tucked recess props.
        if (room is not null && room.Role == RoomRole.Alcove)
        {
            reason = string.Empty;
            return false;
        }
        if (alcovesByRoom.TryGetValue(piece.RoomId, out List<InterpretedFeature>? alcoves))
        {
            Vector3 center = (piece.BoundsMin + piece.BoundsMax) * 0.5f;
            for (int i = 0; i < alcoves.Count; i++)
            {
                if (PointInsideBox(center, alcoves[i].BoundsMin, alcoves[i].BoundsMax))
                {
                    reason = string.Empty;
                    return false;
                }
            }
        }

        // Reject heavy solid props in narrow corridors where remaining clear lane would dip below MinWalkableLaneWidth.
        if (room is not null)
        {
            float propX = piece.BoundsMax.X - piece.BoundsMin.X;
            float propY = piece.BoundsMax.Y - piece.BoundsMin.Y;
            float narrowRoomSpan = MathF.Min(room.Size.X, room.Size.Y);
            float propFootprint = MathF.Max(propX, propY);
            if (room.Role == RoomRole.Corridor && (narrowRoomSpan - propFootprint) < cfg.MinWalkableLaneWidth * 2f)
            {
                reason = $"pinches corridor '{room.Name}' below safe walkable lane width.";
                return true;
            }
            if ((narrowRoomSpan - propFootprint) < cfg.MinWalkableLaneWidth)
            {
                reason = $"leaves less than {cfg.MinWalkableLaneWidth:0}u clear walkable lane.";
                return true;
            }
        }

        // Probe playable-air voxel cells overlapped by this prop's footprint: heavy solid props must stay tucked
        // against a wall/recess (low WallDistance) and never sit out in open walkable traffic lanes.
        PlayableAirVoxelGrid grid = map.Voxels;
        float step = MathF.Max(8f, grid.CellSize);
        float probeZ = piece.BoundsMin.Z + MathF.Min(24f, MathF.Max(8f, (piece.BoundsMax.Z - piece.BoundsMin.Z) * 0.5f));
        float maxWallDist = 0f;
        int playableHits = 0;
        int openLaneHits = 0;

        for (float x = piece.BoundsMin.X + 2f; x <= piece.BoundsMax.X - 2f; x += step)
        {
            for (float y = piece.BoundsMin.Y + 2f; y <= piece.BoundsMax.Y - 2f; y += step)
            {
                if (grid.TryGetCell(new Vector3(x, y, probeZ), out PlayableAirCell cell))
                {
                    playableHits++;
                    if (cell.WallDistance > maxWallDist)
                        maxWallDist = cell.WallDistance;
                    if (cell.WallDistance >= 24f)
                        openLaneHits++;
                }
            }
        }

        // Also probe the exact center of the piece footprint.
        Vector3 mid = new((piece.BoundsMin.X + piece.BoundsMax.X) * 0.5f,
            (piece.BoundsMin.Y + piece.BoundsMax.Y) * 0.5f, probeZ);
        if (grid.TryGetCell(mid, out PlayableAirCell midCell))
        {
            playableHits++;
            if (midCell.WallDistance > maxWallDist)
                maxWallDist = midCell.WallDistance;
            if (midCell.WallDistance >= 24f)
                openLaneHits++;
        }

        if (openLaneHits > 0 || maxWallDist >= 24f)
        {
            reason = $"sits in open playable lane (wall distance {maxWallDist:0.#}u >= 24u).";
            return true;
        }

        // Verify the prop does not bridge across a narrow choke between two opposing solid walls.
        if (playableHits > 0)
        {
            VoxelCoord cMid = grid.WorldToVoxel(mid);
            int passableSideX = (grid.IsPlayableAir(cMid + new VoxelCoord(2, 0, 0)) ? 1 : 0)
                              + (grid.IsPlayableAir(cMid + new VoxelCoord(-2, 0, 0)) ? 1 : 0);
            int passableSideY = (grid.IsPlayableAir(cMid + new VoxelCoord(0, 2, 0)) ? 1 : 0)
                              + (grid.IsPlayableAir(cMid + new VoxelCoord(0, -2, 0)) ? 1 : 0);
            if (passableSideX == 0 && passableSideY == 0)
            {
                reason = "blocks a narrow playable passage.";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    private static void TranslatePieceZ(DecorSolvedPiece piece, float dz)
    {
        DecorMeshData mesh = piece.Mesh;
        var offset = new Vector3(0f, 0f, dz);
        for (int i = 0; i < mesh.Vertices.Count; i++)
            mesh.Vertices[i] += offset;
        mesh.RecalculateBounds();
        piece.AnchorPos += offset;
        piece.BoundsMin = mesh.BoundsMin;
        piece.BoundsMax = mesh.BoundsMax;
        if (piece.EmitsLight)
            piece.LightPos += offset;
    }

    private static void CompressPieceVerticalRange(DecorSolvedPiece piece, float targetMinZ, float targetMaxZ)
    {
        DecorMeshData mesh = piece.Mesh;
        float curMin = mesh.BoundsMin.Z;
        float curMax = mesh.BoundsMax.Z;
        float curSpan = MathF.Max(1e-3f, curMax - curMin);
        float newSpan = MathF.Max(2f, targetMaxZ - targetMinZ);
        float scaleZ = newSpan / curSpan;
        float invScaleZ = 1f / scaleZ;

        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            Vector3 v = mesh.Vertices[i];
            float t = (v.Z - curMin) / curSpan;
            mesh.Vertices[i] = new Vector3(v.X, v.Y, targetMinZ + t * newSpan);

            Vector3 n = mesh.Normals[i];
            mesh.Normals[i] = DecorKitGeometry.SafeNormalize(new Vector3(n.X, n.Y, n.Z * invScaleZ), n);
        }

        bool rooted = DecorKitGeometry.IsOrganicProp(piece.ProfileOrModuleId);
        if (rooted)
        {
            // A smooth leaf normal can cross the tangent plane when a folded
            // blade is compressed in Z. Split only the affected triangle so
            // correcting its shading leaves its neighbours' shared normals intact.
            for (int i = 0; i < mesh.Indices.Count; i += 3)
            {
                int a = mesh.Indices[i], b = mesh.Indices[i+1], c = mesh.Indices[i+2];
                var face = Vector3.Cross(mesh.Vertices[c]-mesh.Vertices[a], mesh.Vertices[b]-mesh.Vertices[a]);
                var shade = mesh.Normals[a] + mesh.Normals[b] + mesh.Normals[c];
                if (Vector3.Dot(face,shade) > 0) continue;
                var n = DecorKitGeometry.SafeNormalize(face, mesh.Normals[a]);
                for (int j = i; j < i + 3; j++)
                {
                    int src = mesh.Indices[j];
                    mesh.Indices[j] = mesh.Vertices.Count;
                    mesh.Vertices.Add(mesh.Vertices[src]);
                    mesh.Normals.Add(n);
                    mesh.Colors.Add(mesh.Colors[src]);
                    mesh.Uvs.Add(mesh.Uvs[src]);
                }
            }
        }
        mesh.RecalculateBounds();
        piece.BoundsMin = mesh.BoundsMin;
        piece.BoundsMax = mesh.BoundsMax;
        if (!rooted)
            piece.AnchorPos = new Vector3(piece.AnchorPos.X, piece.AnchorPos.Y, Math.Clamp(piece.AnchorPos.Z, targetMinZ, targetMaxZ));
        if (piece.EmitsLight)
            piece.LightPos = new Vector3(piece.LightPos.X, piece.LightPos.Y, Math.Clamp(piece.LightPos.Z, targetMinZ, targetMaxZ));
    }

    private static void ScalePieceAroundAnchor(DecorSolvedPiece piece, float scale)
    {
        DecorMeshData mesh = piece.Mesh;
        Vector3 anchor = piece.AnchorPos;
        for (int i = 0; i < mesh.Vertices.Count; i++)
            mesh.Vertices[i] = anchor + (mesh.Vertices[i] - anchor) * scale;
        mesh.RecalculateBounds();
        piece.BoundsMin = mesh.BoundsMin;
        piece.BoundsMax = mesh.BoundsMax;
    }

    private static float EvaluateRoomMinLuminance(
        InterpretedRoom room,
        DecorVariantSpec variant,
        IReadOnlyList<DecorSolvedLight> lights,
        Dictionary<int, List<(Vector3 Origin, float Intensity)>> authoredLightsByRoom)
    {
        float brightness = Math.Clamp(variant.Brightness, 0.05f, 3f);
        float ambientLuma = MathF.Max(0f, Vector3.Dot(variant.AmbientColor, Rec709Luma)) * brightness;
        float sunLuma = MathF.Max(0f, Vector3.Dot(variant.SunColor, Rec709Luma))
            * Math.Clamp(room.SkyExposureFraction, 0f, 1f) * 0.45f * brightness;

        float baseLuma = ambientLuma + sunLuma;

        // Sample room center and up to 4 inset interior points to detect dark corners as well as dark centers.
        float insetX = MathF.Min(40f, room.Size.X * 0.25f);
        float insetY = MathF.Min(40f, room.Size.Y * 0.25f);
        float sampleZ = room.FloorZ + MathF.Min(48f, room.AverageHeight * 0.5f);

        Span<Vector3> probes =
        [
            new Vector3(room.Center.X, room.Center.Y, sampleZ),
            new Vector3(room.BoundsMin.X + insetX, room.BoundsMin.Y + insetY, sampleZ),
            new Vector3(room.BoundsMax.X - insetX, room.BoundsMin.Y + insetY, sampleZ),
            new Vector3(room.BoundsMin.X + insetX, room.BoundsMax.Y - insetY, sampleZ),
            new Vector3(room.BoundsMax.X - insetX, room.BoundsMax.Y - insetY, sampleZ),
        ];

        authoredLightsByRoom.TryGetValue(room.Id, out List<(Vector3 Origin, float Intensity)>? authored);

        float worstLuma = float.MaxValue;
        for (int p = 0; p < probes.Length; p++)
        {
            Vector3 pos = probes[p];
            float direct = 0f;

            for (int i = 0; i < lights.Count; i++)
            {
                DecorSolvedLight l = lights[i];
                if (l.Intensity <= 0f || l.Radius <= 1f)
                    continue;
                if (l.RoomId != room.Id && !room.AdjacentRoomIds.Contains(l.RoomId))
                    continue;

                float dist = Vector3.Distance(pos, l.Position);
                if (dist >= l.Radius)
                    continue;
                float atten = 1f - (dist / l.Radius);
                atten *= atten;
                float luma = MathF.Max(0f, Vector3.Dot(l.Color, Rec709Luma));
                float roomFactor = l.RoomId == room.Id ? 1f : 0.45f;
                direct += luma * l.Intensity * atten * 0.42f * roomFactor;
            }

            if (authored is not null)
            {
                for (int i = 0; i < authored.Count; i++)
                {
                    (Vector3 lOrigin, float strength) = authored[i];
                    float rad = MathF.Max(160f, strength * 1.4f);
                    float dist = Vector3.Distance(pos, lOrigin);
                    if (dist >= rad)
                        continue;
                    float atten = 1f - (dist / rad);
                    atten *= atten;
                    direct += Math.Clamp(strength / 250f, 0.3f, 2.5f) * atten * 0.40f;
                }
            }

            float total = baseLuma + direct;
            if (total < worstLuma)
                worstLuma = total;
        }

        return worstLuma == float.MaxValue ? baseLuma : worstLuma;
    }

    private static float ReadAuthoredLightStrength(VmapDocument? doc, int entityId)
    {
        if (doc is null)
            return 300f;
        VmapEntity? ent = doc.FindEntity(entityId);
        if (ent is null)
            return 300f;
        if (ent.Fields.TryGetValue("light", out string? raw)
            && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            && float.IsFinite(parsed) && parsed > 0f)
        {
            return parsed;
        }
        return 300f;
    }

    private static bool VerifyPostRemediation(
        InterpretedMap map,
        List<DecorSolvedPiece> pieces,
        List<DecorSolvedLight> lights,
        List<InterpretedFeature> doorways,
        DecorVariantSpec effectiveVariant,
        Dictionary<int, List<(Vector3 Origin, float Intensity)>> authoredLightsByRoom,
        DecorFairnessSettings cfg,
        int? onlyRoomId,
        List<DecorFairnessFinding> findings)
    {
        bool passed = true;

        for (int i = 0; i < pieces.Count; i++)
        {
            DecorSolvedPiece p = pieces[i];
            if (onlyRoomId.HasValue && p.RoomId != onlyRoomId.Value)
                continue;
            if (ViolatesAnyDoorway(p, doorways, out InterpretedFeature? door))
            {
                passed = false;
                findings.Add(new DecorFairnessFinding(
                    DecorFairnessRuleKind.DoorwayClearance,
                    DecorFairnessAction.Warning,
                    p.PieceId,
                    p.RoomId,
                    p.AnchorPos,
                    $"Unresolved doorway intrusion into '{door!.TargetKey}'."));
            }
        }

        for (int i = 0; i < map.Rooms.Count; i++)
        {
            InterpretedRoom r = map.Rooms[i];
            if (r.Ignored || r.VoxelCount <= 0)
                continue;
            if (onlyRoomId.HasValue && r.Id != onlyRoomId.Value)
                continue;
            float luma = EvaluateRoomMinLuminance(r, effectiveVariant, lights, authoredLightsByRoom);
            if (luma + 1e-3f < cfg.MinRoomLuminance)
            {
                passed = false;
                findings.Add(new DecorFairnessFinding(
                    DecorFairnessRuleKind.MinimumRoomBrightness,
                    DecorFairnessAction.Warning,
                    $"room:{r.Id}",
                    r.Id,
                    r.Center,
                    $"Room '{r.Name}' remains below minimum brightness ({luma:0.00} < {cfg.MinRoomLuminance:0.00})."));
            }
        }

        return passed;
    }

    private static void AddToBucket(Dictionary<int, List<InterpretedFeature>> map, int roomId, InterpretedFeature f)
    {
        if (!map.TryGetValue(roomId, out List<InterpretedFeature>? list))
        {
            list = new List<InterpretedFeature>();
            map[roomId] = list;
        }
        list.Add(f);
    }

    private static InterpretedFeature? FindPillar(
        Dictionary<int, List<InterpretedFeature>> byRoom,
        DecorSolvedPiece piece)
    {
        if (!byRoom.TryGetValue(piece.RoomId, out List<InterpretedFeature>? list) || list.Count == 0)
            return null;
        // The closest centre to a tall column's base can belong to an adjacent short block.
        if (DecorPieceAnchorId.TryParse(piece.PieceId, out var anchor))
            foreach (var candidate in list)
                if (candidate.Id == anchor.AnchorIndex) return candidate;
        Vector3 pos = piece.AnchorPos;
        InterpretedFeature best = list[0];
        float bestD2 = Vector3.DistanceSquared(best.Center, pos);
        for (int i = 1; i < list.Count; i++)
        {
            float d2 = Vector3.DistanceSquared(list[i].Center, pos);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = list[i];
            }
        }
        return best;
    }

    private static bool BoxesOverlapExpanded(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax, float pad)
        => aMax.X >= bMin.X - pad && aMin.X <= bMax.X + pad
        && aMax.Y >= bMin.Y - pad && aMin.Y <= bMax.Y + pad
        && aMax.Z >= bMin.Z - pad && aMin.Z <= bMax.Z + pad;

    private static bool PointInsideBox(Vector3 p, Vector3 lo, Vector3 hi)
        => p.X >= lo.X && p.X <= hi.X
        && p.Y >= lo.Y && p.Y <= hi.Y
        && p.Z >= lo.Z && p.Z <= hi.Z;
}
