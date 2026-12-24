using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Formats;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Origin of a <see cref="DecorSolvedLight"/> emitted during procedural decoration solving.</summary>
public enum DecorLightSourceKind
{
    Fixture = 0,
    StainedGlass = 1,
    FairnessFill = 2,
    /// <summary>The glow of water. It is always baked and never takes the place of a live lamp.</summary>
    Liquid = 3,
}

/// <summary>
/// Deterministic, platform-independent 64-bit FNV-1a hashing and seeded PRNG helpers shared across
/// D13 solving and D14 fairness remediation. Never calls <see cref="string.GetHashCode()"/> or <see cref="Random.Shared"/>.
/// </summary>
internal static class DecorDeterministicHash
{
    public const ulong FnvOffsetBasis64 = 14695981039346656037ul;
    public const ulong FnvPrime64 = 1099511628211ul;

    public static ulong HashString64(string? text, bool ignoreCase = false)
    {
        ulong h = FnvOffsetBasis64;
        if (string.IsNullOrEmpty(text))
            return h;

        for (int i = 0; i < text.Length; i++)
        {
            char c = ignoreCase ? char.ToLowerInvariant(text[i]) : text[i];
            h ^= (byte)(c & 0xFF);
            h *= FnvPrime64;
            h ^= (byte)((c >> 8) & 0xFF);
            h *= FnvPrime64;
        }
        return h;
    }

    public static ulong Combine64(ulong a, ulong b)
    {
        ulong x = unchecked(a ^ (b + 0x9E3779B97F4A7C15ul + (a << 6) + (a >> 2)));
        x ^= x >> 30;
        x = unchecked(x * 0xBF58476D1CE4E5B9ul);
        x ^= x >> 27;
        x = unchecked(x * 0x94D049BB133111EBul);
        return x ^ (x >> 31);
    }

    public static int DerivePieceSeed(int recipeSeed, int roomId, string anchorKey)
    {
        ulong h = Combine64((ulong)(uint)recipeSeed, (ulong)(uint)roomId);
        h = Combine64(h, HashString64(anchorKey, ignoreCase: true));
        return unchecked((int)(h ^ (h >> 32)));
    }

    /// <summary>Deterministic float in <c>[0, 1)</c> from <paramref name="recipeSeed"/>, <paramref name="roomId"/>, and <paramref name="key"/>.</summary>
    public static float UnitFloat(int recipeSeed, int roomId, string key)
    {
        ulong h = Combine64((ulong)(uint)recipeSeed, (ulong)(uint)roomId);
        h = Combine64(h, HashString64(key, ignoreCase: true));
        uint bits = (uint)((h >> 40) & 0xFFFFFFu);
        return bits * (1f / 16777216f);
    }

    public static void WriteInt(BufferedHash hasher, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        hasher.AppendData(b);
    }

    public static void WriteBool(BufferedHash hasher, bool value)
    {
        Span<byte> b = stackalloc byte[1];
        b[0] = value ? (byte)1 : (byte)0;
        hasher.AppendData(b);
    }

    public static void WriteFloat(BufferedHash hasher, float value)
    {
        if (value == 0f)
            value = 0f; // normalize -0.0f -> +0.0f
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, BitConverter.SingleToInt32Bits(value));
        hasher.AppendData(b);
    }

    public static void WriteVec2(BufferedHash hasher, Vector2 v)
    {
        WriteFloat(hasher, v.X);
        WriteFloat(hasher, v.Y);
    }

    public static void WriteVec3(BufferedHash hasher, Vector3 v)
    {
        WriteFloat(hasher, v.X);
        WriteFloat(hasher, v.Y);
        WriteFloat(hasher, v.Z);
    }

    public static void WriteVec4(BufferedHash hasher, Vector4 v)
    {
        WriteFloat(hasher, v.X);
        WriteFloat(hasher, v.Y);
        WriteFloat(hasher, v.Z);
        WriteFloat(hasher, v.W);
    }

    public static void WriteString(BufferedHash hasher, string? text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
        WriteInt(hasher, bytes.Length);
        if (bytes.Length > 0)
            hasher.AppendData(bytes);
    }

    public static void WriteGrade(BufferedHash hasher, DecorColorGrade grade)
    {
        WriteVec3(hasher, grade.TintRgb);
        WriteFloat(hasher, grade.HueShiftDeg);
        WriteFloat(hasher, grade.Saturation);
        WriteFloat(hasher, grade.Contrast);
        WriteFloat(hasher, grade.Brightness);
    }
}

/// <summary>
/// Permanent structural anchor identifier for a generated decoration piece (backlog D13, overhaul plan §11.3).
///
/// Built strictly from what the piece is attached to (room id, architectural anchor type &amp; stable id,
/// optional sub-edge/cardinal facing, profile/module id, and optional local bay slot) — NEVER from a sequential
/// generation counter. That guarantees pinned pieces, swapped models, and removed pieces survive seed re-rolls
/// (exact <see cref="PieceId"/>) AND style switches (style-independent <see cref="AnchorKey"/>).
/// </summary>
public readonly record struct DecorPieceAnchorId(
    int RoomId,
    string AnchorType,
    int AnchorIndex,
    string SubSlot,
    string ProfileOrModuleId,
    int? SlotIndex,
    string RoleTag)
{
    /// <summary>
    /// Full permanent semantic piece ID (e.g. <c>room:1:wallrun:4:foot:skirting_bevel</c>,
    /// <c>room:2:pillar:1:pillar_plinth_cap</c>, <c>room:1:doorway:2:pointed_arch</c>,
    /// <c>room:1:bay:3:north:torch_sconce:0</c>).
    /// </summary>
    public string PieceId
    {
        get
        {
            var sb = new StringBuilder(64);
            sb.Append("room:").Append(RoomId.ToString(CultureInfo.InvariantCulture));
            sb.Append(':').Append(NormalizeToken(AnchorType));
            sb.Append(':').Append(AnchorIndex.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(SubSlot))
                sb.Append(':').Append(NormalizeToken(SubSlot));
            if (!string.IsNullOrEmpty(ProfileOrModuleId))
                sb.Append(':').Append(NormalizeToken(ProfileOrModuleId));
            if (SlotIndex.HasValue)
                sb.Append(':').Append(SlotIndex.Value.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    /// <summary>
    /// Style-independent structural anchor key omitting the style-specific profile/module name while preserving
    /// architectural role (e.g. <c>room:1:doorway:2:module</c>, <c>room:1:bay:3:north:lightfixture:0</c>).
    /// Used to preserve pins, swaps, and removals across style switches.
    /// </summary>
    public string AnchorKey
    {
        get
        {
            var sb = new StringBuilder(64);
            sb.Append("room:").Append(RoomId.ToString(CultureInfo.InvariantCulture));
            sb.Append(':').Append(NormalizeToken(AnchorType));
            sb.Append(':').Append(AnchorIndex.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(SubSlot))
                sb.Append(':').Append(NormalizeToken(SubSlot));
            if (!string.IsNullOrEmpty(RoleTag))
                sb.Append(':').Append(NormalizeToken(RoleTag));
            if (SlotIndex.HasValue)
                sb.Append(':').Append(SlotIndex.Value.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    public override string ToString() => PieceId;

    /// <summary>Build a semantic anchor ID for a piece attached to a map structure.</summary>
    public static DecorPieceAnchorId Create(
        int roomId,
        string anchorType,
        int anchorIndex,
        string profileOrModuleId,
        DecorKitRuleKind layerKind,
        string subSlot = "",
        int? slotIndex = null,
        bool isGlass = false)
    {
        string roleTag = DeriveRoleTag(layerKind, profileOrModuleId, isGlass);
        return new DecorPieceAnchorId(
            RoomId: roomId,
            AnchorType: NormalizeToken(anchorType),
            AnchorIndex: anchorIndex,
            SubSlot: NormalizeToken(subSlot),
            ProfileOrModuleId: NormalizeToken(profileOrModuleId),
            SlotIndex: slotIndex,
            RoleTag: roleTag);
    }

    /// <summary>Map an outward horizontal normal to a deterministic cardinal side token (<c>north</c>, <c>south</c>, <c>east</c>, <c>west</c>).</summary>
    public static string CardinalSideFromNormal(Vector3 normal)
    {
        float ax = MathF.Abs(normal.X);
        float ay = MathF.Abs(normal.Y);
        if (ax < 1e-4f && ay < 1e-4f)
            return normal.Z >= 0f ? "up" : "down";
        if (ax >= ay)
            return normal.X >= 0f ? "east" : "west";
        return normal.Y >= 0f ? "north" : "south";
    }

    /// <summary>
    /// Parse a serialized <see cref="PieceId"/> back into its structural anchor components so an override authored
    /// under one theme pack can match the equivalent architectural slot after switching to another style.
    /// </summary>
    public static bool TryParse(string? pieceId, out DecorPieceAnchorId parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(pieceId))
            return false;

        string[] parts = pieceId.Trim().Split(':');
        // Minimum: room:<id>:<type>:<index>:<profile>
        if (parts.Length < 5 || !string.Equals(parts[0], "room", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int roomId))
            return false;
        string anchorType = NormalizeToken(parts[2]);
        if (string.IsNullOrEmpty(anchorType))
            return false;
        if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int anchorIndex))
            return false;

        int end = parts.Length;
        int? slotIndex = null;
        if (end > 5 && int.TryParse(parts[end - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
        {
            slotIndex = slot;
            end--;
        }

        string profile = NormalizeToken(parts[end - 1]);
        string subSlot = end > 5
            ? string.Join(':', parts.Skip(4).Take(end - 5).Select(NormalizeToken))
            : string.Empty;

        string roleTag = InferRoleTagFromProfile(profile);
        parsed = new DecorPieceAnchorId(roomId, anchorType, anchorIndex, subSlot, profile, slotIndex, roleTag);
        return true;
    }

    internal static string DeriveRoleTag(DecorKitRuleKind kind, string profileOrModuleId, bool isGlass)
    {
        if (isGlass || string.Equals(profileOrModuleId, "stained_glass_pane", StringComparison.OrdinalIgnoreCase))
            return "glass";

        return kind switch
        {
            DecorKitRuleKind.Sweep => ClassifySweepRole(profileOrModuleId),
            DecorKitRuleKind.Module => "module",
            DecorKitRuleKind.LightFixture => "lightfixture",
            DecorKitRuleKind.FoliageCluster => "foliage",
            DecorKitRuleKind.Prop => DecorKitGeometry.IsSoftProp(profileOrModuleId) ? "softprop" : "prop",
            _ => "piece",
        };
    }

    internal static string InferRoleTagFromProfile(string profile)
    {
        if (string.IsNullOrEmpty(profile))
            return "piece";
        if (string.Equals(profile, "stained_glass_pane", StringComparison.OrdinalIgnoreCase))
            return "glass";
        if (DecorKitGeometry.IsKnownSweepProfile(profile))
            return ClassifySweepRole(profile);
        if (DecorKitGeometry.IsKnownModule(profile))
            return "module";

        return profile.ToLowerInvariant() switch
        {
            "torch_sconce" or "wall_lamp_tech" or "ceiling_pendant" or "neon_strip"
                or "brazier" or "glow_rune" or "steampunk_lantern" or "bio_pod_lamp" => "lightfixture",
            _ when DecorKitGeometry.IsOrganicProp(profile) => "foliage",
            "wall_banner" => "softprop",
            _ => "prop",
        };
    }

    private static string ClassifySweepRole(string profile)
    {
        return profile.ToLowerInvariant() switch
        {
            "pipe_single" or "pipe_twin" or "cable_bundle" or "bio_tendril" => "conduit",
            "rail_bar" => "rail",
            _ => "molding",
        };
    }

    private static string NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        return raw.Trim().ToLowerInvariant();
    }
}

/// <summary>
/// One resolved procedural decoration piece produced by <see cref="DecorSolver"/> (backlog D13).
/// Pure Godot-free; consumed by D14 fairness validation, D16 inspector ("Why is this here"), D17 rendering,
/// and <see cref="DecorFreezeOps"/> ("Make it mine").
/// </summary>
public sealed class DecorSolvedPiece
{
    // Solve-time only. A round needs every chord and both supporting straight runs.
    internal string[]? RoundSupports { get; set; }
    // Solve-time only. The mounted line of a base or coping moulding.
    internal DecorTrimSpan? Trim { get; set; }
    // Solve-time only. How far the piece stands out from a curved wall, which no single plane can tell.
    internal float Relief { get; set; }

    public string PieceId { get; init; } = string.Empty;
    public string AnchorKey { get; init; } = string.Empty;
    public int RoomId { get; init; }
    /// <summary>Which district of the theme the piece stands in.</summary>
    public int District { get; init; }
    public string RuleId { get; init; } = string.Empty;
    public DecorKitRuleKind LayerKind { get; init; }
    public DecorTargetClass TargetClass { get; init; }
    public string ProfileOrModuleId { get; init; } = string.Empty;
    public SurfaceRole MaterialRole { get; init; }
    public DecorMeshData Mesh { get; set; } = new();
    public Vector3 AnchorPos { get; set; }
    public Vector3 AnchorNormal { get; set; }
    public Vector3 BoundsMin { get; set; }
    public Vector3 BoundsMax { get; set; }
    public bool IsSoft { get; init; }
    public bool IsGlass { get; init; }
    public bool IsPinned { get; init; }
    public bool IsUserSwapped { get; init; }
    /// <summary>A wall field that carries the emblem of its motif. Known only in a fresh solution: the cache does not keep it.</summary>
    public bool Emblem { get; set; }
    public bool EmitsLight { get; set; }
    public Vector3 LightPos { get; set; }
    public Vector3 LightColor { get; set; }
    public float LightIntensity { get; set; }
    public float LightRadius { get; set; }
    // Half width, drop from the crown and usable depth of the actual jambs.
    // Zero if a return is masked, too thin or missing on any facet.
    public Vector3 PortalReveal { get; set; }
    public string PlainReason { get; init; } = string.Empty;

    /// <summary>A copy that can be moved without disturbing this piece.</summary>
    internal DecorSolvedPiece Copy(DecorMeshData mesh, bool pinned, string reason) => new()
    {
        PieceId = PieceId,
        AnchorKey = AnchorKey,
        RoomId = RoomId,
        District = District,
        RuleId = RuleId,
        LayerKind = LayerKind,
        TargetClass = TargetClass,
        ProfileOrModuleId = ProfileOrModuleId,
        MaterialRole = MaterialRole,
        Mesh = mesh,
        AnchorPos = AnchorPos,
        AnchorNormal = AnchorNormal,
        BoundsMin = BoundsMin,
        BoundsMax = BoundsMax,
        IsSoft = IsSoft,
        IsGlass = IsGlass,
        IsPinned = pinned,
        IsUserSwapped = IsUserSwapped,
        Emblem = Emblem,
        Trim = Trim,
        Relief = Relief,
        EmitsLight = EmitsLight,
        LightPos = LightPos,
        LightColor = LightColor,
        LightIntensity = LightIntensity,
        LightRadius = LightRadius,
        PortalReveal = PortalReveal,
        PlainReason = reason,
    };
}

/// <summary>Surface insets share their rhythm and enamel colour with the room's architectural kit.</summary>
public readonly record struct DecorFinish(string Profile, string Texture, Vector3 Accent, float Pitch, float Detail,
    DecorMaterialSet Material = DecorMaterialSet.None, string Palette = "", Vector3 Levels = default, float Wear = 0, byte PipeAxis = 0,
    // District pigments. Zero keeps the colour of the theme.
    Vector3 Wall = default, Vector3 Apron = default, Vector3 Edge = default,
    // Top of the wainscot above each landing. The painted courses of the wall give way to a modelled one.
    float Rail = 0,
    int District = 0,
    // Pattern and the two colours of a floor or ceiling, and the colour of its inlays.
    DecorPaving Paving = DecorPaving.None, Vector3 Floor = default, Vector3 Tile = default, Vector3 Inlay = default,
    // Too large to be a post, a louvre or a moulding.
    bool Broad = false,
    // How far loose soil lies up a slope, and how coarse it is. Only on natural ground, whose wall colour is
    // that of its rock and whose floor colour is that of its soil.
    Vector2 Lay = default);

/// <summary>
/// Resolved surface re-texturing, colour grading, and 4-channel procedural weathering/overgrowth blend mask
/// for one interpreted surface run (backlog D2 / D13 / D17).
/// </summary>
public sealed class DecorSolvedSurface
{
    public DecorFinish Finish { get; init; }
    public int SurfaceRunId { get; init; }
    public string TargetKey { get; init; } = string.Empty;
    public int RoomId { get; init; }
    public int BrushId { get; init; }
    public int FaceIndex { get; init; } = -1;
    public IReadOnlyList<(int BrushId, int FaceIndex)> SourceFaces { get; init; } = Array.Empty<(int, int)>();
    public SurfaceRole SurfaceRole { get; init; }
    public DecorRoleMaterialSpec ResolvedMaterial { get; init; } = new();
    public DecorColorGrade EffectiveGrade { get; init; } = DecorColorGrade.Identity;
    public byte[]? BlendMaskRgba { get; init; }
    public int MaskRes { get; init; }
    internal DecorMaskFrame? Probes { get; set; }
    /// <summary>Compressed local irradiance (RGB) and ambient visibility (A), aligned with the weather mask.</summary>
    public byte[]? LightingRgba { get => _lighting; init => _lighting = value; }
    private byte[]? _lighting;
    /// <summary>The same surface under other light.</summary>
    internal DecorSolvedSurface Relit(byte[] lighting)
    {
        var copy = (DecorSolvedSurface)MemberwiseClone();
        copy._lighting = lighting;
        return copy;
    }
    public VmapTexProjection MaskProjection { get; init; }
    public bool PreservedCustomTexture { get; init; }
    public string OriginalMaterial { get; init; } = string.Empty;
    /// <summary>Place of a flat floor or ceiling in <see cref="DecorSolution.FloorPlan"/>.</summary>
    public DecorPlanFrame Plan { get; set; }
}

/// <summary>
/// One light emitted by a solved <see cref="DecorKitRuleKind.LightFixture"/> piece, transmitted through a
/// stained-glass <see cref="DecorTargetClass.Window"/> piece, or added by D14 minimum-brightness remediation.
/// </summary>
public sealed class DecorSolvedLight
{
    public string LightId { get; init; } = string.Empty;
    public string SourcePieceId { get; init; } = string.Empty;
    public int RoomId { get; init; }
    public DecorLightSourceKind SourceKind { get; init; } = DecorLightSourceKind.Fixture;
    public Vector3 Position { get; init; }
    public Vector3 Direction { get; init; }
    public Vector3 Color { get; init; } = Vector3.One;
    public float Intensity { get; init; }
    public float Radius { get; init; }
    public bool IsStainedGlass { get; init; }
    public string PlainReason { get; init; } = string.Empty;
}

/// <summary>
/// Records a <see cref="DecorPieceOverride"/> in the map recipe whose permanent anchor no longer matches any
/// generated piece in the current map or style (powers D16's "Changes by hand -> Review" list).
/// </summary>
public sealed class DecorOrphanedOverride
{
    public string PieceId { get; init; } = string.Empty;
    public DecorPieceOverride Override { get; init; } = new();
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// Complete deterministic output of <see cref="DecorSolver"/> (backlog D13 / D14):
/// resolved surfaces, generated kit geometry pieces, emitted lights, orphaned user overrides,
/// fairness report, effective variant/lighting environment, and cross-platform SHA-256 fingerprint.
/// </summary>
public sealed class DecorSolution
{
    public string ThemeId { get; init; } = string.Empty;
    public string VariantId { get; init; } = string.Empty;
    public int Seed { get; init; } = DecorRecipeState.DefaultSeed;
    public string InterpretedMapFingerprint { get; init; } = string.Empty;
    public string ThemeContentHash { get; init; } = string.Empty;

    public IReadOnlyList<DecorSolvedSurface> Surfaces { get; init; } = Array.Empty<DecorSolvedSurface>();
    public IReadOnlyList<DecorSolvedPiece> Pieces { get; init; } = Array.Empty<DecorSolvedPiece>();
    public IReadOnlyList<DecorSolvedLight> Lights { get; init; } = Array.Empty<DecorSolvedLight>();
    public IReadOnlyList<DecorOrphanedOverride> OrphanedOverrides { get; init; } = Array.Empty<DecorOrphanedOverride>();
    public DecorFairnessReport Fairness { get; init; } = DecorFairnessReport.Clean();
    public DecorVariantSpec EffectiveVariant { get; init; } = new();
    public DecorWaterSpec Water { get; init; } = new();
    /// <summary>The built-in theme whose workshop made this decoration: the theme itself, or the one its file names. Shapes and light go by it.</summary>
    public string Joinery { get; init; } = string.Empty;
    /// <summary>Distances to walls and drops, from which floors and ceilings get their borders.</summary>
    public DecorFloorPlan? FloorPlan { get; init; }
    /// <summary>What the light bake measured, for <see cref="DecorSolver.SolveRoom"/>. A solution read from a cache has none.</summary>
    internal DecorLightSamples? Samples { get; init; }

    /// <summary>What stood at the two stages that look beyond one room, for a later solve of one room.</summary>
    internal DecorDraft? Draft { get; init; }

    /// <summary>What the generator made before the edits by hand, for changing those edits without a new solve. Editor only.</summary>
    internal DecorSolver.HandEditBase? HandBase { get; init; }

    /// <summary>True for a solution made in the editor, whose pieces can be edited one by one.</summary>
    public bool CanBeEdited => HandBase != null;

    /// <summary>
    /// Deterministic lowercase SHA-256 hex digest over sorted surfaces, pieces (including full mesh buffers),
    /// lights, orphaned overrides, effective variant, and fairness report — byte-identical across runs &amp; OSes.
    /// </summary>
    public string SolutionFingerprint { get; init; } = string.Empty;

    /// <summary>Compute the canonical SHA-256 fingerprint of all data inside this solution.</summary>
    public static string ComputeSolutionFingerprint(
        string themeId,
        string variantId,
        int seed,
        string interpretedMapFingerprint,
        string themeContentHash,
        DecorVariantSpec effectiveVariant,
        IReadOnlyList<DecorSolvedSurface> surfaces,
        IReadOnlyList<DecorSolvedPiece> pieces,
        IReadOnlyList<DecorSolvedLight> lights,
        IReadOnlyList<DecorOrphanedOverride> orphanedOverrides,
        DecorFairnessReport fairness,
        DecorFloorPlan? floorPlan = null)
    {
        using var hasher = new BufferedHash();

        DecorDeterministicHash.WriteString(hasher, themeId);
        DecorDeterministicHash.WriteString(hasher, variantId);
        DecorDeterministicHash.WriteInt(hasher, seed);
        DecorDeterministicHash.WriteString(hasher, interpretedMapFingerprint);
        DecorDeterministicHash.WriteString(hasher, themeContentHash);

        // Effective variant
        DecorDeterministicHash.WriteString(hasher, effectiveVariant.Id);
        DecorDeterministicHash.WriteGrade(hasher, effectiveVariant.GlobalGrade);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.DirtBias);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.WearBias);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.GreeneryBias);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.LightWarmth);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.Brightness);
        DecorDeterministicHash.WriteVec3(hasher, effectiveVariant.SunColor);
        DecorDeterministicHash.WriteVec3(hasher, effectiveVariant.SunDirection);
        DecorDeterministicHash.WriteVec3(hasher, effectiveVariant.AmbientColor);
        DecorDeterministicHash.WriteVec3(hasher, effectiveVariant.FogColor);
        DecorDeterministicHash.WriteFloat(hasher, effectiveVariant.FogDensity);
        DecorDeterministicHash.WriteString(hasher, effectiveVariant.SkyId);

        // Surfaces (canonical sort by RoomId, SurfaceRunId)
        DecorSolvedSurface[] sortedSurfaces = surfaces.ToArray();
        Array.Sort(sortedSurfaces, static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : a.SurfaceRunId.CompareTo(b.SurfaceRunId);
        });

        if (floorPlan != null)
        {
            DecorDeterministicHash.WriteInt(hasher, floorPlan.Width);
            hasher.AppendData(floorPlan.Rgba);
        }
        DecorDeterministicHash.WriteInt(hasher, sortedSurfaces.Length);
        for (int i = 0; i < sortedSurfaces.Length; i++)
        {
            DecorSolvedSurface s = sortedSurfaces[i];
            DecorDeterministicHash.WriteInt(hasher, s.SurfaceRunId);
            DecorDeterministicHash.WriteString(hasher, s.TargetKey);
            DecorDeterministicHash.WriteInt(hasher, s.RoomId);
            DecorDeterministicHash.WriteInt(hasher, s.BrushId);
            DecorDeterministicHash.WriteInt(hasher, s.FaceIndex);
            DecorDeterministicHash.WriteInt(hasher, (int)s.SurfaceRole);
            DecorDeterministicHash.WriteBool(hasher, s.PreservedCustomTexture);
            DecorDeterministicHash.WriteString(hasher, s.OriginalMaterial);
            DecorDeterministicHash.WriteString(hasher, s.Finish.Profile);
            DecorDeterministicHash.WriteString(hasher, s.Finish.Texture);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Accent);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Pitch);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Detail);
            DecorDeterministicHash.WriteInt(hasher, (int)s.Finish.Material);
            DecorDeterministicHash.WriteString(hasher, s.Finish.Palette ?? string.Empty);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Levels);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Wear);
            DecorDeterministicHash.WriteInt(hasher, s.Finish.PipeAxis);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Wall);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Apron);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Edge);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Rail);
            DecorDeterministicHash.WriteInt(hasher, s.Finish.District);
            DecorDeterministicHash.WriteInt(hasher, (int)s.Finish.Paving);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Floor);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Tile);
            DecorDeterministicHash.WriteVec3(hasher, s.Finish.Inlay);
            DecorDeterministicHash.WriteBool(hasher, s.Finish.Broad);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Lay.X);
            DecorDeterministicHash.WriteFloat(hasher, s.Finish.Lay.Y);
            DecorDeterministicHash.WriteBool(hasher, s.Plan.Valid);
            if (s.Plan.Valid)
            {
                DecorDeterministicHash.WriteVec3(hasher, new(s.Plan.Origin, s.Plan.Angle));
                DecorDeterministicHash.WriteVec3(hasher, new(s.Plan.Centre, 0));
            }
            DecorDeterministicHash.WriteString(hasher, s.ResolvedMaterial.BaseTexture);
            DecorDeterministicHash.WriteGrade(hasher, s.ResolvedMaterial.BaseGrade);
            DecorDeterministicHash.WriteFloat(hasher, s.ResolvedMaterial.TexScale);
            DecorDeterministicHash.WriteInt(hasher, s.ResolvedMaterial.OverlayLayers.Count);
            for (int l = 0; l < s.ResolvedMaterial.OverlayLayers.Count; l++)
            {
                DecorMaterialLayerSpec layer = s.ResolvedMaterial.OverlayLayers[l];
                DecorDeterministicHash.WriteString(hasher, layer.Texture);
                DecorDeterministicHash.WriteInt(hasher, (int)layer.Channel);
                DecorDeterministicHash.WriteInt(hasher, (int)layer.BlendMode);
                DecorDeterministicHash.WriteFloat(hasher, layer.Strength);
                DecorDeterministicHash.WriteFloat(hasher, layer.Contrast);
                DecorDeterministicHash.WriteFloat(hasher, layer.Scale);
                DecorDeterministicHash.WriteFloat(hasher, layer.HeightMin);
                DecorDeterministicHash.WriteFloat(hasher, layer.HeightMax);
                DecorDeterministicHash.WriteGrade(hasher, layer.Grade);
            }
            DecorDeterministicHash.WriteGrade(hasher, s.EffectiveGrade);
            DecorDeterministicHash.WriteInt(hasher, s.MaskRes);
            int maskLen = s.BlendMaskRgba?.Length ?? 0;
            DecorDeterministicHash.WriteInt(hasher, maskLen);
            if (maskLen > 0)
                hasher.AppendData(s.BlendMaskRgba!);
            if (s.LightingRgba is { } lighting) hasher.AppendData(lighting);
            DecorDeterministicHash.WriteVec3(hasher, s.MaskProjection.AxisU);
            DecorDeterministicHash.WriteVec3(hasher, s.MaskProjection.AxisV);
            DecorDeterministicHash.WriteFloat(hasher, s.MaskProjection.OffsetU);
            DecorDeterministicHash.WriteFloat(hasher, s.MaskProjection.OffsetV);
        }

        // Pieces (canonical sort by RoomId, PieceId)
        DecorSolvedPiece[] sortedPieces = pieces.ToArray();
        Array.Sort(sortedPieces, static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.PieceId, b.PieceId);
        });

        DecorDeterministicHash.WriteInt(hasher, sortedPieces.Length);
        for (int i = 0; i < sortedPieces.Length; i++)
        {
            DecorSolvedPiece p = sortedPieces[i];
            DecorDeterministicHash.WriteString(hasher, p.PieceId);
            DecorDeterministicHash.WriteString(hasher, p.AnchorKey);
            DecorDeterministicHash.WriteInt(hasher, p.RoomId);
            DecorDeterministicHash.WriteInt(hasher, p.District);
            DecorDeterministicHash.WriteString(hasher, p.RuleId);
            DecorDeterministicHash.WriteInt(hasher, (int)p.LayerKind);
            DecorDeterministicHash.WriteInt(hasher, (int)p.TargetClass);
            DecorDeterministicHash.WriteString(hasher, p.ProfileOrModuleId);
            DecorDeterministicHash.WriteInt(hasher, (int)p.MaterialRole);
            DecorDeterministicHash.WriteVec3(hasher, p.AnchorPos);
            DecorDeterministicHash.WriteVec3(hasher, p.AnchorNormal);
            DecorDeterministicHash.WriteVec3(hasher, p.BoundsMin);
            DecorDeterministicHash.WriteVec3(hasher, p.BoundsMax);
            DecorDeterministicHash.WriteBool(hasher, p.IsSoft);
            DecorDeterministicHash.WriteBool(hasher, p.IsGlass);
            DecorDeterministicHash.WriteBool(hasher, p.IsPinned);
            DecorDeterministicHash.WriteBool(hasher, p.IsUserSwapped);
            DecorDeterministicHash.WriteBool(hasher, p.EmitsLight);
            DecorDeterministicHash.WriteVec3(hasher, p.LightPos);
            DecorDeterministicHash.WriteVec3(hasher, p.LightColor);
            DecorDeterministicHash.WriteFloat(hasher, p.LightIntensity);
            DecorDeterministicHash.WriteFloat(hasher, p.LightRadius);
            DecorDeterministicHash.WriteVec3(hasher, p.PortalReveal);
            DecorDeterministicHash.WriteString(hasher, p.PlainReason);

            // Full mesh buffer hash
            DecorMeshData m = p.Mesh;
            DecorDeterministicHash.WriteString(hasher, m.MaterialName);
            DecorDeterministicHash.WriteGrade(hasher, m.ColorGrade);
            DecorDeterministicHash.WriteBool(hasher, m.IsSoft);
            DecorDeterministicHash.WriteBool(hasher, m.IsGlass);
            DecorDeterministicHash.WriteInt(hasher, m.Vertices.Count);
            for (int v = 0; v < m.Vertices.Count; v++)
            {
                DecorDeterministicHash.WriteVec3(hasher, m.Vertices[v]);
                DecorDeterministicHash.WriteVec3(hasher, m.Normals[v]);
                DecorDeterministicHash.WriteVec2(hasher, m.Uvs[v]);
                DecorDeterministicHash.WriteVec4(hasher, m.Colors[v]);
            }
            DecorDeterministicHash.WriteInt(hasher, m.Indices.Count);
            for (int idx = 0; idx < m.Indices.Count; idx++)
                DecorDeterministicHash.WriteInt(hasher, m.Indices[idx]);
        }

        // Lights (canonical sort by RoomId, LightId)
        DecorSolvedLight[] sortedLights = lights.ToArray();
        Array.Sort(sortedLights, static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.LightId, b.LightId);
        });

        DecorDeterministicHash.WriteInt(hasher, sortedLights.Length);
        for (int i = 0; i < sortedLights.Length; i++)
        {
            DecorSolvedLight l = sortedLights[i];
            DecorDeterministicHash.WriteString(hasher, l.LightId);
            DecorDeterministicHash.WriteString(hasher, l.SourcePieceId);
            DecorDeterministicHash.WriteInt(hasher, l.RoomId);
            DecorDeterministicHash.WriteInt(hasher, (int)l.SourceKind);
            DecorDeterministicHash.WriteVec3(hasher, l.Position);
            DecorDeterministicHash.WriteVec3(hasher, l.Direction);
            DecorDeterministicHash.WriteVec3(hasher, l.Color);
            DecorDeterministicHash.WriteFloat(hasher, l.Intensity);
            DecorDeterministicHash.WriteFloat(hasher, l.Radius);
            DecorDeterministicHash.WriteBool(hasher, l.IsStainedGlass);
            DecorDeterministicHash.WriteString(hasher, l.PlainReason);
        }

        // Orphaned overrides (canonical sort by PieceId)
        DecorOrphanedOverride[] sortedOrphans = orphanedOverrides.ToArray();
        Array.Sort(sortedOrphans, static (a, b) => StringComparer.Ordinal.Compare(a.PieceId, b.PieceId));
        DecorDeterministicHash.WriteInt(hasher, sortedOrphans.Length);
        for (int i = 0; i < sortedOrphans.Length; i++)
        {
            DecorOrphanedOverride o = sortedOrphans[i];
            DecorDeterministicHash.WriteString(hasher, o.PieceId);
            DecorDeterministicHash.WriteString(hasher, o.Reason);
            DecorDeterministicHash.WriteBool(hasher, o.Override.Pinned);
            DecorDeterministicHash.WriteBool(hasher, o.Override.Removed);
            DecorDeterministicHash.WriteString(hasher, o.Override.SwapModuleOrPropId);
        }

        // Fairness summary
        DecorDeterministicHash.WriteBool(hasher, fairness.Passed);
        DecorDeterministicHash.WriteInt(hasher, fairness.RemediatedCount);
        DecorDeterministicHash.WriteInt(hasher, fairness.DroppedCount);
        DecorDeterministicHash.WriteString(hasher, fairness.SummaryBadge);
        DecorDeterministicHash.WriteInt(hasher, fairness.Findings.Count);
        for (int i = 0; i < fairness.Findings.Count; i++)
        {
            DecorFairnessFinding f = fairness.Findings[i];
            DecorDeterministicHash.WriteInt(hasher, (int)f.Rule);
            DecorDeterministicHash.WriteInt(hasher, (int)f.Action);
            DecorDeterministicHash.WriteString(hasher, f.PieceId);
            DecorDeterministicHash.WriteInt(hasher, f.RoomId);
            DecorDeterministicHash.WriteVec3(hasher, f.WorldPos);
            DecorDeterministicHash.WriteString(hasher, f.Message);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>The pieces and lamps of all rooms before the walls were set out, and before the dark places got their lamps.</summary>
internal sealed record DecorDraft(DecorSolvedPiece[] Built, DecorSolvedLight[] BuiltLights, DecorSolvedPiece[] Lit, DecorSolvedLight[] LitLights);
