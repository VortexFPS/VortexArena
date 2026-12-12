using System.Globalization;
using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Godot-free linear/sRGB RGBA colour used by the D10 Understand view model.</summary>
public readonly record struct UnderstandRgba(float R, float G, float B, float A = 1f)
{
    public UnderstandRgba WithAlpha(float alpha) => new(R, G, B, Math.Clamp(alpha, 0f, 1f));

    public Vector4 ToVector4() => new(R, G, B, A);

    public string ToHex()
    {
        int r = Math.Clamp((int)MathF.Round(R * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(G * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(B * 255f), 0, 255);
        return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
    }

    public float RgbDistanceTo(UnderstandRgba other)
    {
        float dr = R - other.R;
        float dg = G - other.G;
        float db = B - other.B;
        return MathF.Sqrt(dr * dr + dg * dg + db * db);
    }
}

/// <summary>
/// One entry in the D10 Understand view semantic colour legend, mapping a <see cref="VortexArena.Decor.SurfaceClass"/>
/// or <see cref="InterpretedFeatureKind"/> to its high-contrast colour and plain-English description.
/// </summary>
public sealed record UnderstandClassColor(
    string Key,
    string Label,
    string PluralLabel,
    string Description,
    UnderstandRgba Color,
    bool IsSurfaceClass,
    SurfaceClass? SurfaceClass = null,
    InterpretedFeatureKind? FeatureKind = null,
    string PatternHint = "");

/// <summary>
/// View-model summary row for one segmented <see cref="InterpretedRoom"/> shown in the D10 Understand panel
/// (backlog D10, overhaul plan §11.1, Mockup 8).
/// </summary>
public sealed record UnderstandRoomRow(
    int RoomId,
    string RoomKey,
    string DisplayName,
    RoomRole Role,
    int SurfaceCount,
    int FeatureCount,
    int EntityCount,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    Vector3 BoundsCenter,
    Vector3 FocusTargetPos,
    float FloorZ,
    float CeilingZ,
    bool HasCustomNameOrRole,
    bool Ignored,
    string DimensionsLabel,
    string SummaryDetail);

/// <summary>
/// One clickable answer chip inside an <see cref="UnderstandQuestionCard"/> that constructs a single undoable
/// <see cref="SetDecorCorrectionOp"/> when clicked.
/// </summary>
public sealed record UnderstandQuestionAnswerChip(
    string Label,
    string TargetKey,
    string OverrideClass,
    string RoomRole,
    bool Ignore,
    bool IsPrimary = false)
{
    /// <summary>Build a single undoable <see cref="SetDecorCorrectionOp"/> applying this chip's correction.</summary>
    public SetDecorCorrectionOp BuildOp(VmapDocument? doc = null)
        => DecorUnderstandModel.BuildCorrectionOpFromChip(doc, this);
}

/// <summary>
/// View-model card wrapping one <see cref="MapInterpretationQuestion"/> with its "Show me" camera target,
/// plain-English prompt, and clickable answer chips (backlog D10, overhaul plan §11.1, Mockup 8).
/// </summary>
public sealed record UnderstandQuestionCard(
    string QuestionId,
    string TargetKey,
    string Prompt,
    Vector3 WorldPos,
    Vector3 FocusTargetPos,
    float Confidence,
    IReadOnlyList<UnderstandQuestionAnswerChip> AnswerChips)
{
    /// <summary>Build a single undoable <see cref="SetDecorCorrectionOp"/> for the chip at <paramref name="chipIndex"/>.</summary>
    public SetDecorCorrectionOp BuildAnswerOp(VmapDocument? doc, int chipIndex)
    {
        if ((uint)chipIndex >= (uint)AnswerChips.Count)
            throw new ArgumentOutOfRangeException(nameof(chipIndex), chipIndex, "Answer chip index out of range.");
        return AnswerChips[chipIndex].BuildOp(doc);
    }
}

/// <summary>
/// Aggregated counts and plain-English readiness summary for an <see cref="InterpretedMap"/> shown in the
/// D10 Understand view header and status strip.
/// </summary>
public sealed record UnderstandSummaryStats(
    int TotalRooms,
    int IgnoredRooms,
    int TotalSurfaces,
    int TotalFeatures,
    int TotalEntities,
    int UnresolvedQuestionCount,
    bool UsedSpawnSeeds,
    IReadOnlyDictionary<SurfaceClass, int> SurfacesByClass,
    IReadOnlyDictionary<InterpretedFeatureKind, int> FeaturesByKind,
    string ReadinessMessage)
{
    public int GetSurfaceCount(SurfaceClass surfaceClass)
        => SurfacesByClass.TryGetValue(surfaceClass, out int count) ? count : 0;

    public int GetFeatureCount(InterpretedFeatureKind kind)
        => FeaturesByKind.TryGetValue(kind, out int count) ? count : 0;
}

/// <summary>
/// Target metadata for the D10 <c>"This is a…"</c> quick correction bar when the mapper selects a surface or
/// feature in the 3D view.
/// </summary>
public sealed record QuickCorrectionTarget(
    string TargetKey,
    string DisplayLabel,
    string CurrentClass,
    bool IsSurface,
    bool IsIgnored,
    Vector3 WorldPos,
    Vector3 BoundsMin,
    Vector3 BoundsMax);

/// <summary>One clickable reclassification button inside the <c>"This is a…"</c> quick correction bar.</summary>
public sealed record QuickCorrectionChoice(
    string Label,
    string OverrideClass,
    bool Ignore,
    UnderstandRgba Color);

/// <summary>Complete immutable snapshot driving the D10 Understand panel and 3D cutaway overlay.</summary>
public sealed record UnderstandViewSnapshot(
    string Fingerprint,
    UnderstandSummaryStats Summary,
    IReadOnlyList<UnderstandClassColor> PrimaryLegend,
    IReadOnlyList<UnderstandClassColor> AllClassColors,
    IReadOnlyList<UnderstandRoomRow> Rooms,
    IReadOnlyList<UnderstandQuestionCard> Questions,
    float MinZ,
    float MaxZ,
    float DefaultCutawayZ);

/// <summary>
/// Pure Godot-free view model for Phase 4 D10 — The Understand View (Step 1 of the Decorate workspace,
/// overhaul plan §11.1, Mockup 8).
///
/// Maps <see cref="InterpretedMap"/> rooms, surfaces, features, and ambiguity questions into deterministic
/// colour legends (standard &amp; colour-blind safe), summary readouts, room rows, question cards, and single
/// undoable <see cref="SetDecorCorrectionOp"/> builders persisted in <see cref="VmapDocument.Decor"/>.
/// </summary>
public static class DecorUnderstandModel
{
    /// <summary>Ordered list of all editable <see cref="RoomRole"/> values for room dropdowns.</summary>
    public static readonly IReadOnlyList<RoomRole> AllRoomRoles = new[]
    {
        RoomRole.Arena,
        RoomRole.Hall,
        RoomRole.Corridor,
        RoomRole.Courtyard,
        RoomRole.Alcove,
        RoomRole.Tower,
        RoomRole.Pit,
        RoomRole.SpawnRoom,
    };

    /// <summary>All <see cref="SurfaceClass"/> values in legend order.</summary>
    public static readonly IReadOnlyList<SurfaceClass> AllSurfaceClasses = new[]
    {
        SurfaceClass.Floor,
        SurfaceClass.Wall,
        SurfaceClass.Ceiling,
        SurfaceClass.Slope,
        SurfaceClass.Step,
    };

    /// <summary>All <see cref="InterpretedFeatureKind"/> values in legend order.</summary>
    public static readonly IReadOnlyList<InterpretedFeatureKind> AllFeatureKinds = new[]
    {
        InterpretedFeatureKind.Pillar,
        InterpretedFeatureKind.Stairs,
        InterpretedFeatureKind.Ramp,
        InterpretedFeatureKind.Doorway,
        InterpretedFeatureKind.Window,
        InterpretedFeatureKind.Bay,
        InterpretedFeatureKind.Alcove,
        InterpretedFeatureKind.CeilingVault,
        InterpretedFeatureKind.Cover,
        InterpretedFeatureKind.LightFixture,
        InterpretedFeatureKind.Passage,
        InterpretedFeatureKind.BlockedOpening,
    };

    // Standard high-contrast architectural palette (aligned with Mockup 8 & 3D overlay cues).
    private static readonly IReadOnlyDictionary<SurfaceClass, UnderstandClassColor> StandardSurfaceColors =
        new Dictionary<SurfaceClass, UnderstandClassColor>
        {
            [SurfaceClass.Floor] = new(
                "surface:floor", "Floor", "Floors",
                "Walkable flat floor runs where players move and items rest.",
                new UnderstandRgba(0.345f, 0.596f, 0.831f), IsSurfaceClass: true, SurfaceClass: SurfaceClass.Floor,
                PatternHint: "Blue floor fill"),
            [SurfaceClass.Wall] = new(
                "surface:wall", "Wall", "Walls",
                "Vertical wall runs receiving skirting, bays, trim, and wall materials.",
                new UnderstandRgba(0.784f, 0.659f, 0.471f), IsSurfaceClass: true, SurfaceClass: SurfaceClass.Wall,
                PatternHint: "Warm sandstone wall"),
            [SurfaceClass.Ceiling] = new(
                "surface:ceiling", "Ceiling", "Ceilings",
                "Overhead ceiling slabs (hidden above the cutaway slider height).",
                new UnderstandRgba(0.463f, 0.494f, 0.573f), IsSurfaceClass: true, SurfaceClass: SurfaceClass.Ceiling,
                PatternHint: "Cool slate ceiling"),
            [SurfaceClass.Slope] = new(
                "surface:slope", "Slope", "Slopes",
                "Angled walkable or slanted surfaces between elevation tiers.",
                new UnderstandRgba(0.220f, 0.714f, 0.627f), IsSurfaceClass: true, SurfaceClass: SurfaceClass.Slope,
                PatternHint: "Teal slope wash"),
            [SurfaceClass.Step] = new(
                "surface:step", "Step", "Steps",
                "Individual step-height rises or curb ledges.",
                new UnderstandRgba(0.408f, 0.839f, 0.486f), IsSurfaceClass: true, SurfaceClass: SurfaceClass.Step,
                PatternHint: "Mint step tread"),
        };

    private static readonly IReadOnlyDictionary<InterpretedFeatureKind, UnderstandClassColor> StandardFeatureColors =
        new Dictionary<InterpretedFeatureKind, UnderstandClassColor>
        {
            [InterpretedFeatureKind.Pillar] = new(
                "feature:pillar", "Pillar", "Pillars",
                "Freestanding column or support receiving base plinths and capitals.",
                new UnderstandRgba(0.961f, 0.745f, 0.176f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Pillar,
                PatternHint: "Gold pillar outline"),
            [InterpretedFeatureKind.Stairs] = new(
                "feature:stairs", "Stairs", "Stairs",
                "Flight of walkable steps receiving stair nosing and optional railings.",
                new UnderstandRgba(0.569f, 0.890f, 0.255f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Stairs,
                PatternHint: "Lime step ticks + rise arrow"),
            [InterpretedFeatureKind.Ramp] = new(
                "feature:ramp", "Ramp", "Ramps",
                "Walkable inclined ramp between levels.",
                new UnderstandRgba(0.161f, 0.741f, 0.718f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Ramp,
                PatternHint: "Aqua ramp outline + rise arrow"),
            [InterpretedFeatureKind.Doorway] = new(
                "feature:doorway", "Doorway", "Doorways",
                "Clear playable passage between rooms — frames never narrow this opening.",
                new UnderstandRgba(0.200f, 0.878f, 0.361f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Doorway,
                PatternHint: "Green clear doorway frame"),
            [InterpretedFeatureKind.Window] = new(
                "feature:window", "Window", "Windows",
                "Wall opening to the exterior or sky letting light into the room.",
                new UnderstandRgba(0.220f, 0.839f, 0.980f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Window,
                PatternHint: "Cyan window frame + mullions"),
            [InterpretedFeatureKind.Bay] = new(
                "feature:bay", "Bay", "Bays",
                "Rhythmic vertical architectural bay along a long wall.",
                new UnderstandRgba(0.678f, 0.522f, 0.961f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Bay,
                PatternHint: "Violet wall bay bracket"),
            [InterpretedFeatureKind.Alcove] = new(
                "feature:alcove", "Alcove", "Alcoves",
                "Recessed side nook or shrine pocket off a main room.",
                new UnderstandRgba(0.918f, 0.439f, 0.620f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Alcove,
                PatternHint: "Rose alcove outline"),
            [InterpretedFeatureKind.CeilingVault] = new(
                "feature:ceilingvault", "Ceiling vault", "Ceiling vaults",
                "Tall ceiling span eligible for ribs, beams, or vaulted arches.",
                new UnderstandRgba(0.459f, 0.576f, 0.941f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.CeilingVault,
                PatternHint: "Periwinkle overhead vault span"),
            [InterpretedFeatureKind.Cover] = new(
                "feature:cover", "Cover", "Cover",
                "Low chest-high tactical cover or loose block.",
                new UnderstandRgba(0.922f, 0.482f, 0.200f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Cover,
                PatternHint: "Amber cover outline"),
            [InterpretedFeatureKind.LightFixture] = new(
                "feature:lightfixture", "Light fixture", "Light fixtures",
                "Architectural lamp or emissive block fixture.",
                new UnderstandRgba(1.000f, 0.941f, 0.478f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.LightFixture,
                PatternHint: "Yellow light beacon"),
            [InterpretedFeatureKind.Passage] = new(
                "feature:passage", "Open passage", "Open passages",
                "Clear walking route without a supported door frame.",
                new UnderstandRgba(.55f, 1f, .72f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.Passage,
                PatternHint: "Mint crossing"),
            [InterpretedFeatureKind.BlockedOpening] = new(
                "feature:blockedopening", "Blocked opening", "Blocked openings",
                "The standing player cannot cross the inferred threshold on foot.",
                new UnderstandRgba(.91f, .16f, .25f), IsSurfaceClass: false, FeatureKind: InterpretedFeatureKind.BlockedOpening,
                PatternHint: "Red stop"),
        };

    // Okabe-Ito / high-contrast colour-blind-safe alternative palette separating luminance & blue/yellow/vermilion/purple.
    private static readonly IReadOnlyDictionary<SurfaceClass, UnderstandClassColor> ColorblindSurfaceColors =
        new Dictionary<SurfaceClass, UnderstandClassColor>
        {
            [SurfaceClass.Floor] = StandardSurfaceColors[SurfaceClass.Floor] with
            {
                Color = new UnderstandRgba(0.000f, 0.447f, 0.698f), // Okabe-Ito Blue (#0072B2)
                PatternHint = "Deep blue floor fill",
            },
            [SurfaceClass.Wall] = StandardSurfaceColors[SurfaceClass.Wall] with
            {
                Color = new UnderstandRgba(0.863f, 0.780f, 0.580f), // Warm Sand (#DBC794)
                PatternHint = "Sandstone wall",
            },
            [SurfaceClass.Ceiling] = StandardSurfaceColors[SurfaceClass.Ceiling] with
            {
                Color = new UnderstandRgba(0.510f, 0.545f, 0.631f), // Neutral Slate (#828BA1)
                PatternHint = "Slate grey ceiling",
            },
            [SurfaceClass.Slope] = StandardSurfaceColors[SurfaceClass.Slope] with
            {
                Color = new UnderstandRgba(0.337f, 0.706f, 0.914f), // Okabe-Ito Sky Blue (#56B4E9)
                PatternHint = "Sky blue slope",
            },
            [SurfaceClass.Step] = StandardSurfaceColors[SurfaceClass.Step] with
            {
                Color = new UnderstandRgba(0.941f, 0.894f, 0.259f), // Okabe-Ito Yellow (#F0E442)
                PatternHint = "High-contrast yellow step",
            },
        };

    private static readonly IReadOnlyDictionary<InterpretedFeatureKind, UnderstandClassColor> ColorblindFeatureColors =
        new Dictionary<InterpretedFeatureKind, UnderstandClassColor>
        {
            [InterpretedFeatureKind.Pillar] = StandardFeatureColors[InterpretedFeatureKind.Pillar] with
            {
                Color = new UnderstandRgba(0.902f, 0.624f, 0.000f), // Okabe-Ito Orange-Gold (#E69F00)
                PatternHint = "Amber-gold pillar outline",
            },
            [InterpretedFeatureKind.Stairs] = StandardFeatureColors[InterpretedFeatureKind.Stairs] with
            {
                Color = new UnderstandRgba(0.961f, 0.910f, 0.302f), // Bright Yellow (#F5E84D)
                PatternHint = "Yellow step ticks + rise arrow",
            },
            [InterpretedFeatureKind.Ramp] = StandardFeatureColors[InterpretedFeatureKind.Ramp] with
            {
                Color = new UnderstandRgba(0.835f, 0.369f, 0.000f), // Okabe-Ito Vermilion (#D55E00)
                PatternHint = "Vermilion ramp + rise arrow",
            },
            [InterpretedFeatureKind.Doorway] = StandardFeatureColors[InterpretedFeatureKind.Doorway] with
            {
                Color = new UnderstandRgba(0.000f, 0.620f, 0.451f), // Okabe-Ito Bluish-Green (#009E73)
                PatternHint = "Teal clear doorway frame",
            },
            [InterpretedFeatureKind.Window] = StandardFeatureColors[InterpretedFeatureKind.Window] with
            {
                Color = new UnderstandRgba(0.439f, 0.820f, 0.980f), // Ice Sky Blue (#70D1FA)
                PatternHint = "Ice-blue window frame + mullions",
            },
            [InterpretedFeatureKind.Bay] = StandardFeatureColors[InterpretedFeatureKind.Bay] with
            {
                Color = new UnderstandRgba(0.800f, 0.475f, 0.655f), // Okabe-Ito Reddish Purple (#CC79A7)
                PatternHint = "Magenta-mauve bay bracket",
            },
            [InterpretedFeatureKind.Alcove] = StandardFeatureColors[InterpretedFeatureKind.Alcove] with
            {
                Color = new UnderstandRgba(0.361f, 0.322f, 0.780f), // Deep Indigo (#5C52C7)
                PatternHint = "Indigo alcove outline",
            },
            [InterpretedFeatureKind.CeilingVault] = StandardFeatureColors[InterpretedFeatureKind.CeilingVault] with
            {
                Color = new UnderstandRgba(0.702f, 0.722f, 0.922f), // Pale Periwinkle (#B3B8EB)
                PatternHint = "Pale periwinkle vault span",
            },
            [InterpretedFeatureKind.Cover] = StandardFeatureColors[InterpretedFeatureKind.Cover] with
            {
                Color = new UnderstandRgba(0.620f, 0.340f, 0.140f), // Deep Ochre-Brown (#9E5724)
                PatternHint = "Ochre cover outline",
            },
            [InterpretedFeatureKind.Passage] = StandardFeatureColors[InterpretedFeatureKind.Passage] with
            {
                Color = new UnderstandRgba(.15f, .89f, .66f),
                PatternHint = "Turquoise crossing",
            },
            [InterpretedFeatureKind.BlockedOpening] = StandardFeatureColors[InterpretedFeatureKind.BlockedOpening] with
            {
                Color = new UnderstandRgba(.58f, .58f, .58f),
                PatternHint = "Grey stop",
            },
            [InterpretedFeatureKind.LightFixture] = StandardFeatureColors[InterpretedFeatureKind.LightFixture] with
            {
                Color = new UnderstandRgba(0.988f, 0.961f, 0.761f), // Crisp Ivory (#FCF5C2)
                PatternHint = "Ivory light beacon",
            },
        };

    // Per-room floor tint swatches (distinct, legible, low saturation under dark editor UI).
    private static readonly UnderstandRgba[] StandardRoomTints =
    {
        new(0.32f, 0.60f, 0.88f, 1f),
        new(0.34f, 0.76f, 0.62f, 1f),
        new(0.76f, 0.56f, 0.88f, 1f),
        new(0.88f, 0.64f, 0.36f, 1f),
        new(0.48f, 0.74f, 0.92f, 1f),
        new(0.84f, 0.48f, 0.64f, 1f),
        new(0.56f, 0.78f, 0.42f, 1f),
        new(0.62f, 0.62f, 0.92f, 1f),
    };

    private static readonly UnderstandRgba[] ColorblindRoomTints =
    {
        new(0.00f, 0.45f, 0.70f, 1f),
        new(0.90f, 0.62f, 0.00f, 1f),
        new(0.34f, 0.71f, 0.91f, 1f),
        new(0.80f, 0.47f, 0.65f, 1f),
        new(0.00f, 0.62f, 0.45f, 1f),
        new(0.84f, 0.37f, 0.00f, 1f),
        new(0.94f, 0.89f, 0.26f, 1f),
        new(0.55f, 0.55f, 0.85f, 1f),
    };

    // =============================================================================================
    //  Palette & Legend Lookups
    // =============================================================================================

    /// <summary>Return the semantic colour legend entry for <paramref name="surfaceClass"/>.</summary>
    public static UnderstandClassColor GetSurfaceColor(SurfaceClass surfaceClass, bool colorblind = false)
    {
        var table = colorblind ? ColorblindSurfaceColors : StandardSurfaceColors;
        return table.TryGetValue(surfaceClass, out UnderstandClassColor? entry)
            ? entry
            : table[SurfaceClass.Wall];
    }

    /// <summary>Return the semantic colour legend entry for <paramref name="kind"/>.</summary>
    public static UnderstandClassColor GetFeatureColor(InterpretedFeatureKind kind, bool colorblind = false)
    {
        var table = colorblind ? ColorblindFeatureColors : StandardFeatureColors;
        return table.TryGetValue(kind, out UnderstandClassColor? entry)
            ? entry
            : table[InterpretedFeatureKind.Pillar];
    }

    /// <summary>Return the colour-coded swatch for a protected gameplay entity marker.</summary>
    public static UnderstandRgba GetEntityColor(GameplayEntityKind kind, bool colorblind = false)
    {
        if (colorblind)
        {
            return kind switch
            {
                GameplayEntityKind.Spawn => new UnderstandRgba(0.34f, 0.71f, 0.91f),
                GameplayEntityKind.JumpPad or GameplayEntityKind.Teleporter => new UnderstandRgba(0.84f, 0.37f, 0.00f),
                GameplayEntityKind.Weapon or GameplayEntityKind.Item or GameplayEntityKind.Flag => new UnderstandRgba(0.94f, 0.89f, 0.26f),
                GameplayEntityKind.Light => new UnderstandRgba(0.99f, 0.96f, 0.76f),
                _ => new UnderstandRgba(0.80f, 0.47f, 0.65f),
            };
        }

        return kind switch
        {
            GameplayEntityKind.Spawn => new UnderstandRgba(0.38f, 0.84f, 1.00f),
            GameplayEntityKind.JumpPad or GameplayEntityKind.Teleporter => new UnderstandRgba(0.94f, 0.34f, 0.42f),
            GameplayEntityKind.Weapon or GameplayEntityKind.Item or GameplayEntityKind.Flag => new UnderstandRgba(1.00f, 0.80f, 0.16f),
            GameplayEntityKind.Light => new UnderstandRgba(1.00f, 0.95f, 0.62f),
            _ => new UnderstandRgba(0.76f, 0.80f, 0.88f),
        };
    }

    /// <summary>Return a deterministic per-room tint colour for cutaway room overlays and room cards.</summary>
    public static UnderstandRgba GetRoomTintColor(int roomId, bool colorblind = false)
    {
        UnderstandRgba[] palette = colorblind ? ColorblindRoomTints : StandardRoomTints;
        int idx = Math.Abs(roomId > 0 ? roomId - 1 : roomId) % palette.Length;
        return palette[idx];
    }

    /// <summary>Return the highlight/beacon colour for open or currently selected ambiguity questions.</summary>
    public static UnderstandRgba GetQuestionHighlightColor(bool selected, bool colorblind = false)
    {
        if (selected)
            return colorblind ? new UnderstandRgba(1.00f, 0.94f, 0.32f) : new UnderstandRgba(1.00f, 0.56f, 0.14f);
        return colorblind ? new UnderstandRgba(0.90f, 0.62f, 0.00f) : new UnderstandRgba(1.00f, 0.78f, 0.16f);
    }

    /// <summary>Return the 8 primary legend entries matching Mockup 8 (Floor, Wall, Ceiling, Pillar, Stairs, Ramp, Doorway, Window).</summary>
    public static IReadOnlyList<UnderstandClassColor> GetPrimaryLegendEntries(bool colorblind = false) => new[]
    {
        GetSurfaceColor(SurfaceClass.Floor, colorblind),
        GetSurfaceColor(SurfaceClass.Wall, colorblind),
        GetSurfaceColor(SurfaceClass.Ceiling, colorblind),
        GetFeatureColor(InterpretedFeatureKind.Pillar, colorblind),
        GetFeatureColor(InterpretedFeatureKind.Stairs, colorblind),
        GetFeatureColor(InterpretedFeatureKind.Ramp, colorblind),
        GetFeatureColor(InterpretedFeatureKind.Doorway, colorblind),
        GetFeatureColor(InterpretedFeatureKind.Window, colorblind),
    };

    /// <summary>Return every <see cref="SurfaceClass"/> and <see cref="InterpretedFeatureKind"/> legend entry.</summary>
    public static IReadOnlyList<UnderstandClassColor> GetAllClassColors(bool colorblind = false)
    {
        var list = new List<UnderstandClassColor>(AllSurfaceClasses.Count + AllFeatureKinds.Count);
        for (int i = 0; i < AllSurfaceClasses.Count; i++)
            list.Add(GetSurfaceColor(AllSurfaceClasses[i], colorblind));
        for (int i = 0; i < AllFeatureKinds.Count; i++)
            list.Add(GetFeatureColor(AllFeatureKinds[i], colorblind));
        return list;
    }

    /// <summary>Plain-English label for a <see cref="RoomRole"/> shown in dropdowns and tooltips.</summary>
    public static string RoomRoleLabel(RoomRole role) => role switch
    {
        RoomRole.Arena => "Arena",
        RoomRole.Hall => "Hall",
        RoomRole.Corridor => "Corridor",
        RoomRole.Courtyard => "Courtyard",
        RoomRole.Alcove => "Alcove",
        RoomRole.Tower => "Tower",
        RoomRole.Pit => "Pit",
        RoomRole.SpawnRoom => "Spawn Room",
        _ => role.ToString(),
    };

    // =============================================================================================
    //  Snapshot, Room Rows, Question Cards, and Summary Stats
    // =============================================================================================

    /// <summary>Build a complete immutable <see cref="UnderstandViewSnapshot"/> for <paramref name="map"/>.</summary>
    public static UnderstandViewSnapshot BuildSnapshot(
        InterpretedMap? map,
        VmapDocument? doc = null,
        bool colorblind = false)
    {
        if (map is null)
        {
            return new UnderstandViewSnapshot(
                Fingerprint: string.Empty,
                Summary: BuildSummaryStats(null),
                PrimaryLegend: GetPrimaryLegendEntries(colorblind),
                AllClassColors: GetAllClassColors(colorblind),
                Rooms: Array.Empty<UnderstandRoomRow>(),
                Questions: Array.Empty<UnderstandQuestionCard>(),
                MinZ: 0f,
                MaxZ: 256f,
                DefaultCutawayZ: 192f);
        }

        string fingerprint = map.ComputeFingerprint();
        UnderstandSummaryStats summary = BuildSummaryStats(map);
        IReadOnlyList<UnderstandRoomRow> rooms = BuildRoomRows(map, doc);
        IReadOnlyList<UnderstandQuestionCard> questions = BuildQuestionCards(map);
        ComputeVerticalRange(map, out float minZ, out float maxZ, out float defaultCutawayZ);

        return new UnderstandViewSnapshot(
            Fingerprint: fingerprint,
            Summary: summary,
            PrimaryLegend: GetPrimaryLegendEntries(colorblind),
            AllClassColors: GetAllClassColors(colorblind),
            Rooms: rooms,
            Questions: questions,
            MinZ: minZ,
            MaxZ: maxZ,
            DefaultCutawayZ: defaultCutawayZ);
    }

    /// <summary>Summarize every <see cref="InterpretedRoom"/> into an ordered list of <see cref="UnderstandRoomRow"/>s.</summary>
    public static IReadOnlyList<UnderstandRoomRow> BuildRoomRows(InterpretedMap? map, VmapDocument? doc = null)
    {
        if (map is null || map.Rooms.Count == 0)
            return Array.Empty<UnderstandRoomRow>();

        var surfaceCounts = new Dictionary<int, int>();
        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            if (s.Ignored || s.RoomId <= 0)
                continue;
            surfaceCounts[s.RoomId] = surfaceCounts.TryGetValue(s.RoomId, out int c) ? c + 1 : 1;
        }

        var featureCounts = new Dictionary<int, int>();
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            if (f.Ignored || f.RoomId <= 0)
                continue;
            featureCounts[f.RoomId] = featureCounts.TryGetValue(f.RoomId, out int c) ? c + 1 : 1;
        }

        var entityCounts = new Dictionary<int, int>();
        for (int i = 0; i < map.Entities.Count; i++)
        {
            InterpretedEntityAttachment e = map.Entities[i];
            if (e.RoomId <= 0)
                continue;
            entityCounts[e.RoomId] = entityCounts.TryGetValue(e.RoomId, out int c) ? c + 1 : 1;
        }

        var rows = new List<UnderstandRoomRow>(map.Rooms.Count);
        for (int i = 0; i < map.Rooms.Count; i++)
        {
            InterpretedRoom room = map.Rooms[i];
            string key = string.IsNullOrWhiteSpace(room.Key) ? RoomKeyFor(room.Id) : room.Key;
            string displayName = string.IsNullOrWhiteSpace(room.Name)
                ? string.Create(CultureInfo.InvariantCulture, $"Room {room.Id}")
                : room.Name;

            surfaceCounts.TryGetValue(room.Id, out int sCount);
            featureCounts.TryGetValue(room.Id, out int fCount);
            entityCounts.TryGetValue(room.Id, out int eCount);

            Vector3 center = room.Center;
            Vector3 size = room.Size;
            Vector3 focusPos = ComputeRoomFocusTarget(room);

            DecorCorrection? corr = doc?.Decor.FindCorrection(key);
            bool hasCustom = corr is not null
                && (!string.IsNullOrWhiteSpace(corr.RoomName) || !string.IsNullOrWhiteSpace(corr.RoomRole));

            string dims = string.Create(
                CultureInfo.InvariantCulture,
                $"{MathF.Max(0f, size.X):0} × {MathF.Max(0f, size.Y):0}, {MathF.Max(0f, size.Z):0}h");

            string detail = string.Create(
                CultureInfo.InvariantCulture,
                $"{dims} · {CountWord(sCount, "surface", "surfaces")} · {CountWord(fCount, "feature", "features")} · {CountWord(eCount, "entity", "entities")}");

            rows.Add(new UnderstandRoomRow(
                RoomId: room.Id,
                RoomKey: key,
                DisplayName: displayName,
                Role: room.Role,
                SurfaceCount: sCount,
                FeatureCount: fCount,
                EntityCount: eCount,
                BoundsMin: room.BoundsMin,
                BoundsMax: room.BoundsMax,
                BoundsCenter: center,
                FocusTargetPos: focusPos,
                FloorZ: room.FloorZ,
                CeilingZ: room.CeilingZ,
                HasCustomNameOrRole: hasCustom,
                Ignored: room.Ignored,
                DimensionsLabel: dims,
                SummaryDetail: detail));
        }

        return rows;
    }

    /// <summary>Wrap every open <see cref="MapInterpretationQuestion"/> into a clickable <see cref="UnderstandQuestionCard"/>.</summary>
    public static IReadOnlyList<UnderstandQuestionCard> BuildQuestionCards(InterpretedMap? map)
    {
        if (map is null || map.Questions.Count == 0)
            return Array.Empty<UnderstandQuestionCard>();

        var cards = new List<UnderstandQuestionCard>(map.Questions.Count);
        for (int i = 0; i < map.Questions.Count; i++)
        {
            MapInterpretationQuestion q = map.Questions[i];
            var chips = new List<UnderstandQuestionAnswerChip>();

            if (q.CorrectionOptions is { Count: > 0 })
            {
                bool assignedPrimary = false;
                for (int k = 0; k < q.CorrectionOptions.Count; k++)
                {
                    MapCorrectionOption opt = q.CorrectionOptions[k];
                    bool isPrimary = !assignedPrimary && !opt.Ignore;
                    if (isPrimary)
                        assignedPrimary = true;

                    chips.Add(new UnderstandQuestionAnswerChip(
                        Label: string.IsNullOrWhiteSpace(opt.Label) ? FallbackChipLabel(opt) : opt.Label,
                        TargetKey: q.TargetKey,
                        OverrideClass: opt.OverrideClass ?? string.Empty,
                        RoomRole: opt.RoomRole ?? string.Empty,
                        Ignore: opt.Ignore,
                        IsPrimary: isPrimary));
                }
            }
            else
            {
                chips.Add(new UnderstandQuestionAnswerChip("This is a Doorway", q.TargetKey, nameof(InterpretedFeatureKind.Doorway), "", Ignore: false, IsPrimary: true));
                chips.Add(new UnderstandQuestionAnswerChip("This is a Window", q.TargetKey, nameof(InterpretedFeatureKind.Window), "", Ignore: false));
                chips.Add(new UnderstandQuestionAnswerChip("This is a Pillar", q.TargetKey, nameof(InterpretedFeatureKind.Pillar), "", Ignore: false));
                chips.Add(new UnderstandQuestionAnswerChip("Ignore", q.TargetKey, "", "", Ignore: true));
            }

            cards.Add(new UnderstandQuestionCard(
                QuestionId: q.Id,
                TargetKey: q.TargetKey,
                Prompt: q.Prompt,
                WorldPos: q.WorldPos,
                FocusTargetPos: q.FocusTargetPos,
                Confidence: q.Confidence,
                AnswerChips: chips));
        }

        return cards;
    }

    /// <summary>Compute aggregated room/surface/feature/question counts and a plain-English readiness message.</summary>
    public static UnderstandSummaryStats BuildSummaryStats(InterpretedMap? map)
    {
        var surfacesByClass = new Dictionary<SurfaceClass, int>(AllSurfaceClasses.Count);
        for (int i = 0; i < AllSurfaceClasses.Count; i++)
            surfacesByClass[AllSurfaceClasses[i]] = 0;

        var featuresByKind = new Dictionary<InterpretedFeatureKind, int>(AllFeatureKinds.Count);
        for (int i = 0; i < AllFeatureKinds.Count; i++)
            featuresByKind[AllFeatureKinds[i]] = 0;

        if (map is null)
        {
            return new UnderstandSummaryStats(
                TotalRooms: 0,
                IgnoredRooms: 0,
                TotalSurfaces: 0,
                TotalFeatures: 0,
                TotalEntities: 0,
                UnresolvedQuestionCount: 0,
                UsedSpawnSeeds: false,
                SurfacesByClass: surfacesByClass,
                FeaturesByKind: featuresByKind,
                ReadinessMessage: "Map not yet understood — click Re-read Map");
        }

        int activeRooms = 0;
        int ignoredRooms = 0;
        for (int i = 0; i < map.Rooms.Count; i++)
        {
            if (map.Rooms[i].Ignored)
                ignoredRooms++;
            else
                activeRooms++;
        }

        int totalSurfaces = 0;
        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            if (s.Ignored)
                continue;
            totalSurfaces++;
            surfacesByClass[s.Class] = surfacesByClass.TryGetValue(s.Class, out int c) ? c + 1 : 1;
        }

        int totalFeatures = 0;
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            if (f.Ignored)
                continue;
            totalFeatures++;
            featuresByKind[f.Kind] = featuresByKind.TryGetValue(f.Kind, out int c) ? c + 1 : 1;
        }

        int openQuestions = map.Questions.Count;
        string readiness = FormatReadinessMessage(activeRooms, totalSurfaces, featuresByKind, openQuestions);

        return new UnderstandSummaryStats(
            TotalRooms: activeRooms,
            IgnoredRooms: ignoredRooms,
            TotalSurfaces: totalSurfaces,
            TotalFeatures: totalFeatures,
            TotalEntities: map.Entities.Count,
            UnresolvedQuestionCount: openQuestions,
            UsedSpawnSeeds: map.UsedSpawnSeeds,
            SurfacesByClass: surfacesByClass,
            FeaturesByKind: featuresByKind,
            ReadinessMessage: readiness);
    }

    /// <summary>Compute map vertical Z bounds and a sensible initial cutaway ceiling height.</summary>
    public static void ComputeVerticalRange(
        InterpretedMap? map,
        out float minZ,
        out float maxZ,
        out float defaultCutawayZ)
    {
        if (map is null)
        {
            minZ = 0f;
            maxZ = 256f;
            defaultCutawayZ = 192f;
            return;
        }

        float lo = float.MaxValue;
        float hi = float.MinValue;

        for (int i = 0; i < map.Rooms.Count; i++)
        {
            lo = MathF.Min(lo, map.Rooms[i].BoundsMin.Z);
            hi = MathF.Max(hi, map.Rooms[i].BoundsMax.Z);
        }
        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            lo = MathF.Min(lo, map.Surfaces[i].BoundsMin.Z);
            hi = MathF.Max(hi, map.Surfaces[i].BoundsMax.Z);
        }
        if (lo > hi)
        {
            lo = map.Voxels.WorldMin.Z;
            hi = map.Voxels.WorldMax.Z;
        }
        if (!float.IsFinite(lo) || !float.IsFinite(hi) || hi - lo < 16f)
        {
            minZ = 0f;
            maxZ = 256f;
            defaultCutawayZ = 192f;
            return;
        }

        minZ = MathF.Floor(lo);
        maxZ = MathF.Ceiling(hi);
        // Place the default cutaway slice just beneath the ceiling so upper rooms open cleanly from above.
        float span = maxZ - minZ;
        float margin = Math.Clamp(span * 0.14f, 16f, 48f);
        defaultCutawayZ = MathF.Round(Math.Clamp(maxZ - margin, minZ + 16f, maxZ));
    }

    // =============================================================================================
    //  Undoable Correction Op Builders (persisted in doc.Decor.Corrections)
    // =============================================================================================

    /// <summary>Canonical correction key for room <paramref name="roomId"/> (<c>"room:N"</c>).</summary>
    public static string RoomKeyFor(int roomId)
    {
        if (roomId <= 0)
            throw new ArgumentOutOfRangeException(nameof(roomId), roomId, "Room id must be positive.");
        return string.Create(CultureInfo.InvariantCulture, $"room:{roomId}");
    }

    /// <summary>
    /// Build a single undoable <see cref="SetDecorCorrectionOp"/> renaming room <paramref name="roomId"/> while
    /// preserving any existing role/class/ignore correction fields on that room.
    /// </summary>
    public static SetDecorCorrectionOp BuildRenameRoomOp(VmapDocument? doc, int roomId, string newName)
    {
        string key = RoomKeyFor(roomId);
        string trimmedName = newName?.Trim() ?? string.Empty;
        DecorCorrection? existing = doc?.Decor.FindCorrection(key);

        string overrideClass = existing?.OverrideClass ?? string.Empty;
        string roomRole = existing?.RoomRole ?? string.Empty;
        bool ignore = existing?.Ignore ?? false;

        if (trimmedName.Length == 0 && overrideClass.Length == 0 && roomRole.Length == 0 && !ignore)
            return new SetDecorCorrectionOp(key, remove: true);

        return new SetDecorCorrectionOp(
            targetKey: key,
            overrideClass: overrideClass,
            roomName: trimmedName,
            roomRole: roomRole,
            ignore: ignore);
    }

    /// <summary>
    /// Build a single undoable <see cref="SetDecorCorrectionOp"/> assigning <paramref name="role"/> to room
    /// <paramref name="roomId"/> while preserving any existing custom room name or ignore flag.
    /// </summary>
    public static SetDecorCorrectionOp BuildSetRoomRoleOp(VmapDocument? doc, int roomId, RoomRole role)
    {
        string key = RoomKeyFor(roomId);
        DecorCorrection? existing = doc?.Decor.FindCorrection(key);

        return new SetDecorCorrectionOp(
            targetKey: key,
            overrideClass: existing?.OverrideClass ?? string.Empty,
            roomName: existing?.RoomName ?? string.Empty,
            roomRole: role.ToString(),
            ignore: existing?.Ignore ?? false);
    }

    /// <summary>
    /// Build a single undoable <see cref="SetDecorCorrectionOp"/> reclassifying a feature or surface target
    /// (<c>"feature:pillar:1"</c>, <c>"run:wall:3"</c>, <c>"brush:42"</c>) to <paramref name="newClass"/>.
    /// </summary>
    public static SetDecorCorrectionOp BuildReclassifyFeatureOp(VmapDocument? doc, string targetKey, string newClass)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
            throw new ArgumentException("Target key cannot be empty.", nameof(targetKey));
        if (string.IsNullOrWhiteSpace(newClass))
            throw new ArgumentException("Override class cannot be empty.", nameof(newClass));

        string key = targetKey.Trim();
        string cls = newClass.Trim();
        DecorCorrection? existing = doc?.Decor.FindCorrection(key);

        return new SetDecorCorrectionOp(
            targetKey: key,
            overrideClass: cls,
            roomName: existing?.RoomName ?? string.Empty,
            roomRole: existing?.RoomRole ?? string.Empty,
            ignore: false);
    }

    /// <summary>
    /// Build a single undoable <see cref="SetDecorCorrectionOp"/> toggling whether procedural decoration ignores
    /// <paramref name="targetKey"/> while preserving any custom name, role, or class override.
    /// </summary>
    public static SetDecorCorrectionOp BuildIgnoreTargetOp(VmapDocument? doc, string targetKey, bool ignore)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
            throw new ArgumentException("Target key cannot be empty.", nameof(targetKey));

        string key = targetKey.Trim();
        DecorCorrection? existing = doc?.Decor.FindCorrection(key);

        string overrideClass = existing?.OverrideClass ?? string.Empty;
        string roomName = existing?.RoomName ?? string.Empty;
        string roomRole = existing?.RoomRole ?? string.Empty;

        if (!ignore && overrideClass.Length == 0 && roomName.Length == 0 && roomRole.Length == 0)
            return new SetDecorCorrectionOp(key, remove: true);

        return new SetDecorCorrectionOp(
            targetKey: key,
            overrideClass: overrideClass,
            roomName: roomName,
            roomRole: roomRole,
            ignore: ignore);
    }

    /// <summary>Build an undoable op removing any saved correction on <paramref name="targetKey"/>.</summary>
    public static SetDecorCorrectionOp BuildClearCorrectionOp(string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
            throw new ArgumentException("Target key cannot be empty.", nameof(targetKey));
        return new SetDecorCorrectionOp(targetKey.Trim(), remove: true);
    }

    /// <summary>Build a single undoable <see cref="SetDecorCorrectionOp"/> answering a <see cref="MapInterpretationQuestion"/>.</summary>
    public static SetDecorCorrectionOp BuildAnswerQuestionOp(
        VmapDocument? doc,
        MapInterpretationQuestion question,
        MapCorrectionOption option)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(option);

        var chip = new UnderstandQuestionAnswerChip(
            Label: option.Label,
            TargetKey: question.TargetKey,
            OverrideClass: option.OverrideClass ?? string.Empty,
            RoomRole: option.RoomRole ?? string.Empty,
            Ignore: option.Ignore);
        return BuildCorrectionOpFromChip(doc, chip);
    }

    internal static SetDecorCorrectionOp BuildCorrectionOpFromChip(
        VmapDocument? doc,
        UnderstandQuestionAnswerChip chip)
    {
        ArgumentNullException.ThrowIfNull(chip);
        string key = chip.TargetKey?.Trim() ?? string.Empty;
        DecorCorrection? existing = doc?.Decor.FindCorrection(key);

        string overrideClass = !string.IsNullOrWhiteSpace(chip.OverrideClass)
            ? chip.OverrideClass.Trim()
            : existing?.OverrideClass ?? string.Empty;
        string roomRole = !string.IsNullOrWhiteSpace(chip.RoomRole)
            ? chip.RoomRole.Trim()
            : existing?.RoomRole ?? string.Empty;
        string roomName = existing?.RoomName ?? string.Empty;
        bool ignore = chip.Ignore;

        return new SetDecorCorrectionOp(
            targetKey: key,
            overrideClass: overrideClass,
            roomName: roomName,
            roomRole: roomRole,
            ignore: ignore);
    }

    // =============================================================================================
    //  "This is a…" Quick Correction Bar Helpers
    // =============================================================================================

    /// <summary>Return clickable reclassification choices for the quick correction bar.</summary>
    public static IReadOnlyList<QuickCorrectionChoice> GetQuickCorrectionChoices(
        bool isSurface,
        bool currentlyIgnored = false,
        bool colorblind = false)
    {
        var list = new List<QuickCorrectionChoice>();
        if (isSurface)
        {
            for (int i = 0; i < AllSurfaceClasses.Count; i++)
            {
                UnderstandClassColor c = GetSurfaceColor(AllSurfaceClasses[i], colorblind);
                list.Add(new QuickCorrectionChoice(c.Label, AllSurfaceClasses[i].ToString(), Ignore: false, c.Color));
            }
        }
        else
        {
            InterpretedFeatureKind[] quickKinds =
            {
                InterpretedFeatureKind.Doorway,
                InterpretedFeatureKind.Window,
                InterpretedFeatureKind.Pillar,
                InterpretedFeatureKind.Stairs,
                InterpretedFeatureKind.Ramp,
                InterpretedFeatureKind.Cover,
                InterpretedFeatureKind.Bay,
                InterpretedFeatureKind.Alcove,
            };
            for (int i = 0; i < quickKinds.Length; i++)
            {
                UnderstandClassColor c = GetFeatureColor(quickKinds[i], colorblind);
                list.Add(new QuickCorrectionChoice(c.Label, quickKinds[i].ToString(), Ignore: false, c.Color));
            }
        }

        list.Add(new QuickCorrectionChoice(
            Label: currentlyIgnored ? "Restore" : "Ignore",
            OverrideClass: string.Empty,
            Ignore: !currentlyIgnored,
            Color: new UnderstandRgba(0.62f, 0.67f, 0.76f)));

        return list;
    }

    /// <summary>Resolve a target key (<c>"feature:..."</c> or <c>"run:..."</c>) to a <see cref="QuickCorrectionTarget"/>.</summary>
    public static QuickCorrectionTarget? FindTargetByKey(InterpretedMap? map, string? targetKey)
    {
        if (map is null || string.IsNullOrWhiteSpace(targetKey))
            return null;

        string key = targetKey.Trim();
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            if (string.Equals(f.TargetKey, key, StringComparison.OrdinalIgnoreCase))
                return ToTarget(f);
        }

        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            if (string.Equals(s.TargetKey, key, StringComparison.OrdinalIgnoreCase))
                return ToTarget(s);
        }

        return null;
    }

    /// <summary>Resolve a clicked brush ID to the owning feature or surface run for quick correction.</summary>
    public static QuickCorrectionTarget? FindTargetByBrushId(InterpretedMap? map, int brushId)
    {
        if (map is null)
            return null;

        // Features take priority over generic surfaces because pillars/stairs/ramps are higher-level readings.
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            for (int b = 0; b < f.SourceBrushIds.Count; b++)
            {
                if (f.SourceBrushIds[b] == brushId)
                    return ToTarget(f);
            }
        }

        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            for (int b = 0; b < s.SourceBrushIds.Count; b++)
            {
                if (s.SourceBrushIds[b] == brushId)
                    return ToTarget(s);
            }
        }

        return null;
    }

    /// <summary>Find the nearest interpreted feature or surface run to a 3D world-space click point.</summary>
    public static QuickCorrectionTarget? FindTargetAt(
        InterpretedMap? map,
        Vector3 worldPos,
        float maxDistance = 64f)
    {
        if (map is null)
            return null;

        float bestDistSq = maxDistance * maxDistance;
        QuickCorrectionTarget? best = null;

        // Prefer features first when a click lands directly on or near a pillar/doorway/window/stairs/ramp.
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            Vector3 clamped = Vector3.Clamp(worldPos, f.BoundsMin, f.BoundsMax);
            float d2 = Vector3.DistanceSquared(worldPos, clamped);
            if (d2 <= bestDistSq)
            {
                bestDistSq = d2;
                best = ToTarget(f);
            }
        }

        if (best is not null && bestDistSq <= 16f * 16f)
            return best;

        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            Vector3 clamped = Vector3.Clamp(worldPos, s.BoundsMin, s.BoundsMax);
            float d2 = Vector3.DistanceSquared(worldPos, clamped);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = ToTarget(s);
            }
        }

        return best;
    }

    // =============================================================================================
    //  Internal Helpers
    // =============================================================================================

    private static QuickCorrectionTarget ToTarget(InterpretedFeature f)
    {
        string kindLabel = GetFeatureColor(f.Kind).Label;
        string display = string.Create(CultureInfo.InvariantCulture, $"{kindLabel} #{f.Id} (Room {f.RoomId})");
        return new QuickCorrectionTarget(
            TargetKey: f.TargetKey,
            DisplayLabel: display,
            CurrentClass: f.Kind.ToString(),
            IsSurface: false,
            IsIgnored: f.Ignored,
            WorldPos: f.Center,
            BoundsMin: f.BoundsMin,
            BoundsMax: f.BoundsMax);
    }

    private static QuickCorrectionTarget ToTarget(InterpretedSurfaceRun s)
    {
        string clsLabel = GetSurfaceColor(s.Class).Label;
        string display = string.Create(CultureInfo.InvariantCulture, $"{clsLabel} run #{s.Id} (Room {s.RoomId})");
        return new QuickCorrectionTarget(
            TargetKey: s.TargetKey,
            DisplayLabel: display,
            CurrentClass: s.Class.ToString(),
            IsSurface: true,
            IsIgnored: s.Ignored,
            WorldPos: s.Center,
            BoundsMin: s.BoundsMin,
            BoundsMax: s.BoundsMax);
    }

    private static Vector3 ComputeRoomFocusTarget(InterpretedRoom room)
    {
        Vector3 center = room.Center;
        Vector3 size = room.Size;
        float horizSpan = MathF.Max(MathF.Max(size.X, size.Y), 192f);
        float pullBack = Math.Clamp(horizSpan * 0.55f, 128f, 384f);
        float liftZ = Math.Clamp(size.Z * 0.35f, 48f, 160f);
        return center + new Vector3(-pullBack * 0.72f, -pullBack * 0.62f, liftZ);
    }

    private static string FormatReadinessMessage(
        int activeRooms,
        int totalSurfaces,
        IReadOnlyDictionary<InterpretedFeatureKind, int> featuresByKind,
        int openQuestions)
    {
        if (activeRooms == 0 && totalSurfaces == 0)
            return "Map not yet understood — add sealed geometry or click Re-read Map";

        var parts = new List<string>(6);
        if (activeRooms > 0)
            parts.Add(CountWord(activeRooms, "room", "rooms"));

        int doorways = featuresByKind.TryGetValue(InterpretedFeatureKind.Doorway, out int d) ? d : 0;
        int pillars = featuresByKind.TryGetValue(InterpretedFeatureKind.Pillar, out int p) ? p : 0;
        int windows = featuresByKind.TryGetValue(InterpretedFeatureKind.Window, out int w) ? w : 0;
        int stairs = featuresByKind.TryGetValue(InterpretedFeatureKind.Stairs, out int st) ? st : 0;
        int ramps = featuresByKind.TryGetValue(InterpretedFeatureKind.Ramp, out int rm) ? rm : 0;

        if (doorways > 0) parts.Add(CountWord(doorways, "doorway", "doorways"));
        if (pillars > 0) parts.Add(CountWord(pillars, "pillar", "pillars"));
        if (windows > 0) parts.Add(CountWord(windows, "window", "windows"));
        if (stairs > 0) parts.Add(CountWord(stairs, "stair", "stairs"));
        if (ramps > 0) parts.Add(CountWord(ramps, "ramp", "ramps"));

        if (parts.Count == 0 && totalSurfaces > 0)
            parts.Add(CountWord(totalSurfaces, "surface", "surfaces"));

        string counts = string.Join(", ", parts);
        string questionTail = openQuestions switch
        {
            0 => "ready to style",
            1 => "1 quick question",
            _ => string.Create(CultureInfo.InvariantCulture, $"{openQuestions} quick questions"),
        };

        return $"Map understood: {counts} · {questionTail}";
    }

    private static string FallbackChipLabel(MapCorrectionOption opt)
    {
        if (opt.Ignore)
            return "Ignore";
        if (!string.IsNullOrWhiteSpace(opt.OverrideClass))
            return $"This is a {opt.OverrideClass}";
        if (!string.IsNullOrWhiteSpace(opt.RoomRole))
            return opt.RoomRole;
        return "Confirm";
    }

    private static string CountWord(int count, string singular, string plural)
        => string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? singular : plural)}");
}
