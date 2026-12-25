using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One persistent user correction to the D9 map interpretation stored in a <c>.vmap</c> file
/// (backlog D9 / D10, overhaul plan §11.1 &amp; §11.7).
///
/// Keyed by a stable semantic <see cref="TargetKey"/> (e.g. <c>"room:1"</c>, <c>"feature:pillar:2"</c>,
/// <c>"feature:window:1"</c>, <c>"brush:42"</c>) so corrections re-apply across map reloads and re-reads.
/// </summary>
public sealed class DecorCorrection
{
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>Optional architectural class override (e.g. <c>"Pillar"</c>, <c>"Cover"</c>, <c>"Doorway"</c>, <c>"Window"</c>).</summary>
    public string OverrideClass { get; set; } = string.Empty;

    /// <summary>Optional user-assigned display name for a room (e.g. <c>"Main Nave"</c>).</summary>
    public string RoomName { get; set; } = string.Empty;

    /// <summary>Optional room-role override (e.g. <c>"Arena"</c>, <c>"Hall"</c>, <c>"Corridor"</c>, <c>"Courtyard"</c>).</summary>
    public string RoomRole { get; set; } = string.Empty;

    /// <summary>When true, procedural decoration skips this target.</summary>
    public bool Ignore { get; set; }

    public DecorCorrection Clone() => new()
    {
        TargetKey = TargetKey,
        OverrideClass = OverrideClass,
        RoomName = RoomName,
        RoomRole = RoomRole,
        Ignore = Ignore,
    };

    public bool ContentEquals(DecorCorrection? other)
    {
        if (other is null)
            return false;
        return string.Equals(TargetKey, other.TargetKey, StringComparison.Ordinal)
            && string.Equals(OverrideClass, other.OverrideClass, StringComparison.Ordinal)
            && string.Equals(RoomName, other.RoomName, StringComparison.Ordinal)
            && string.Equals(RoomRole, other.RoomRole, StringComparison.Ordinal)
            && Ignore == other.Ignore;
    }
}

/// <summary>
/// Per-room decoration recipe override (backlog D13 / D16, plan §11.3).
/// Any null property inherits from the map-wide <see cref="DecorRecipeState"/>.
/// </summary>
public sealed class DecorRoomOverride
{
    public string RoomKey { get; set; } = string.Empty;
    public string? ThemeId { get; set; }
    public string? VariantId { get; set; }
    public int? Seed { get; set; }
    public float? Detail { get; set; }
    public float? Wear { get; set; }
    public float? Clutter { get; set; }
    public float? Greenery { get; set; }
    public float? LightWarmth { get; set; }
    public float? Brightness { get; set; }

    /// <summary>Decoration layer names hidden for this room (e.g. <c>"props"</c>, <c>"lights"</c>, <c>"trim"</c>).</summary>
    public List<string> HiddenLayers { get; } = new();

    public bool IsDefault =>
        ThemeId is null && VariantId is null && Seed is null
        && Detail is null && Wear is null && Clutter is null
        && Greenery is null && LightWarmth is null && Brightness is null
        && HiddenLayers.Count == 0;

    public DecorRoomOverride Clone()
    {
        var copy = new DecorRoomOverride
        {
            RoomKey = RoomKey,
            ThemeId = ThemeId,
            VariantId = VariantId,
            Seed = Seed,
            Detail = Detail,
            Wear = Wear,
            Clutter = Clutter,
            Greenery = Greenery,
            LightWarmth = LightWarmth,
            Brightness = Brightness,
        };
        copy.HiddenLayers.AddRange(HiddenLayers);
        return copy;
    }

    public bool ContentEquals(DecorRoomOverride? other)
    {
        if (other is null)
            return false;
        if (!string.Equals(RoomKey, other.RoomKey, StringComparison.Ordinal)
            || !string.Equals(ThemeId, other.ThemeId, StringComparison.Ordinal)
            || !string.Equals(VariantId, other.VariantId, StringComparison.Ordinal)
            || Seed != other.Seed
            || !NullableFloatEquals(Detail, other.Detail)
            || !NullableFloatEquals(Wear, other.Wear)
            || !NullableFloatEquals(Clutter, other.Clutter)
            || !NullableFloatEquals(Greenery, other.Greenery)
            || !NullableFloatEquals(LightWarmth, other.LightWarmth)
            || !NullableFloatEquals(Brightness, other.Brightness)
            || HiddenLayers.Count != other.HiddenLayers.Count)
            return false;

        if (HiddenLayers.Count != other.HiddenLayers.Count)
            return false;
        if (HiddenLayers.Count > 0)
        {
            var a = HiddenLayers.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            var b = other.HiddenLayers.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < a.Length; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                    return false;
        }
        return true;
    }

    internal static bool NullableFloatEquals(float? a, float? b)
    {
        if (a.HasValue != b.HasValue)
            return false;
        if (!a.HasValue)
            return true;
        return FloatEquals(a.Value, b!.Value);
    }

    internal static bool FloatEquals(float a, float b)
        => BitConverter.SingleToInt32Bits(a == 0f ? 0f : a) == BitConverter.SingleToInt32Bits(b == 0f ? 0f : b);
}

/// <summary>
/// Per-piece pin, swap, nudge, remove, or light tweak stored against a piece's permanent anchor-derived
/// <see cref="PieceId"/> (backlog D13 / D16, plan §11.3).
/// </summary>
public sealed class DecorPieceOverride
{
    public string PieceId { get; set; } = string.Empty;
    public bool Pinned { get; set; }
    public bool Removed
    {
        get => _removed;
        set
        {
            _removed = value;
            if (!value) BecameBrushes = false;
        }
    }
    private bool _removed;

    /// <summary>
    /// Removed because brushes of the map took its place (<see cref="FreezeDecorPieceOp"/>). Its neighbours keep the
    /// gap for it, and bringing back removed pieces leaves it out.
    /// </summary>
    public bool BecameBrushes { get; private set; }

    /// <summary>Takes the piece out for good, in favour of brushes in the same place.</summary>
    public void LeaveToBrushes()
    {
        Removed = BecameBrushes = true;
        Pinned = false;
    }

    /// <summary><see cref="Removed"/> and <see cref="BecameBrushes"/> as one number, for files and messages.</summary>
    public int RemovedCode
    {
        get => BecameBrushes ? 2 : Removed ? 1 : 0;
        set
        {
            Removed = value != 0;
            BecameBrushes = value == 2;
        }
    }
    public string SwapModuleOrPropId { get; set; } = string.Empty;
    public Vector3 NudgeOffset { get; set; }

    /// <summary>Turn in degrees: around the surface normal on a wall, around the vertical on a floor or ceiling.</summary>
    public float YawOffsetDeg { get; set; }
    public float? LightIntensityOverride { get; set; }

    /// <summary>Where a person put the piece. Null leaves it where the generator put it.</summary>
    public Vector3? MovedTo { get; set; }

    /// <summary>Outward normal of the surface at <see cref="MovedTo"/>.</summary>
    public Vector3 MovedNormal { get; set; }

    /// <summary>Uniform size relative to the generated piece.</summary>
    public float Scale { get; set; } = 1f;

    /// <summary>True when the piece keeps its shape but stands elsewhere, turned or resized.</summary>
    public bool IsPlacedByHand =>
        MovedTo is not null || Scale != 1f || NudgeOffset != Vector3.Zero || YawOffsetDeg != 0f;

    public bool IsDefault =>
        !Pinned && !Removed && SwapModuleOrPropId.Length == 0
        && !IsPlacedByHand && LightIntensityOverride is null;

    public DecorPieceOverride Clone() => new()
    {
        PieceId = PieceId,
        Pinned = Pinned,
        RemovedCode = RemovedCode,
        SwapModuleOrPropId = SwapModuleOrPropId,
        NudgeOffset = NudgeOffset,
        YawOffsetDeg = YawOffsetDeg,
        LightIntensityOverride = LightIntensityOverride,
        MovedTo = MovedTo,
        MovedNormal = MovedNormal,
        Scale = Scale,
    };

    public bool ContentEquals(DecorPieceOverride? other)
    {
        if (other is null)
            return false;
        return string.Equals(PieceId, other.PieceId, StringComparison.Ordinal)
            && Pinned == other.Pinned
            && RemovedCode == other.RemovedCode
            && string.Equals(SwapModuleOrPropId, other.SwapModuleOrPropId, StringComparison.Ordinal)
            && DecorRoomOverride.FloatEquals(NudgeOffset.X, other.NudgeOffset.X)
            && DecorRoomOverride.FloatEquals(NudgeOffset.Y, other.NudgeOffset.Y)
            && DecorRoomOverride.FloatEquals(NudgeOffset.Z, other.NudgeOffset.Z)
            && DecorRoomOverride.FloatEquals(YawOffsetDeg, other.YawOffsetDeg)
            && DecorRoomOverride.NullableFloatEquals(LightIntensityOverride, other.LightIntensityOverride)
            && MovedTo == other.MovedTo
            && MovedNormal == other.MovedNormal
            && DecorRoomOverride.FloatEquals(Scale, other.Scale);
    }
}

/// <summary>
/// One decoration a person added by hand. It belongs to no generated anchor, so seeds, dials and style switches
/// leave it where it is; the style in force only decides its material.
/// </summary>
public sealed class DecorPlacedPiece
{
    /// <summary>Prefix of every <see cref="Id"/>, which generated piece ids never use.</summary>
    public const string IdPrefix = "hand:";

    public string Id { get; set; } = string.Empty;

    /// <summary>Kit prop id, such as <c>hanging_vines</c>.</summary>
    public string KitId { get; set; } = string.Empty;
    public Vector3 Position { get; set; }

    /// <summary>Outward normal of the surface it sits on.</summary>
    public Vector3 Normal { get; set; } = Vector3.UnitZ;

    /// <summary>Turn in degrees: around the surface normal on a wall, around the vertical on a floor or ceiling.</summary>
    public float YawDeg { get; set; }
    public float Scale { get; set; } = 1f;

    /// <summary>Chooses the individual shape: another seed grows another vine.</summary>
    public int Seed { get; set; }

    /// <summary>Brightness of a lamp. Null takes the one the style gives it.</summary>
    public float? LightIntensity { get; set; }

    public static bool IsPlacedId(string? pieceId)
        => pieceId is not null && pieceId.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);

    public DecorPlacedPiece Clone() => (DecorPlacedPiece)MemberwiseClone();

    public bool ContentEquals(DecorPlacedPiece? other)
        => other is not null
            && string.Equals(Id, other.Id, StringComparison.Ordinal)
            && string.Equals(KitId, other.KitId, StringComparison.Ordinal)
            && Position == other.Position
            && Normal == other.Normal
            && DecorRoomOverride.FloatEquals(YawDeg, other.YawDeg)
            && DecorRoomOverride.FloatEquals(Scale, other.Scale)
            && Seed == other.Seed
            && DecorRoomOverride.NullableFloatEquals(LightIntensity, other.LightIntensity);
}

/// <summary>
/// One painted weathering/overgrowth/clear mask brush stroke stored non-destructively in the decoration recipe
/// (backlog D3 / D13 / D16, plan §11.3).
/// </summary>
public sealed class DecorPaintedMaskChannel
{
    /// <summary>Target identifier (e.g. <c>"world"</c>, <c>"room:1"</c>, or <c>"face:12:3"</c>).</summary>
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>Mask channel name (<c>"dirt"</c>, <c>"wear"</c>, <c>"damp"</c>, <c>"greenery"</c>, or <c>"clear"</c>).</summary>
    public string Channel { get; set; } = string.Empty;

    /// <summary>World-space centre of the painted mask influence in Quake units.</summary>
    public Vector3 Center { get; set; }

    /// <summary>Influence radius in Quake units.</summary>
    public float Radius { get; set; } = 64f;

    /// <summary>Signed weight delta in <c>[-1, +1]</c> (positive paints, negative erases).</summary>
    public float Strength { get; set; } = 0.5f;

    public DecorPaintedMaskChannel Clone() => new()
    {
        TargetKey = TargetKey,
        Channel = Channel,
        Center = Center,
        Radius = Radius,
        Strength = Strength,
    };

    public bool ContentEquals(DecorPaintedMaskChannel? other)
    {
        if (other is null)
            return false;
        return string.Equals(TargetKey, other.TargetKey, StringComparison.Ordinal)
            && string.Equals(Channel, other.Channel, StringComparison.Ordinal)
            && DecorRoomOverride.FloatEquals(Center.X, other.Center.X)
            && DecorRoomOverride.FloatEquals(Center.Y, other.Center.Y)
            && DecorRoomOverride.FloatEquals(Center.Z, other.Center.Z)
            && DecorRoomOverride.FloatEquals(Radius, other.Radius)
            && DecorRoomOverride.FloatEquals(Strength, other.Strength);
    }
}

/// <summary>
/// What decides which district of a theme each room of a map belongs to. The names are saved in map files.
/// </summary>
public enum DecorDistrictMode
{
    /// <summary>By side on a map with teams, by area on any other.</summary>
    Auto,
    /// <summary>Rooms that open into each other form an area, and doors part them.</summary>
    Area,
    /// <summary>Every room for itself, unlike the one next door.</summary>
    Room,
    /// <summary>By the level of the floor: cellars, main floor, upper decks.</summary>
    Floor,
    /// <summary>By the height of the ceiling: low passages, rooms, halls.</summary>
    Ceiling,
    /// <summary>By the corner of the map a room lies in.</summary>
    Quadrant,
    /// <summary>Both bases alike, the middle of the map apart from them.</summary>
    Side,
    /// <summary>The first district everywhere.</summary>
    Single,
}


/// <summary>
/// Complete procedural decoration recipe persisted inside a <c>.vmap</c> file (plan §11.2, §11.3, §11.7).
/// Consumed directly by the D13 solver and D15/D16 UI panels.
/// </summary>
public sealed class DecorRecipeState
{
    public const int DefaultSeed = 1;
    public const float DefaultDetail = 0.5f;
    public const float DefaultWear = 0.35f;
    public const float DefaultClutter = 0.35f;
    public const float DefaultGreenery = 0.25f;
    public const float DefaultLightWarmth = 0f;
    public const float DefaultBrightness = 1f;
    public const bool DefaultKeepItems = true;
    public const bool DefaultKeepCustomTextures = false;
    public const bool DefaultKeepCustomLights = false;
    public const float DefaultTeamColours = 0.6f;

    public string ThemeId { get; set; } = string.Empty;
    public string VariantId { get; set; } = string.Empty;
    public int Seed { get; set; } = DefaultSeed;
    public float Detail { get; set; } = DefaultDetail;
    public float Wear { get; set; } = DefaultWear;
    public float Clutter { get; set; } = DefaultClutter;
    public float Greenery { get; set; } = DefaultGreenery;
    public float LightWarmth { get; set; } = DefaultLightWarmth;
    public float Brightness { get; set; } = DefaultBrightness;
    public bool KeepItems { get; set; } = DefaultKeepItems;
    public bool KeepCustomTextures { get; set; } = DefaultKeepCustomTextures;
    public bool KeepCustomLights { get; set; } = DefaultKeepCustomLights;
    /// <summary>What decides which district of the theme a room belongs to.</summary>
    public DecorDistrictMode Districts { get; set; }
    /// <summary>How strongly the sides of a team map wear the colours of their team, 0 to 1. Maps without teams ignore it.</summary>
    public float TeamColours { get; set; } = DefaultTeamColours;

    public List<DecorRoomOverride> RoomOverrides { get; } = new();
    public List<DecorPieceOverride> PieceOverrides { get; } = new();
    public List<DecorPaintedMaskChannel> PaintedMasks { get; } = new();

    /// <summary>Decorations added by hand, in the order they were added.</summary>
    public List<DecorPlacedPiece> PlacedPieces { get; } = new();

    /// <summary>True when every field is at its factory default and all override lists are empty.</summary>
    public bool IsDefault =>
        ThemeId.Length == 0
        && VariantId.Length == 0
        && Seed == DefaultSeed
        && DecorRoomOverride.FloatEquals(Detail, DefaultDetail)
        && DecorRoomOverride.FloatEquals(Wear, DefaultWear)
        && DecorRoomOverride.FloatEquals(Clutter, DefaultClutter)
        && DecorRoomOverride.FloatEquals(Greenery, DefaultGreenery)
        && DecorRoomOverride.FloatEquals(LightWarmth, DefaultLightWarmth)
        && DecorRoomOverride.FloatEquals(Brightness, DefaultBrightness)
        && KeepItems == DefaultKeepItems
        && KeepCustomTextures == DefaultKeepCustomTextures
        && KeepCustomLights == DefaultKeepCustomLights
        && Districts == DecorDistrictMode.Auto
        && DecorRoomOverride.FloatEquals(TeamColours, DefaultTeamColours)
        && RoomOverrides.Count == 0
        && PieceOverrides.Count == 0
        && PaintedMasks.Count == 0
        && PlacedPieces.Count == 0;

    public void ResetToDefaults()
    {
        ThemeId = string.Empty;
        VariantId = string.Empty;
        Seed = DefaultSeed;
        Detail = DefaultDetail;
        Wear = DefaultWear;
        Clutter = DefaultClutter;
        Greenery = DefaultGreenery;
        LightWarmth = DefaultLightWarmth;
        Brightness = DefaultBrightness;
        KeepItems = DefaultKeepItems;
        KeepCustomTextures = DefaultKeepCustomTextures;
        KeepCustomLights = DefaultKeepCustomLights;
        Districts = DecorDistrictMode.Auto;
        TeamColours = DefaultTeamColours;
        RoomOverrides.Clear();
        PieceOverrides.Clear();
        PaintedMasks.Clear();
        PlacedPieces.Clear();
    }

    public DecorRecipeState Clone()
    {
        var copy = new DecorRecipeState
        {
            ThemeId = ThemeId,
            VariantId = VariantId,
            Seed = Seed,
            Detail = Detail,
            Wear = Wear,
            Clutter = Clutter,
            Greenery = Greenery,
            LightWarmth = LightWarmth,
            Brightness = Brightness,
            KeepItems = KeepItems,
            KeepCustomTextures = KeepCustomTextures,
            KeepCustomLights = KeepCustomLights,
            Districts = Districts,
            TeamColours = TeamColours,
        };
        for (int i = 0; i < RoomOverrides.Count; i++)
            copy.RoomOverrides.Add(RoomOverrides[i].Clone());
        for (int i = 0; i < PieceOverrides.Count; i++)
            copy.PieceOverrides.Add(PieceOverrides[i].Clone());
        for (int i = 0; i < PaintedMasks.Count; i++)
            copy.PaintedMasks.Add(PaintedMasks[i].Clone());
        for (int i = 0; i < PlacedPieces.Count; i++)
            copy.PlacedPieces.Add(PlacedPieces[i].Clone());
        return copy;
    }

    public void CopyFrom(DecorRecipeState source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThemeId = source.ThemeId ?? string.Empty;
        VariantId = source.VariantId ?? string.Empty;
        Seed = source.Seed;
        Detail = source.Detail;
        Wear = source.Wear;
        Clutter = source.Clutter;
        Greenery = source.Greenery;
        LightWarmth = source.LightWarmth;
        Brightness = source.Brightness;
        KeepItems = source.KeepItems;
        KeepCustomTextures = source.KeepCustomTextures;
        KeepCustomLights = source.KeepCustomLights;
        Districts = source.Districts;
        TeamColours = source.TeamColours;

        RoomOverrides.Clear();
        for (int i = 0; i < source.RoomOverrides.Count; i++)
            RoomOverrides.Add(source.RoomOverrides[i].Clone());
        PieceOverrides.Clear();
        for (int i = 0; i < source.PieceOverrides.Count; i++)
            PieceOverrides.Add(source.PieceOverrides[i].Clone());
        PaintedMasks.Clear();
        for (int i = 0; i < source.PaintedMasks.Count; i++)
            PaintedMasks.Add(source.PaintedMasks[i].Clone());
        PlacedPieces.Clear();
        for (int i = 0; i < source.PlacedPieces.Count; i++)
            PlacedPieces.Add(source.PlacedPieces[i].Clone());
    }

    public bool ContentEquals(DecorRecipeState? other)
    {
        if (other is null)
            return false;
        if (!string.Equals(ThemeId, other.ThemeId, StringComparison.Ordinal)
            || !string.Equals(VariantId, other.VariantId, StringComparison.Ordinal)
            || Seed != other.Seed
            || !DecorRoomOverride.FloatEquals(Detail, other.Detail)
            || !DecorRoomOverride.FloatEquals(Wear, other.Wear)
            || !DecorRoomOverride.FloatEquals(Clutter, other.Clutter)
            || !DecorRoomOverride.FloatEquals(Greenery, other.Greenery)
            || !DecorRoomOverride.FloatEquals(LightWarmth, other.LightWarmth)
            || !DecorRoomOverride.FloatEquals(Brightness, other.Brightness)
            || KeepItems != other.KeepItems
            || KeepCustomTextures != other.KeepCustomTextures
            || KeepCustomLights != other.KeepCustomLights
            || Districts != other.Districts
            || !DecorRoomOverride.FloatEquals(TeamColours, other.TeamColours)
            || RoomOverrides.Count != other.RoomOverrides.Count
            || PieceOverrides.Count != other.PieceOverrides.Count
            || PaintedMasks.Count != other.PaintedMasks.Count
            || PlacedPieces.Count != other.PlacedPieces.Count)
            return false;

        if (RoomOverrides.Count > 0)
        {
            var aRooms = RoomOverrides.OrderBy(static x => x.RoomKey, StringComparer.Ordinal).ToArray();
            var bRooms = other.RoomOverrides.OrderBy(static x => x.RoomKey, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < aRooms.Length; i++)
                if (!aRooms[i].ContentEquals(bRooms[i]))
                    return false;
        }
        if (PieceOverrides.Count > 0)
        {
            var aPieces = PieceOverrides.OrderBy(static x => x.PieceId, StringComparer.Ordinal).ToArray();
            var bPieces = other.PieceOverrides.OrderBy(static x => x.PieceId, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < aPieces.Length; i++)
                if (!aPieces[i].ContentEquals(bPieces[i]))
                    return false;
        }
        for (int i = 0; i < PaintedMasks.Count; i++)
            if (!PaintedMasks[i].ContentEquals(other.PaintedMasks[i]))
                return false;
        for (int i = 0; i < PlacedPieces.Count; i++)
            if (!PlacedPieces[i].ContentEquals(other.PlacedPieces[i]))
                return false;
        return true;
    }
}

/// <summary>
/// Document-level procedural decoration state attached to <see cref="VmapDocument.Decor"/> (backlog D9 &amp; D13).
/// Omitted completely from <see cref="VmapText"/> output when <see cref="IsEmpty"/> is true so plain maps
/// serialize with zero byte diff.
/// </summary>
public sealed class VmapDecorState
{
    public DecorRecipeState Recipe { get; set; } = new();

    public List<DecorCorrection> Corrections { get; } = new();

    /// <summary>Monotonic counter incremented whenever decoration state mutates.</summary>
    public uint DecorVersion { get; private set; }

    /// <summary>True when no recipe settings, overrides, masks, or map-reading corrections are stored.</summary>
    public bool IsEmpty => Corrections.Count == 0 && Recipe.IsDefault;

    /// <summary>
    /// True when this document stores a non-empty decoration recipe theme id (regardless of whether the id is
    /// <c>"none"</c>; see <c>DecorRuntimePolicy.ShouldRenderDecoration</c> for O5-B runtime gating).
    /// </summary>
    public bool HasActiveRecipe => Recipe is not null && !string.IsNullOrWhiteSpace(Recipe.ThemeId);

    public void BumpDecorVersion() => DecorVersion++;

    public DecorCorrection? FindCorrection(string targetKey)
    {
        if (string.IsNullOrEmpty(targetKey))
            return null;
        for (int i = 0; i < Corrections.Count; i++)
            if (string.Equals(Corrections[i].TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                return Corrections[i];
        return null;
    }

    public DecorRoomOverride? FindRoomOverride(string roomKey)
    {
        if (string.IsNullOrEmpty(roomKey))
            return null;
        for (int i = 0; i < Recipe.RoomOverrides.Count; i++)
            if (string.Equals(Recipe.RoomOverrides[i].RoomKey, roomKey, StringComparison.OrdinalIgnoreCase))
                return Recipe.RoomOverrides[i];
        return null;
    }

    public DecorPieceOverride? FindPieceOverride(string pieceId)
    {
        if (string.IsNullOrEmpty(pieceId))
            return null;
        for (int i = 0; i < Recipe.PieceOverrides.Count; i++)
            if (string.Equals(Recipe.PieceOverrides[i].PieceId, pieceId, StringComparison.OrdinalIgnoreCase))
                return Recipe.PieceOverrides[i];
        return null;
    }

    /// <summary>Insert or replace a correction by <see cref="DecorCorrection.TargetKey"/>. Returns true if state changed.</summary>
    public bool SetCorrection(DecorCorrection correction)
    {
        ArgumentNullException.ThrowIfNull(correction);
        if (string.IsNullOrWhiteSpace(correction.TargetKey))
            return false;

        DecorCorrection normalized = new()
        {
            TargetKey = correction.TargetKey.Trim(),
            OverrideClass = correction.OverrideClass?.Trim() ?? string.Empty,
            RoomName = correction.RoomName?.Trim() ?? string.Empty,
            RoomRole = correction.RoomRole?.Trim() ?? string.Empty,
            Ignore = correction.Ignore,
        };

        for (int i = 0; i < Corrections.Count; i++)
        {
            if (string.Equals(Corrections[i].TargetKey, normalized.TargetKey, StringComparison.OrdinalIgnoreCase))
            {
                if (Corrections[i].ContentEquals(normalized))
                    return false;
                Corrections[i] = normalized;
                BumpDecorVersion();
                return true;
            }
        }

        Corrections.Add(normalized);
        Corrections.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.TargetKey, b.TargetKey));
        BumpDecorVersion();
        return true;
    }

    /// <summary>Remove the correction for <paramref name="targetKey"/> if present. Returns true if removed.</summary>
    public bool RemoveCorrection(string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
            return false;
        string key = targetKey.Trim();
        for (int i = 0; i < Corrections.Count; i++)
        {
            if (string.Equals(Corrections[i].TargetKey, key, StringComparison.OrdinalIgnoreCase))
            {
                Corrections.RemoveAt(i);
                BumpDecorVersion();
                return true;
            }
        }
        return false;
    }

    public void Clear()
    {
        if (IsEmpty)
            return;
        Recipe.ResetToDefaults();
        Corrections.Clear();
        BumpDecorVersion();
    }

    public VmapDecorState Clone()
    {
        var copy = new VmapDecorState
        {
            Recipe = Recipe.Clone(),
        };
        for (int i = 0; i < Corrections.Count; i++)
            copy.Corrections.Add(Corrections[i].Clone());
        return copy;
    }

    public void CopyFrom(VmapDecorState source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Recipe.CopyFrom(source.Recipe);
        Corrections.Clear();
        for (int i = 0; i < source.Corrections.Count; i++)
            Corrections.Add(source.Corrections[i].Clone());
        BumpDecorVersion();
    }

    public bool ContentEquals(VmapDecorState? other)
    {
        if (other is null)
            return false;
        if (!Recipe.ContentEquals(other.Recipe))
            return false;
        if (Corrections.Count != other.Corrections.Count)
            return false;
        if (Corrections.Count > 0)
        {
            var aCorr = Corrections.OrderBy(static x => x.TargetKey, StringComparer.Ordinal).ToArray();
            var bCorr = other.Corrections.OrderBy(static x => x.TargetKey, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < aCorr.Length; i++)
                if (!aCorr[i].ContentEquals(bCorr[i]))
                    return false;
        }
        return true;
    }
}

/// <summary>
/// Before/after snapshot of <see cref="VmapDocument.Decor"/> recorded by an <see cref="IVmapDecorOp"/> so
/// <see cref="VmapEditSession"/> can undo and redo decoration edits without bumping <c>GeometryVersion</c>.
/// </summary>
public sealed class VmapDecorDelta
{
    public VmapDecorDelta(VmapDecorState before, VmapDecorState after)
    {
        Before = (before ?? throw new ArgumentNullException(nameof(before))).Clone();
        After = (after ?? throw new ArgumentNullException(nameof(after))).Clone();
    }

    public VmapDecorState Before { get; }
    public VmapDecorState After { get; }

    public bool IsEmpty => Before.ContentEquals(After);

    public void ApplyUndo(VmapDecorState target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.CopyFrom(Before);
    }

    public void ApplyRedo(VmapDecorState target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.CopyFrom(After);
    }
}

/// <summary>
/// Marker interface for edit ops that mutate <see cref="VmapDocument.Decor"/> so
/// <see cref="VmapEditSession"/> records decoration deltas cleanly without rebuilding world brush geometry.
/// </summary>
public interface IVmapDecorOp : IVmapOp
{
    /// <summary>Decoration state delta captured during the most recent successful <see cref="IVmapOp.Apply"/>.</summary>
    VmapDecorDelta? LastDecorDelta { get; }
}

/// <summary>
/// Undoable op that adds, updates, or removes one <see cref="DecorCorrection"/> in <see cref="VmapDocument.Decor"/>
/// (backlog D9 / D10, wire verb <c>decorcorr</c>).
/// </summary>
public sealed class SetDecorCorrectionOp : IVmapDecorOp
{
    private VmapDecorDelta? _lastDelta;

    public SetDecorCorrectionOp(DecorCorrection correction)
    {
        ArgumentNullException.ThrowIfNull(correction);
        TargetKey = correction.TargetKey?.Trim() ?? string.Empty;
        OverrideClass = correction.OverrideClass?.Trim() ?? string.Empty;
        RoomName = correction.RoomName?.Trim() ?? string.Empty;
        RoomRole = correction.RoomRole?.Trim() ?? string.Empty;
        Ignore = correction.Ignore;
        Remove = false;
    }

    public SetDecorCorrectionOp(
        string targetKey,
        string overrideClass = "",
        string roomName = "",
        string roomRole = "",
        bool ignore = false,
        bool remove = false)
    {
        TargetKey = targetKey?.Trim() ?? string.Empty;
        OverrideClass = overrideClass?.Trim() ?? string.Empty;
        RoomName = roomName?.Trim() ?? string.Empty;
        RoomRole = roomRole?.Trim() ?? string.Empty;
        Ignore = ignore;
        Remove = remove;
    }

    public string TargetKey { get; }
    public string OverrideClass { get; }
    public string RoomName { get; }
    public string RoomRole { get; }
    public bool Ignore { get; }
    public bool Remove { get; }

    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapDecorDelta? LastDecorDelta => _lastDelta;

    public string Describe()
    {
        if (Remove)
            return $"Clear decor correction '{TargetKey}'";
        if (Ignore)
            return $"Ignore '{TargetKey}' in decoration";
        if (RoomName.Length > 0)
            return $"Rename '{TargetKey}' to '{RoomName}'";
        if (OverrideClass.Length > 0)
            return $"Classify '{TargetKey}' as {OverrideClass}";
        if (RoomRole.Length > 0)
            return $"Set '{TargetKey}' role to {RoomRole}";
        return $"Update decor correction '{TargetKey}'";
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(TargetKey))
            return false;

        VmapDecorState before = doc.Decor.Clone();
        bool changed = Remove
            ? doc.Decor.RemoveCorrection(TargetKey)
            : doc.Decor.SetCorrection(new DecorCorrection
            {
                TargetKey = TargetKey,
                OverrideClass = OverrideClass,
                RoomName = RoomName,
                RoomRole = RoomRole,
                Ignore = Ignore,
            });

        if (!changed)
            return false;

        _lastDelta = new VmapDecorDelta(before, doc.Decor.Clone());
        return true;
    }
}

/// <summary>
/// Undoable op that replaces <see cref="VmapDocument.Decor"/> (or its <see cref="VmapDecorState.Recipe"/>
/// alone) atomically in one journal step (backlog D9 / D13 / D15, wire verb <c>decorstate</c>).
/// </summary>
public sealed class SetDecorStateOp : IVmapDecorOp
{
    private readonly VmapDecorState _newState;
    private readonly string _label;
    private VmapDecorDelta? _lastDelta;

    public SetDecorStateOp(VmapDecorState newState, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(newState);
        _newState = newState.Clone();
        _label = string.IsNullOrWhiteSpace(label) ? "Update decoration state" : label.Trim();
    }

    public VmapDecorState NewState => _newState;
    public IReadOnlyList<int> TouchedBrushIds => Array.Empty<int>();
    public VmapDecorDelta? LastDecorDelta => _lastDelta;

    public string Describe() => _label;

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Decor.ContentEquals(_newState))
            return false;

        VmapDecorState before = doc.Decor.Clone();
        doc.Decor.CopyFrom(_newState);
        _lastDelta = new VmapDecorDelta(before, doc.Decor.Clone());
        return true;
    }
}

/// <summary>
/// Turns one decoration into ordinary map objects in a single undoable step: adds the brushes (and a light, when it
/// shone) and takes the piece out of the recipe, so that it is not generated again (wire verb <c>decorfreeze</c>).
/// </summary>
public sealed class FreezeDecorPieceOp : IVmapDecorOp
{
    /// <summary>Field of the light entity that names the decoration it came from.</summary>
    public const string LightSourceField = "_decor_frozen_from";

    public FreezeDecorPieceOp(string pieceId, string kitId, AddObjectsOp objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        PieceId = pieceId?.Trim() ?? string.Empty;
        KitId = kitId?.Trim() ?? string.Empty;
        Objects = objects;
    }

    public string PieceId { get; }
    public string KitId { get; }
    public AddObjectsOp Objects { get; }

    public IReadOnlyList<int> CreatedBrushIds => Objects.CreatedBrushIds;
    public int CreatedLightEntityId => Objects.CreatedEntityIds.Count > 0 ? Objects.CreatedEntityIds[0] : 0;

    // The session finds the new brushes and entities itself.
    public IReadOnlyList<int> TouchedBrushIds => [];
    public VmapDecorDelta? LastDecorDelta { get; private set; }

    public string Describe() => $"Turn decoration '{KitId}' into brushes ({PieceId})";

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (PieceId.Length == 0 || Objects.Brushes.Count == 0)
            return false;

        // Two people can convert the same piece at the same moment. The second one finds it gone.
        DecorRecipeState recipe = doc.Decor.Recipe;
        bool placed = DecorPlacedPiece.IsPlacedId(PieceId);
        DecorPieceOverride? existing = doc.Decor.FindPieceOverride(PieceId);
        if (placed ? !recipe.PlacedPieces.Exists(IsThis) : existing is { Removed: true })
            return false;

        VmapDecorState before = doc.Decor.Clone();
        if (!Objects.Apply(doc))
            return false;

        if (placed)
        {
            recipe.PlacedPieces.RemoveAll(IsThis);
        }
        else
        {
            if (existing is null)
            {
                recipe.PieceOverrides.Add(existing = new DecorPieceOverride { PieceId = PieceId });
                recipe.PieceOverrides.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
            }
            existing.LeaveToBrushes();
        }

        doc.Decor.BumpDecorVersion();
        LastDecorDelta = new VmapDecorDelta(before, doc.Decor.Clone());
        return true;

        bool IsThis(DecorPlacedPiece p) => p.Id.Equals(PieceId, StringComparison.OrdinalIgnoreCase);
    }
}
