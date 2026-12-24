using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using VortexArena.Formats;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Viewport visual comparison &amp; fairness diagnostic mode for the Decorate workspace
/// (backlog D14 &amp; D17, overhaul plan §11.4, Mockup 10).
/// </summary>
public enum DecorCompareMode
{
    /// <summary>Full theme geometry, colour-graded/weathered surfaces, theme lights, sky, and fog visible.</summary>
    Decorated = 0,

    /// <summary>Hold-C instant compare: hides decoration and restores original map lighting/sky/fog with zero re-solve.</summary>
    OriginalHoldC = 1,

    /// <summary>Alias for <see cref="OriginalHoldC"/> used by workspace UI panels.</summary>
    HoldOriginal = OriginalHoldC,

    /// <summary>V-key split-wipe compare: screen-space divider showing Original (left) and Decorated (right).</summary>
    SplitWipeV = 2,

    /// <summary>Alias for <see cref="SplitWipeV"/> used by workspace UI panels.</summary>
    SplitWipe = SplitWipeV,

    /// <summary>D14 "What is solid" collision diagnostic: flat-shaded solid world with non-solid decoration ghosted/hidden.</summary>
    SolidCollisionView = 3,
}

/// <summary>
/// Pure Godot-free state machine managing <see cref="DecorCompareMode"/> transitions, split-wipe position,
/// and Hold-C return behavior (backlog D14 &amp; D17, Mockup 10).
/// </summary>
public sealed class DecorCompareState
{
    public const float MinSplitX = 0.02f;
    public const float MaxSplitX = 0.98f;
    public const float DefaultSplitX = 0.5f;

    public DecorCompareMode ActiveMode { get; private set; } = DecorCompareMode.Decorated;

    /// <summary>Mode to restore when releasing Hold-C (never <see cref="DecorCompareMode.OriginalHoldC"/>).</summary>
    public DecorCompareMode ReturnMode { get; private set; } = DecorCompareMode.Decorated;

    /// <summary>Normalized horizontal split position in <c>[0.02, 0.98]</c> (0 = far left, 1 = far right).</summary>
    public float SplitX { get; private set; } = DefaultSplitX;

    /// <summary>True when generated kit decoration meshes should be visible in the 3D scene.</summary>
    public bool ShowsDecorGeometry => ActiveMode is DecorCompareMode.Decorated or DecorCompareMode.SplitWipeV;

    /// <summary>True when surface re-texturing / weathering overlays should be visible.</summary>
    public bool ShowsSurfaceOverlays => ActiveMode is DecorCompareMode.Decorated or DecorCompareMode.SplitWipeV;

    /// <summary>True when theme atmosphere (sky, sun, ambient, fog, dynamic preview lights) should be active.</summary>
    public bool UsesThemeAtmosphere => ActiveMode is DecorCompareMode.Decorated or DecorCompareMode.SplitWipeV;

    /// <summary>True when the screen-space split-wipe shader clip and divider handle are active.</summary>
    public bool UsesSplitWipe => ActiveMode == DecorCompareMode.SplitWipeV;

    /// <summary>True when the D14 "What is solid" diagnostic overlay is active.</summary>
    public bool ShowsSolidDiagnostic => ActiveMode == DecorCompareMode.SolidCollisionView;

    /// <summary>Plain-English banner text displayed for the active compare mode (Mockup 10).</summary>
    public string StatusBannerText => ActiveMode switch
    {
        DecorCompareMode.OriginalHoldC => "Comparing: Original (release C to return)",
        DecorCompareMode.SplitWipeV => "Split compare — drag divider or press V to exit",
        DecorCompareMode.SolidCollisionView => "What is solid — Decoration is visual only",
        _ => string.Empty,
    };

    /// <summary>Clamp a raw split-wipe coordinate into <c>[0.02, 0.98]</c>, replacing non-finite inputs with 0.5.</summary>
    public static float ClampSplitX(float splitX)
        => float.IsFinite(splitX) ? Math.Clamp(splitX, MinSplitX, MaxSplitX) : DefaultSplitX;

    /// <summary>Transition directly to <paramref name="mode"/> and optionally update <see cref="SplitX"/>.</summary>
    public bool SetMode(DecorCompareMode mode, float? splitX = null)
    {
        float nextSplit = splitX.HasValue ? ClampSplitX(splitX.Value) : SplitX;
        bool changed = ActiveMode != mode || MathF.Abs(SplitX - nextSplit) > 1e-5f;

        if (mode == DecorCompareMode.OriginalHoldC)
        {
            if (ActiveMode != DecorCompareMode.OriginalHoldC)
                ReturnMode = ActiveMode;
        }
        else
        {
            ReturnMode = mode;
        }

        ActiveMode = mode;
        SplitX = nextSplit;
        return changed;
    }

    /// <summary>Enter <see cref="DecorCompareMode.OriginalHoldC"/> while remembering the prior mode to return to.</summary>
    public bool BeginHoldC()
    {
        if (ActiveMode == DecorCompareMode.OriginalHoldC)
            return false;
        ReturnMode = ActiveMode;
        ActiveMode = DecorCompareMode.OriginalHoldC;
        return true;
    }

    /// <summary>Release Hold-C and return cleanly to <see cref="ReturnMode"/>.</summary>
    public bool EndHoldC()
    {
        if (ActiveMode != DecorCompareMode.OriginalHoldC)
            return false;
        ActiveMode = ReturnMode == DecorCompareMode.OriginalHoldC
            ? DecorCompareMode.Decorated
            : ReturnMode;
        return true;
    }

    /// <summary>Toggle V-key split-wipe mode on or off (returning to <see cref="DecorCompareMode.Decorated"/> when disabled).</summary>
    public DecorCompareMode ToggleSplitWipe(float? splitX = null)
    {
        if (ActiveMode == DecorCompareMode.SplitWipeV)
            SetMode(DecorCompareMode.Decorated);
        else
            SetMode(DecorCompareMode.SplitWipeV, splitX);
        return ActiveMode;
    }

    /// <summary>Toggle D14 "What is solid" collision diagnostic mode on or off.</summary>
    public DecorCompareMode ToggleSolidView()
    {
        SetMode(ActiveMode == DecorCompareMode.SolidCollisionView
            ? DecorCompareMode.Decorated
            : DecorCompareMode.SolidCollisionView);
        return ActiveMode;
    }

    /// <summary>Update <see cref="SplitX"/> without altering <see cref="ActiveMode"/>.</summary>
    public bool SetSplitX(float splitX)
    {
        float clamped = ClampSplitX(splitX);
        if (MathF.Abs(SplitX - clamped) <= 1e-5f)
            return false;
        SplitX = clamped;
        return true;
    }

    /// <summary>Reset back to <see cref="DecorCompareMode.Decorated"/> with centered split handle.</summary>
    public void Reset()
    {
        ActiveMode = DecorCompareMode.Decorated;
        ReturnMode = DecorCompareMode.Decorated;
        SplitX = DefaultSplitX;
    }
}

// =================================================================================================
//  D17 Lighting & Atmosphere Preview / Bake Configuration (Godot-free)
// =================================================================================================

/// <summary>Emitter kind mapping cleanly onto <c>EditorLightBake.BakedLightKind</c> without referencing Godot.</summary>
public enum DecorBakeLightKind
{
    Point = 0,
    Spot = 1,
    Area = 2,
    Sun = 3,
}

/// <summary>
/// One budgeted real-time preview light ready to spawn as a Godot <c>OmniLight3D</c> in <c>DecorRenderer</c>.
/// </summary>
public sealed class DecorPreviewLight
{
    public string LightId { get; init; } = string.Empty;
    public string SourcePieceId { get; init; } = string.Empty;
    public int RoomId { get; init; }
    public DecorLightSourceKind SourceKind { get; init; }
    public bool IsStainedGlass { get; init; }
    public string PlainReason { get; init; } = string.Empty;

    public Vector3 PositionQuake { get; init; }
    public Vector3 PositionGodot { get; init; }
    public Vector3 DirectionQuake { get; init; }
    public Vector3 DirectionGodot { get; init; }

    /// <summary>Normalized sRGB colour in <c>[0, 1]</c>.</summary>
    public Vector3 ColorRgb { get; init; } = Vector3.One;

    /// <summary>Godot <c>LightEnergy</c> calibrated for immediate real-time preview.</summary>
    public float Energy { get; init; }

    /// <summary>Effective light reach in Quake/Godot units.</summary>
    public float RangeQuake { get; init; }

    /// <summary>Godot omni attenuation exponent (softer for stained glass and fairness fill, punchier for fixtures).</summary>
    public float Attenuation { get; init; }

    /// <summary>Deterministic priority score used to rank lights under <see cref="DecorLightingPreviewConfig.MaxDynamicPreviewLights"/>.</summary>
    public float PriorityScore { get; init; }
}

/// <summary>
/// Pure Godot-free bake light descriptor bridging <see cref="DecorSolvedLight"/> and <see cref="DecorVariantSpec"/>
/// into <c>EditorLightBake</c> / P3 lightmap baking and standard Vmap <c>light</c> entity exports.
/// </summary>
public sealed class DecorBakeLightDescriptor
{
    public string LightId { get; init; } = string.Empty;
    public string SourcePieceId { get; init; } = string.Empty;
    public int RoomId { get; init; }
    public DecorLightSourceKind SourceKind { get; init; }
    public DecorBakeLightKind BakeKind { get; init; } = DecorBakeLightKind.Point;
    public bool IsStainedGlass { get; init; }

    public Vector3 PositionQuake { get; init; }
    public Vector3 DirectionQuake { get; init; }

    /// <summary>Linear-space RGB colour expected by <c>EditorLightBake.BakedLight</c>.</summary>
    public Vector3 LinearColorRgb { get; init; } = Vector3.One;

    /// <summary>Normalized sRGB colour in <c>[0, 1]</c>.</summary>
    public Vector3 SrgbColorRgb { get; init; } = Vector3.One;

    /// <summary>q3map2-scale photon count for direct &amp; bounce lightmap baking.</summary>
    public float Photons { get; init; }

    /// <summary>Maximum trace range in Quake units (<see cref="float.MaxValue"/> for sun lights).</summary>
    public float RangeQuake { get; init; }

    /// <summary>Physical emitter radius in Quake units (non-zero for stained-glass window panels to cast soft penumbras).</summary>
    public float EmitterRadius { get; init; }

    /// <summary>Cosine of spot half-angle, or <c>-1</c> for non-spot lights.</summary>
    public float ConeCos { get; init; } = -1f;

    /// <summary>
    /// Convert this descriptor into Quake / <see cref="VmapEntity"/> <c>light</c> key/value fields
    /// (<c>classname</c>, <c>origin</c>, <c>light</c>, <c>_color</c>) for tooling or freeze export.
    /// </summary>
    public Dictionary<string, string> ToVmapLightFields()
    {
        const float q3PointScale = 7500f;
        float q3Intensity = BakeKind == DecorBakeLightKind.Sun
            ? Math.Clamp(Photons, 10f, 1000f)
            : Math.Clamp(Photons / q3PointScale, 5f, 1000f);

        var ic = CultureInfo.InvariantCulture;
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["classname"] = "light",
            ["origin"] = string.Create(ic, $"{PositionQuake.X:0.##} {PositionQuake.Y:0.##} {PositionQuake.Z:0.##}"),
            ["light"] = q3Intensity.ToString("0.##", ic),
            ["_color"] = string.Create(ic, $"{SrgbColorRgb.X:0.###} {SrgbColorRgb.Y:0.###} {SrgbColorRgb.Z:0.###}"),
        };
    }
}

/// <summary>
/// Deterministic lighting, sky, sun, ambient, and fog configuration derived from a <see cref="DecorSolution"/>
/// (backlog D17, overhaul plan §11.5 &amp; §11.8).
///
/// Produces both a budgeted list of real-time preview lights (prioritized by room coverage first, then
/// intensity &amp; reach so preview stays fast on huge maps) and the complete unbudgeted list of bake lights
/// (fixtures, stained-glass tinted window shafts, fairness fills, and theme sun) for background P3 lightmap baking.
/// </summary>
public sealed class DecorLightingPreviewConfig
{
    public const int DefaultMaxDynamicPreviewLights = 24;
    private const float BakeRangeCap = 1536f;

    public static DecorLightingPreviewConfig Empty { get; } = new();

    public bool KeepCustomLights { get; init; }
    public bool PreserveOriginalMapLights { get; init; }
    public int MaxDynamicPreviewLights { get; init; } = DefaultMaxDynamicPreviewLights;

    // ---- Atmosphere (Sky, Sun, Ambient, Fog) ----
    public bool HasSun { get; init; }
    public Vector3 SunColorRgb { get; init; } = Vector3.One;
    public float SunEnergy { get; init; }
    public Vector3 SunDirectionToSunQuake { get; init; } = Vector3.Normalize(new Vector3(0.5f, -0.3f, 0.81f));
    public Vector3 SunTravelDirectionQuake { get; init; } = -Vector3.Normalize(new Vector3(0.5f, -0.3f, 0.81f));
    public Vector3 SunTravelDirectionGodot { get; init; } = DecorMeshBatcher.QuakeToGodot(-Vector3.Normalize(new Vector3(0.5f, -0.3f, 0.81f)));

    public Vector3 AmbientColorRgb { get; init; } = new(0.86f, 0.86f, 1.0f);
    public float AmbientEnergy { get; init; } = 0.14f;

    public bool FogEnabled { get; init; }
    public Vector3 FogColorRgb { get; init; } = Vector3.Zero;
    public float FogDensity { get; init; }
    public float FogSkyAffect { get; init; } = 0.45f;

    public string SkyId { get; init; } = string.Empty;

    // ---- Budgeted Real-Time Preview & Complete P3 Bake Lights ----
    public IReadOnlyList<DecorPreviewLight> DynamicPreviewLights { get; init; } = Array.Empty<DecorPreviewLight>();
    public IReadOnlyList<DecorBakeLightDescriptor> BakeLights { get; init; } = Array.Empty<DecorBakeLightDescriptor>();
    public int TotalCandidateLightCount { get; init; }
    public int DroppedPreviewLightCount { get; init; }
    public int CoveredRoomCount { get; init; }

    /// <summary>
    /// Convert <paramref name="solution"/> into deterministic preview lighting, atmosphere, and P3 bake
    /// light descriptors.
    /// </summary>
    /// <param name="solution">Solved decoration output from <see cref="DecorSolver"/>.</param>
    /// <param name="keepCustomLights">
    /// When true, preserves the map's authored lights and suppresses theme fixture/stained-glass lights
    /// in authored rooms (or globally if <paramref name="authoredLightRoomIds"/> is null), while still
    /// keeping D14 <see cref="DecorLightSourceKind.FairnessFill"/> readability lights.
    /// </param>
    /// <param name="maxDynamicPreviewLights">Maximum real-time dynamic lights spawned for instant preview (default 24).</param>
    /// <param name="authoredLightRoomIds">Optional set of room IDs containing authored map lights.</param>
    /// <param name="brightnessScale">Optional live preview multiplier (default 1.0).</param>
    public static DecorLightingPreviewConfig Build(
        DecorSolution? solution,
        bool keepCustomLights = false,
        int maxDynamicPreviewLights = DefaultMaxDynamicPreviewLights,
        IReadOnlySet<int>? authoredLightRoomIds = null,
        float brightnessScale = 1f)
    {
        if (solution is null)
            return Empty;

        int budget = Math.Max(0, maxDynamicPreviewLights);
        float brightScale = float.IsFinite(brightnessScale) ? Math.Clamp(brightnessScale, 0.1f, 4f) : 1f;
        DecorVariantSpec variant = solution.EffectiveVariant ?? new DecorVariantSpec();

        // 1. Sun parameters
        Vector3 rawSun = SanitizeNonNegative(variant.SunColor);
        float rawSunMax = MaxChannel(rawSun);
        Vector3 toSun = SanitizeDirection(variant.SunDirection, new Vector3(0.5f, -0.3f, 0.81f));
        Vector3 travelQuake = -toSun;
        Vector3 travelGodot = DecorMeshBatcher.QuakeToGodot(travelQuake);
        bool hasSun = rawSunMax > 1e-4f;
        Vector3 sunHue = hasSun ? Vector3.Clamp(rawSun / rawSunMax, Vector3.Zero, Vector3.One) : Vector3.One;
        float sunEnergy = hasSun ? Math.Clamp(rawSunMax * brightScale, 0.05f, 4f) : 0f;

        // 2. Ambient parameters
        Vector3 rawAmbient = SanitizeNonNegative(variant.AmbientColor);
        float rawAmbMax = MaxChannel(rawAmbient);
        Vector3 ambHue = rawAmbMax > 1e-4f
            ? Vector3.Clamp(rawAmbient / rawAmbMax, Vector3.Zero, Vector3.One)
            : new Vector3(0.86f, 0.86f, 1f);
        float ambEnergy = rawAmbMax > 1e-4f
            ? Math.Clamp(rawAmbMax * brightScale, 0.02f, 2f)
            : 0f;

        // 3. Fog & sky parameters
        float rawFogDensity = float.IsFinite(variant.FogDensity) ? Math.Clamp(variant.FogDensity, 0f, 0.05f) : 0f;
        bool fogEnabled = rawFogDensity > 1e-6f;
        Vector3 fogColor = Vector3.Clamp(SanitizeNonNegative(variant.FogColor), Vector3.Zero, Vector3.One);
        string skyId = variant.SkyId?.Trim() ?? string.Empty;

        // 4. Filter eligible solved lights (respecting KeepCustomLights)
        var candidates = new List<DecorPreviewLight>(solution.Lights.Count);
        var bakeLights = new List<DecorBakeLightDescriptor>(solution.Lights.Count + (hasSun ? 1 : 0));

        if (hasSun && !keepCustomLights)
        {
            bakeLights.Add(new DecorBakeLightDescriptor
            {
                LightId = "light:theme:sun",
                SourcePieceId = string.Empty,
                RoomId = 0,
                SourceKind = DecorLightSourceKind.Fixture,
                BakeKind = DecorBakeLightKind.Sun,
                IsStainedGlass = false,
                PositionQuake = Vector3.Zero,
                DirectionQuake = toSun,
                SrgbColorRgb = sunHue,
                LinearColorRgb = SrgbToLinear(sunHue),
                Photons = sunEnergy * 150f,
                RangeQuake = float.MaxValue,
                EmitterRadius = 0f,
                ConeCos = -1f,
            });
        }

        for (int i = 0; i < solution.Lights.Count; i++)
        {
            DecorSolvedLight src = solution.Lights[i];
            if (src is null)
                continue;

            bool isFairness = src.SourceKind == DecorLightSourceKind.FairnessFill;
            if (keepCustomLights && !isFairness)
            {
                // Suppress theme fixtures/stained-glass in rooms with authored map lights (or globally when room set omitted).
                if (authoredLightRoomIds is null || authoredLightRoomIds.Contains(src.RoomId))
                    continue;
            }

            if (!IsFinite(src.Position) || !float.IsFinite(src.Intensity) || !float.IsFinite(src.Radius))
                continue;
            if (src.Intensity <= 1e-4f || src.Radius <= 1f)
                continue;

            Vector3 rawCol = SanitizeNonNegative(src.Color);
            float colMax = MaxChannel(rawCol);
            Vector3 hue = colMax > 1e-4f
                ? Vector3.Clamp(rawCol / colMax, Vector3.Zero, Vector3.One)
                : Vector3.One;
            float colorGain = colMax > 1e-4f ? colMax : 1f;
            float effIntensity = src.Intensity * colorGain * brightScale;
            float range = Math.Clamp(src.Radius, 48f, 2048f);

            bool isGlass = src.IsStainedGlass || src.SourceKind == DecorLightSourceKind.StainedGlass;
            Vector3 dirQuake = src.Direction.LengthSquared() > 1e-6f && IsFinite(src.Direction)
                ? Vector3.Normalize(src.Direction)
                : Vector3.Zero;

            float kindEnergyScale = src.SourceKind switch
            {
                DecorLightSourceKind.StainedGlass => 1.45f,
                DecorLightSourceKind.FairnessFill => 1.05f,
                _ => 1.60f,
            };
            float attenuation = src.SourceKind switch
            {
                DecorLightSourceKind.StainedGlass => 1.25f,
                DecorLightSourceKind.FairnessFill => 1.10f,
                _ => 1.60f,
            };
            float kindPriority = src.SourceKind switch
            {
                DecorLightSourceKind.FairnessFill => 1.35f,
                DecorLightSourceKind.StainedGlass => 1.15f,
                _ => 1.00f,
            };

            float energy = Math.Clamp(effIntensity * kindEnergyScale, 0.05f, 12f);
            float priorityScore = kindPriority * effIntensity * MathF.Sqrt(MathF.Max(16f, range));

            if (src.SourceKind != DecorLightSourceKind.Liquid) candidates.Add(new DecorPreviewLight
            {
                LightId = src.LightId,
                SourcePieceId = src.SourcePieceId,
                RoomId = src.RoomId,
                SourceKind = src.SourceKind,
                IsStainedGlass = isGlass,
                PlainReason = src.PlainReason,
                PositionQuake = src.Position,
                PositionGodot = DecorMeshBatcher.QuakeToGodot(src.Position),
                DirectionQuake = dirQuake,
                DirectionGodot = DecorMeshBatcher.QuakeToGodot(dirQuake),
                ColorRgb = hue,
                Energy = energy,
                RangeQuake = range,
                Attenuation = attenuation,
                PriorityScore = priorityScore,
            });

            // Every eligible light contributes to background P3 lightmap baking (no dynamic preview cap!).
            // Photons scale with intensity * radius^2 so q3map2's inverse-square falloff matches the solved radius.
            float bakePhotons = Math.Clamp(effIntensity * range * range * 1.10f, 400f, 12_000_000f);
            float bakeRange = Math.Min(BakeRangeCap, MathF.Max(range * 1.25f, MathF.Sqrt(bakePhotons)));
            DecorBakeLightKind bakeKind = isGlass && dirQuake.LengthSquared() > 0.25f
                ? DecorBakeLightKind.Area
                : DecorBakeLightKind.Point;
            float emitterRadius = isGlass ? Math.Clamp(range * 0.08f, 16f, 48f) : 0f;

            bakeLights.Add(new DecorBakeLightDescriptor
            {
                LightId = src.LightId,
                SourcePieceId = src.SourcePieceId,
                RoomId = src.RoomId,
                SourceKind = src.SourceKind,
                BakeKind = bakeKind,
                IsStainedGlass = isGlass,
                PositionQuake = src.Position,
                DirectionQuake = dirQuake,
                SrgbColorRgb = hue,
                LinearColorRgb = SrgbToLinear(hue),
                Photons = bakePhotons,
                RangeQuake = bakeRange,
                EmitterRadius = emitterRadius,
                ConeCos = -1f,
            });
        }

        // 5. Room-coverage-first round-robin priority budgeting for real-time preview lights
        List<DecorPreviewLight> selected = SelectBudgetedPreviewLights(candidates, budget, out int coveredRooms);

        return new DecorLightingPreviewConfig
        {
            KeepCustomLights = keepCustomLights,
            PreserveOriginalMapLights = keepCustomLights,
            MaxDynamicPreviewLights = budget,
            HasSun = hasSun,
            SunColorRgb = sunHue,
            SunEnergy = sunEnergy,
            SunDirectionToSunQuake = toSun,
            SunTravelDirectionQuake = travelQuake,
            SunTravelDirectionGodot = travelGodot,
            AmbientColorRgb = ambHue,
            AmbientEnergy = ambEnergy,
            FogEnabled = fogEnabled,
            FogColorRgb = fogColor,
            FogDensity = rawFogDensity,
            FogSkyAffect = 0.45f,
            SkyId = skyId,
            DynamicPreviewLights = selected,
            BakeLights = bakeLights,
            TotalCandidateLightCount = candidates.Count,
            DroppedPreviewLightCount = Math.Max(0, candidates.Count - selected.Count),
            CoveredRoomCount = coveredRooms,
        };
    }

    private static List<DecorPreviewLight> SelectBudgetedPreviewLights(
        List<DecorPreviewLight> candidates,
        int budget,
        out int coveredRoomCount)
    {
        coveredRoomCount = 0;
        if (candidates.Count == 0 || budget <= 0)
            return new List<DecorPreviewLight>();

        // Group deterministically by RoomId, sorting each room's lights by descending PriorityScore then LightId.
        var byRoom = new SortedDictionary<int, List<DecorPreviewLight>>();
        for (int i = 0; i < candidates.Count; i++)
        {
            DecorPreviewLight l = candidates[i];
            if (!byRoom.TryGetValue(l.RoomId, out List<DecorPreviewLight>? list))
            {
                list = new List<DecorPreviewLight>();
                byRoom[l.RoomId] = list;
            }
            list.Add(l);
        }

        int maxPerRoom = 0;
        foreach (List<DecorPreviewLight> roomList in byRoom.Values)
        {
            roomList.Sort(ComparePreviewPriority);
            if (roomList.Count > maxPerRoom)
                maxPerRoom = roomList.Count;
        }

        var selected = new List<DecorPreviewLight>(Math.Min(budget, candidates.Count));
        var coveredRooms = new HashSet<int>();
        var roundScratch = new List<DecorPreviewLight>(byRoom.Count);

        for (int pass = 0; pass < maxPerRoom && selected.Count < budget; pass++)
        {
            roundScratch.Clear();
            foreach (List<DecorPreviewLight> roomList in byRoom.Values)
            {
                if (pass < roomList.Count)
                    roundScratch.Add(roomList[pass]);
            }

            roundScratch.Sort(ComparePreviewPriority);
            for (int i = 0; i < roundScratch.Count && selected.Count < budget; i++)
            {
                DecorPreviewLight chosen = roundScratch[i];
                selected.Add(chosen);
                coveredRooms.Add(chosen.RoomId);
            }
        }

        coveredRoomCount = coveredRooms.Count;
        return selected;
    }

    private static int ComparePreviewPriority(DecorPreviewLight a, DecorPreviewLight b)
    {
        int c = b.PriorityScore.CompareTo(a.PriorityScore);
        if (c != 0) return c;
        c = a.RoomId.CompareTo(b.RoomId);
        if (c != 0) return c;
        return StringComparer.Ordinal.Compare(a.LightId, b.LightId);
    }

    private static Vector3 SanitizeNonNegative(Vector3 v) => new(
        float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 0f,
        float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 0f,
        float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 0f);

    private static Vector3 SanitizeDirection(Vector3 v, Vector3 fallback)
    {
        if (IsFinite(v) && v.LengthSquared() > 1e-6f)
            return Vector3.Normalize(v);
        return Vector3.Normalize(fallback);
    }

    private static float MaxChannel(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float SrgbToLinear(float c)
    {
        float clamped = Math.Clamp(c, 0f, 1f);
        return clamped <= 0.04045f ? clamped / 12.92f : MathF.Pow((clamped + 0.055f) / 1.055f, 2.4f);
    }

    private static Vector3 SrgbToLinear(Vector3 c) => new(SrgbToLinear(c.X), SrgbToLinear(c.Y), SrgbToLinear(c.Z));
}

// =================================================================================================
//  Room-Grouped Material Mesh Batcher (1 draw call per unique material per room)
// =================================================================================================

/// <summary>
/// Canonical batch key grouping solved decoration pieces that can share one Godot <c>ArrayMesh</c> draw call.
/// </summary>
public readonly record struct DecorMeshBatchKey(
    int RoomId,
    string MaterialName,
    ulong ColorGradeHash,
    bool IsSoft,
    bool IsGlass,
    int District = 0);

/// <summary>Sub-range of a merged <see cref="DecorMeshBatch"/> belonging to one <see cref="DecorSolvedPiece"/>.</summary>
public readonly record struct DecorPieceMeshRange(
    string PieceId,
    int VertexStart,
    int VertexCount,
    int IndexStart,
    int IndexCount,
    Vector3 BoundsMinQuake,
    Vector3 BoundsMaxQuake);

/// <summary>
/// One room-scoped merged draw-call batch produced by <see cref="DecorMeshBatcher"/>.
/// All source geometry is stored in Quake Z-up space; <see cref="BuildGodotSpaceBuffers"/> converts to
/// Godot Y-up space via the exact orientation-preserving <c>(x, z, -y)</c> transform.
/// </summary>
public sealed class DecorMeshBatch
{
    public required DecorMeshBatchKey Key { get; init; }
    public int RoomId => Key.RoomId;
    public string MaterialName => Key.MaterialName;
    public required DecorColorGrade ColorGrade { get; init; }
    public bool IsSoft => Key.IsSoft;
    public bool IsGlass => Key.IsGlass;
    public required DecorMeshData MergedMesh { get; init; }
    public required IReadOnlyList<string> PieceIds { get; init; }
    public required IReadOnlyList<DecorPieceMeshRange> PieceRanges { get; init; }

    public Vector3 BoundsMinQuake => MergedMesh.BoundsMin;
    public Vector3 BoundsMaxQuake => MergedMesh.BoundsMax;

    public Vector3 BoundsMinGodot => new(
        MathF.Min(MergedMesh.BoundsMin.X, MergedMesh.BoundsMax.X),
        MathF.Min(MergedMesh.BoundsMin.Z, MergedMesh.BoundsMax.Z),
        MathF.Min(-MergedMesh.BoundsMin.Y, -MergedMesh.BoundsMax.Y));

    public Vector3 BoundsMaxGodot => new(
        MathF.Max(MergedMesh.BoundsMin.X, MergedMesh.BoundsMax.X),
        MathF.Max(MergedMesh.BoundsMin.Z, MergedMesh.BoundsMax.Z),
        MathF.Max(-MergedMesh.BoundsMin.Y, -MergedMesh.BoundsMax.Y));

    public int VertexCount => MergedMesh.VertexCount;
    public int TriangleCount => MergedMesh.TriangleCount;
    public int PieceCount => PieceIds.Count;

    /// <summary>
    /// Convert merged Quake-space buffers into Godot Y-up vertex arrays (<c>(x, z, -y)</c>, det +1 preserving
    /// outward clockwise front-face winding) ready for <c>ArrayMesh.AddSurfaceFromArrays</c>.
    /// </summary>
    public void BuildGodotSpaceBuffers(
        out Vector3[] positions,
        out Vector3[] normals,
        out Vector2[] uvs,
        out Vector4[] colors,
        out int[] indices)
    {
        int vc = MergedMesh.Vertices.Count;
        int ic = MergedMesh.Indices.Count;

        positions = new Vector3[vc];
        normals = new Vector3[vc];
        uvs = new Vector2[vc];
        colors = new Vector4[vc];
        indices = new int[ic];

        for (int i = 0; i < vc; i++)
        {
            positions[i] = DecorMeshBatcher.QuakeToGodot(MergedMesh.Vertices[i]);
            Vector3 gn = i < MergedMesh.Normals.Count
                ? DecorMeshBatcher.QuakeToGodot(MergedMesh.Normals[i])
                : Vector3.UnitY;
            float lenSq = gn.LengthSquared();
            normals[i] = lenSq > 1e-8f ? gn / MathF.Sqrt(lenSq) : Vector3.UnitY;
            uvs[i] = i < MergedMesh.Uvs.Count ? MergedMesh.Uvs[i] : Vector2.Zero;
            colors[i] = i < MergedMesh.Colors.Count ? MergedMesh.Colors[i] : Vector4.One;
        }

        for (int i = 0; i < ic; i++)
            indices[i] = MergedMesh.Indices[i];
    }
}

/// <summary>Batched draw-call set and summary telemetry returned by <see cref="DecorMeshBatcher"/>.</summary>
public sealed class DecorMeshBatchResult
{
    public static DecorMeshBatchResult Empty { get; } = new();

    public IReadOnlyList<DecorMeshBatch> Batches { get; init; } = Array.Empty<DecorMeshBatch>();
    public int TotalPieces { get; init; }
    public int SkippedEmptyPieces { get; init; }
    public int BatchCount => Batches.Count;
    public int RoomCount { get; init; }
    public int TotalVertices { get; init; }
    public int TotalTriangles { get; init; }

    /// <summary>Fraction of draw calls eliminated by batching (<c>0</c> = no reduction, <c>0.9</c> = 10x fewer draws).</summary>
    public float DrawCallReductionRatio => TotalPieces > 0
        ? Math.Clamp(1f - (float)BatchCount / TotalPieces, 0f, 1f)
        : 0f;
}

/// <summary>
/// Groups <see cref="DecorSolution.Pieces"/> by <see cref="DecorMeshBatchKey"/>
/// <c>(RoomId, MaterialName, ColorGradeHash, IsSoft, IsGlass)</c> into minimal room-scoped batches
/// for fast Godot <c>ArrayMesh</c> upload (1 draw call per unique material per room).
/// </summary>
public static class DecorMeshBatcher
{
    /// <summary>
    /// Soft vertex cap per merged kit batch. Keeping each batch under 65,536 vertices lets Godot use 16-bit
    /// index buffers and keeps single-step incremental GPU uploads inside the per-frame budget on dense themes.
    /// </summary>
    public const int MaxBatchVertices = 65536;

    /// <summary>Exact Godot-free twin of <c>Coords.ToGodot</c>: Quake Z-up <c>(x, y, z)</c> -&gt; Godot Y-up <c>(x, z, -y)</c>.</summary>
    public static Vector3 QuakeToGodot(Vector3 q) => new(q.X, q.Z, -q.Y);

    /// <summary>Exact Godot-free twin of <c>Coords.ToQuake</c>: Godot Y-up <c>(x, y, z)</c> -&gt; Quake Z-up <c>(x, -z, y)</c>.</summary>
    public static Vector3 GodotToQuake(Vector3 g) => new(g.X, -g.Z, g.Y);

    /// <summary>Deterministic 64-bit FNV-1a hash of a clamped <see cref="DecorColorGrade"/> (stable across runs &amp; OSes).</summary>
    public static ulong ComputeColorGradeHash(DecorColorGrade grade)
    {
        DecorColorGrade g = grade.Clamped();
        ulong h = DecorDeterministicHash.FnvOffsetBasis64;
        h = MixFloat(h, Quantize(g.TintRgb.X));
        h = MixFloat(h, Quantize(g.TintRgb.Y));
        h = MixFloat(h, Quantize(g.TintRgb.Z));
        h = MixFloat(h, Quantize(g.HueShiftDeg));
        h = MixFloat(h, Quantize(g.Saturation));
        h = MixFloat(h, Quantize(g.Contrast));
        h = MixFloat(h, Quantize(g.Brightness));
        return h;
    }

    /// <summary>Compute the canonical <see cref="DecorMeshBatchKey"/> for one <see cref="DecorSolvedPiece"/>.</summary>
    public static DecorMeshBatchKey KeyForPiece(DecorSolvedPiece piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        DecorMeshData mesh = piece.Mesh ?? new DecorMeshData();
        string mat = NormalizeMaterialKey(mesh.MaterialName);
        DecorColorGrade grade = mesh.ColorGrade.Clamped();
        ulong gradeHash = ComputeColorGradeHash(grade);
        // A lamp counts as soft for the clearance rules, since shots and players pass through it. It is still made of metal and glass.
        bool isSoft = (piece.IsSoft || mesh.IsSoft) && !(piece.LayerKind == DecorKitRuleKind.LightFixture && piece.ProfileOrModuleId == "ceiling_pendant");
        bool isGlass = piece.IsGlass || mesh.IsGlass;
        return new DecorMeshBatchKey(piece.RoomId, mat, gradeHash, isSoft, isGlass, piece.District);
    }

    /// <summary>Batch all non-empty pieces in <paramref name="solution"/> into room-grouped draw-call batches.</summary>
    public static DecorMeshBatchResult BatchSolution(DecorSolution? solution)
        => solution is null || solution.Pieces.Count == 0
            ? DecorMeshBatchResult.Empty
            : BatchPieces(solution.Pieces);

    /// <summary>Batch any sequence of <see cref="DecorSolvedPiece"/>s deterministically by room and material state.</summary>
    public static DecorMeshBatchResult BatchPieces(IEnumerable<DecorSolvedPiece>? pieces)
    {
        if (pieces is null)
            return DecorMeshBatchResult.Empty;

        var sortedPieces = new List<DecorSolvedPiece>();
        int skipped = 0;

        foreach (DecorSolvedPiece p in pieces)
        {
            if (p is null)
                continue;
            if (p.Mesh is null || p.Mesh.IsEmpty)
            {
                skipped++;
                continue;
            }
            sortedPieces.Add(p);
        }

        if (sortedPieces.Count == 0)
        {
            return new DecorMeshBatchResult
            {
                Batches = Array.Empty<DecorMeshBatch>(),
                TotalPieces = 0,
                SkippedEmptyPieces = skipped,
                RoomCount = 0,
                TotalVertices = 0,
                TotalTriangles = 0,
            };
        }

        sortedPieces.Sort(static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.PieceId, b.PieceId);
        });

        var accumulators = new Dictionary<DecorMeshBatchKey, List<BatchAccumulator>>();
        var rooms = new HashSet<int>();

        for (int i = 0; i < sortedPieces.Count; i++)
        {
            DecorSolvedPiece piece = sortedPieces[i];
            DecorMeshBatchKey key = KeyForPiece(piece);
            rooms.Add(key.RoomId);

            if (!accumulators.TryGetValue(key, out List<BatchAccumulator>? list))
            {
                list = new List<BatchAccumulator>(1);
                accumulators[key] = list;
            }

            BatchAccumulator acc;
            if (list.Count == 0
                || (list[^1].VertexCount > 0 && list[^1].VertexCount + piece.Mesh.Vertices.Count > MaxBatchVertices))
            {
                acc = new BatchAccumulator(key, piece.Mesh.MaterialName?.Trim() ?? string.Empty, piece.Mesh.ColorGrade.Clamped());
                list.Add(acc);
            }
            else
            {
                acc = list[^1];
            }

            acc.Append(piece);
        }

        var orderedKeys = accumulators.Keys.ToList();
        orderedKeys.Sort(static (a, b) =>
        {
            int c = a.RoomId.CompareTo(b.RoomId);
            if (c != 0) return c;
            c = a.District.CompareTo(b.District);
            if (c != 0) return c;
            c = a.IsGlass.CompareTo(b.IsGlass);
            if (c != 0) return c;
            c = a.IsSoft.CompareTo(b.IsSoft);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.MaterialName, b.MaterialName);
            if (c != 0) return c;
            return a.ColorGradeHash.CompareTo(b.ColorGradeHash);
        });

        var batches = new List<DecorMeshBatch>(orderedKeys.Count);
        int totalVerts = 0;
        int totalTris = 0;

        for (int i = 0; i < orderedKeys.Count; i++)
        {
            List<BatchAccumulator> list = accumulators[orderedKeys[i]];
            for (int j = 0; j < list.Count; j++)
            {
                DecorMeshBatch batch = list[j].Build();
                if (batch.MergedMesh.IsEmpty)
                    continue;
                batches.Add(batch);
                totalVerts += batch.VertexCount;
                totalTris += batch.TriangleCount;
            }
        }

        return new DecorMeshBatchResult
        {
            Batches = batches,
            TotalPieces = sortedPieces.Count,
            SkippedEmptyPieces = skipped,
            RoomCount = rooms.Count,
            TotalVertices = totalVerts,
            TotalTriangles = totalTris,
        };
    }

    private sealed class BatchAccumulator
    {
        private readonly DecorMeshBatchKey _key;
        private readonly DecorColorGrade _grade;
        private readonly DecorMeshData _merged;
        private readonly List<string> _pieceIds = new();
        private readonly List<DecorPieceMeshRange> _ranges = new();

        public int VertexCount => _merged.Vertices.Count;

        public BatchAccumulator(DecorMeshBatchKey key, string originalMaterialName, DecorColorGrade grade)
        {
            _key = key;
            _grade = grade;
            _merged = new DecorMeshData
            {
                MaterialName = originalMaterialName,
                ColorGrade = grade,
                IsSoft = key.IsSoft,
                IsGlass = key.IsGlass,
            };
        }

        public void Append(DecorSolvedPiece piece)
        {
            DecorMeshData src = piece.Mesh;
            int vc = src.Vertices.Count;
            int ic = src.Indices.Count;
            if (vc == 0 || ic < 3)
                return;

            int vStart = _merged.Vertices.Count;
            int iStart = _merged.Indices.Count;
            bool wasEmpty = vStart == 0;

            Vector3 pMin = src.Vertices[0];
            Vector3 pMax = src.Vertices[0];

            for (int v = 0; v < vc; v++)
            {
                Vector3 pos = src.Vertices[v];
                _merged.Vertices.Add(pos);
                _merged.Normals.Add(v < src.Normals.Count ? src.Normals[v] : Vector3.UnitZ);
                _merged.Uvs.Add(v < src.Uvs.Count ? src.Uvs[v] : Vector2.Zero);
                _merged.Colors.Add(v < src.Colors.Count ? src.Colors[v] : Vector4.One);
                pMin = Vector3.Min(pMin, pos);
                pMax = Vector3.Max(pMax, pos);
            }

            int triCount = ic / 3;
            for (int t = 0; t < triCount; t++)
            {
                int i0 = src.Indices[t * 3];
                int i1 = src.Indices[t * 3 + 1];
                int i2 = src.Indices[t * 3 + 2];
                if ((uint)i0 >= (uint)vc || (uint)i1 >= (uint)vc || (uint)i2 >= (uint)vc)
                    continue;
                _merged.Indices.Add(i0 + vStart);
                _merged.Indices.Add(i1 + vStart);
                _merged.Indices.Add(i2 + vStart);
            }

            int addedIndices = _merged.Indices.Count - iStart;
            if (addedIndices == 0)
                return;

            if (wasEmpty)
            {
                _merged.BoundsMin = pMin;
                _merged.BoundsMax = pMax;
            }
            else
            {
                _merged.BoundsMin = Vector3.Min(_merged.BoundsMin, pMin);
                _merged.BoundsMax = Vector3.Max(_merged.BoundsMax, pMax);
            }

            _pieceIds.Add(piece.PieceId);
            _ranges.Add(new DecorPieceMeshRange(piece.PieceId, vStart, vc, iStart, addedIndices, pMin, pMax));
        }

        public DecorMeshBatch Build() => new()
        {
            Key = _key,
            ColorGrade = _grade,
            MergedMesh = _merged,
            PieceIds = _pieceIds,
            PieceRanges = _ranges,
        };
    }

    private static string NormalizeMaterialKey(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().Replace('\\', '/').ToLowerInvariant();

    private static float Quantize(float v)
    {
        if (!float.IsFinite(v))
            return 0f;
        float q = MathF.Round(v * 1000f) * 0.001f;
        return q == 0f ? 0f : q;
    }

    private static ulong MixFloat(ulong h, float v)
    {
        uint bits = unchecked((uint)BitConverter.SingleToInt32Bits(v == 0f ? 0f : v));
        return DecorDeterministicHash.Combine64(h, bits);
    }
}

// =================================================================================================
//  Render-Only Surface Material / Weathering Overlay Mesh Builder (Godot-free)
// =================================================================================================

/// <summary>
/// Render-only offset surface geometry built from a <see cref="DecorSolvedSurface"/>'s source brush faces,
/// carrying both base tiling <see cref="Uv1"/> and <see cref="DecorFieldSampler.GenerateFaceBlendMask"/>-aligned
/// <see cref="Uv2"/> coordinates so brush faces display colour-graded &amp; weathered/mossy theme materials
/// without mutating map brushes or collision.
/// </summary>
public sealed class DecorSurfaceSkinMesh
{
    public int SurfaceRunId { get; init; }
    public int RoomId { get; init; }
    public List<Vector3> VerticesQuake { get; } = new();
    public List<Vector3> NormalsQuake { get; } = new();
    public List<Vector2> Uv1 { get; } = new();
    public List<Vector2> Uv2 { get; } = new();
    // UNorm8 colours on procedural skins only. A=1 holds local ramp stationing,
    // otherwise R/G carry the support and the pipe axis. Never shared across faces.
    public List<Vector4> SurfaceAttributes { get; } = new();
    /// <summary>Texel of the floor plan (XY) and position in the paving (ZW). Empty without a plan.</summary>
    public List<Vector4> Plan { get; } = new();
    public List<int> Indices { get; } = new();

    public bool IsEmpty => VerticesQuake.Count == 0 || Indices.Count < 3;
}

/// <summary>Builds render-only skin meshes for <see cref="DecorSolvedSurface"/> entries from a <see cref="VmapDocument"/>.</summary>
public static class DecorSurfaceSkinBuilder
{
    /// <summary>Small outward bias in Quake units to prevent Z-fighting against underlying brush geometry.</summary>
    public const float DefaultNormalOffset = 0.25f;

    /// <summary>
    /// Build the skinned overlay mesh for <paramref name="surface"/> across all of its source brush faces.
    /// Returns an empty mesh when <see cref="DecorSolvedSurface.PreservedCustomTexture"/> is true or when no
    /// valid drawable faces exist.
    /// </summary>
    public static DecorSurfaceSkinMesh Build(
        VmapDocument doc,
        DecorSolvedSurface surface,
        float normalOffset = DefaultNormalOffset)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(surface);

        return Build(IndexBrushes(doc), doc.Patches.ToDictionary(p => p.Id), surface, normalOffset);
    }

    internal static Dictionary<int, VmapBrush> IndexBrushes(VmapDocument doc)
    {
        var brushes = doc.Brushes.ToDictionary(b => b.Id);
        int id = -1;
        if (doc.Blocks.TotalBlockCount > 0)
            foreach (var b in VmapBlockConvert.BuildBrushes(doc.Blocks, () => id--))
                brushes[b.Id] = b;
        return brushes;
    }

    internal static DecorSurfaceSkinMesh Build(Dictionary<int, VmapBrush> brushById,
        Dictionary<int, VmapPatch> patches, DecorSolvedSurface surface, float normalOffset)
    {
        var result = new DecorSurfaceSkinMesh
        {
            SurfaceRunId = surface.SurfaceRunId,
            RoomId = surface.RoomId,
        };

        if (surface.PreservedCustomTexture || string.IsNullOrWhiteSpace(surface.ResolvedMaterial.BaseTexture))
            return result;

        float offset = float.IsFinite(normalOffset) ? Math.Clamp(normalOffset, 0.02f, 2f) : DefaultNormalOffset;
        // Rounded ground closes its own ridges, see DecorGround.Round.
        bool natural = DecorGround.Is(surface.Finish.Material);

        IReadOnlyList<(int BrushId, int FaceIndex)> faces = surface.SourceFaces.Count > 0
            ? surface.SourceFaces
            : (surface.BrushId > 0 && surface.FaceIndex >= 0
                ? new[] { (surface.BrushId, surface.FaceIndex) }
                : Array.Empty<(int, int)>());

        for (int f = 0; f < faces.Count; f++)
        {
            (int brushId, int faceIdx) = faces[f];
            if (brushId == 0 && patches.TryGetValue(faceIdx, out var patch) && patch.IsValid)
            {
                // Match the real renderer at every Bezier sample, including non-planar seams.
                var one = new VmapDocument();
                one.Patches.Add(patch);
                foreach (var grid in VmapGeometryBuilder.BuildSurfaces(one))
                {
                    int first = result.VerticesQuake.Count;
                    var (across, down) = VmapGeometryBuilder.PatchSteps(patch);
                    int stride = across + 1, tileSize = stride * (down + 1);
                    int cols = patch.Width / 2, rows = patch.Height / 2;
                    for (int i = 0; i < grid.Positions.Count; i++)
                    {
                        int tile = i / tileSize;
                        result.VerticesQuake.Add(grid.Positions[i] + grid.Normals[i] * offset);
                        result.NormalsQuake.Add(grid.Normals[i]);
                        result.Uv1.Add(grid.Uvs[i]);
                        result.Uv2.Add(surface.MaskProjection.IsValid
                            ? Vector2.Clamp(surface.MaskProjection.Evaluate(grid.Positions[i]), Vector2.Zero, Vector2.One)
                            : new Vector2((tile % cols + i % stride / (float)across) / cols,
                            (tile / cols + i % tileSize / stride / (float)down) / rows));
                    }
                    foreach (int index in grid.Indices) result.Indices.Add(first + index);
                }
                continue;
            }
            if (!brushById.TryGetValue(brushId, out VmapBrush? brush))
                continue;
            if (brush.IsToolBrush || faceIdx < 0 || faceIdx >= brush.Faces.Count)
                continue;

            VmapFace face = brush.Faces[faceIdx];
            if ((face.SurfaceFlags & (VmapGeometryBuilder.SurfaceNoDraw | VmapGeometryBuilder.SurfaceSky)) != 0)
                continue;
            if (VmapBrush.IsToolMaterial(face.Material))
                continue;

            Vector3[] winding = VmapWinding.BuildFaceWinding(brush, faceIdx);
            if (winding.Length < 3)
                continue;

            float nLen = face.Plane.Normal.Length();
            if (nLen < 1e-6f)
                continue;
            Vector3 normal = face.Plane.Normal / nLen;

            // Compute exact UV2 tangent frame matching DecorFieldSampler.TryComputeFacePlanarFrame.
            BuildTangentFrame(normal, out Vector3 axisU, out Vector3 axisV);
            float uMin = float.MaxValue, uMax = float.MinValue;
            float vMin = float.MaxValue, vMax = float.MinValue;
            for (int i = 0; i < winding.Length; i++)
            {
                float pu = Vector3.Dot(winding[i], axisU);
                float pv = Vector3.Dot(winding[i], axisV);
                if (pu < uMin) uMin = pu;
                if (pu > uMax) uMax = pu;
                if (pv < vMin) vMin = pv;
                if (pv > vMax) vMax = pv;
            }
            float uSpan = MathF.Max(1e-3f, uMax - uMin);
            float vSpan = MathF.Max(1e-3f, vMax - vMin);

            VmapTexProjection proj = face.Projection.IsValid
                ? face.Projection
                : VmapTexProjection.AxialFor(normal);

            var reach = natural ? new Vector3[winding.Length] : Corners(brush, faceIdx, winding, normal);
            int baseIdx = result.VerticesQuake.Count;
            for (int i = 0; i < winding.Length; i++)
            {
                Vector3 wp = winding[i];
                result.VerticesQuake.Add(wp + (normal + reach[i]) * offset);
                result.NormalsQuake.Add(normal);
                result.Uv1.Add(proj.Evaluate(wp));
                float u2 = Math.Clamp((Vector3.Dot(wp, axisU) - uMin) / uSpan, 0f, 1f);
                float v2 = Math.Clamp((Vector3.Dot(wp, axisV) - vMin) / vSpan, 0f, 1f);
                result.Uv2.Add(surface.MaskProjection.IsValid
                    ? Vector2.Clamp(surface.MaskProjection.Evaluate(wp), Vector2.Zero, Vector2.One)
                    : new Vector2(u2, v2));
            }

            // Fan-triangulate with guaranteed outward clockwise winding in Quake space (matches Godot front face).
            Vector3 p0 = winding[0];
            for (int i = 1; i + 1 < winding.Length; i++)
            {
                Vector3 p1 = winding[i + 1];
                Vector3 p2 = winding[i];
                Vector3 triN = Vector3.Cross(p2 - p0, p1 - p0);
                if (triN.LengthSquared() < 1e-8f)
                    continue;

                if (Vector3.Dot(triN, normal) >= 0f)
                {
                    result.Indices.Add(baseIdx);
                    result.Indices.Add(baseIdx + i + 1);
                    result.Indices.Add(baseIdx + i);
                }
                else
                {
                    result.Indices.Add(baseIdx);
                    result.Indices.Add(baseIdx + i);
                    result.Indices.Add(baseIdx + i + 1);
                }
            }
        }

        return result;
    }

    // How far each corner of a face moves within its plane for the skins of two faces to meet where they fold. Left at
    // the edge of the brush, they stand apart by their offset, and the old texture shows as a dark hair along the fold.
    private static Vector3[] Corners(VmapBrush brush, int face, Vector3[] winding, Vector3 normal)
    {
        int n = winding.Length;
        var middle = winding.Aggregate(Vector3.Zero, (sum, p) => sum + p) / n;
        var side = new (Vector3 Out, float Reach)[n];
        for (int i = 0; i < n; i++)
        {
            Vector3 a = winding[i], b = winding[(i + 1) % n], along = b - a;
            if (along.LengthSquared() < .01f) continue;
            var outward = Vector3.Normalize(Vector3.Cross(along, normal));
            if (Vector3.Dot(middle - a, outward) > 0) outward = -outward;
            for (int k = 0; k < brush.Faces.Count; k++)
            {
                var plane = brush.Faces[k].Plane;
                float length = plane.Normal.Length();
                if (k == face || length < 1e-6f || MathF.Abs(Vector3.Dot(a, plane.Normal) - plane.Dist) > .06f * length || MathF.Abs(Vector3.Dot(b, plane.Normal) - plane.Dist) > .06f * length) continue;
                float sin = Vector3.Dot(plane.Normal, outward) / length, cos = Vector3.Dot(plane.Normal, normal) / length;
                if (sin > .01f) side[i] = (outward, MathF.Min(1.5f, (1 - cos) / sin));
                break;
            }
        }
        var moved = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            var (p, s) = side[(i + n - 1) % n];
            var (q, t) = side[i];
            float d = Vector3.Dot(p, q), square = 1 - d * d;
            // Two sides that run on in one line move together. At a sharp point the corner would shoot out too far.
            moved[i] = square < .1f ? (s > t ? p * s : q * t) : p * ((s - d * t) / square) + q * ((t - d * s) / square);
            if (moved[i].LengthSquared() > 9) moved[i] *= 3 / moved[i].Length();
        }
        return moved;
    }

    private static void BuildTangentFrame(Vector3 normal, out Vector3 tangent, out Vector3 bitangent)
    {
        float ax = MathF.Abs(normal.X), ay = MathF.Abs(normal.Y), az = MathF.Abs(normal.Z);
        Vector3 up = az >= ax && az >= ay ? Vector3.UnitX : Vector3.UnitZ;
        tangent = Vector3.Normalize(Vector3.Cross(up, normal));
        bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));
    }
}

// =================================================================================================
//  Piece Ray-Picking (Step 3 Refine click selection, Godot-free)
// =================================================================================================

/// <summary>Closest ray intersection against a <see cref="DecorSolvedPiece"/> in Quake space.</summary>
public readonly record struct DecorPiecePickHit(
    DecorSolvedPiece Piece,
    float Distance,
    Vector3 HitPosQuake,
    Vector3 HitNormalQuake);

/// <summary>The bounds of all pieces packed together, to find the few near a ray without visiting every piece.</summary>
public sealed class DecorPieceBounds
{
    private readonly IReadOnlyList<DecorSolvedPiece> _pieces;
    private readonly (Vector3 Middle, float Radius)[] _balls;

    public DecorPieceBounds(IReadOnlyList<DecorSolvedPiece> pieces)
    {
        _pieces = pieces;
        _balls = new (Vector3, float)[pieces.Count];
        for (int i = 0; i < _balls.Length; i++)
            _balls[i] = ((pieces[i].BoundsMin + pieces[i].BoundsMax) / 2, Vector3.Distance(pieces[i].BoundsMin, pieces[i].BoundsMax) / 2 + 1);
    }

    /// <summary>
    /// Fills <paramref name="near"/> with every piece that a ray could hit within <paramref name="reach"/>, and with those
    /// it misses by less than <paramref name="slope"/> times the distance.
    /// </summary>
    public void NearRay(Vector3 origin, Vector3 direction, float reach, float slope, List<DecorSolvedPiece> near)
    {
        near.Clear();
        var dir = Vector3.Normalize(direction);
        for (int i = 0; i < _balls.Length; i++)
        {
            var (middle, radius) = _balls[i];
            var to = middle - origin;
            float along = Vector3.Dot(to, dir);
            if (along < -radius || along > reach + radius) continue;
            float wide = radius + slope * (MathF.Max(along, 0) + radius);
            if (to.LengthSquared() - along * along <= wide * wide) near.Add(_pieces[i]);
        }
    }
}

/// <summary>Exact AABB + Möller–Trumbore ray-triangle picker over solved decoration pieces.</summary>
public static class DecorPiecePicker
{
    private const float AabbPad = 0.5f;

    /// <summary>Return the closest <see cref="DecorSolvedPiece"/> hit by a Quake-space ray, or null.</summary>
    public static DecorSolvedPiece? PickPiece(
        IReadOnlyList<DecorSolvedPiece>? pieces,
        Vector3 rayOriginQuake,
        Vector3 rayDirQuake,
        float maxDist = 4096f)
        => PickClosest(pieces, rayOriginQuake, rayDirQuake, maxDist)?.Piece;

    /// <summary>Return full hit details for the closest <see cref="DecorSolvedPiece"/> hit by a Quake-space ray.</summary>
    public static DecorPiecePickHit? PickClosest(
        IReadOnlyList<DecorSolvedPiece>? pieces,
        Vector3 rayOriginQuake,
        Vector3 rayDirQuake,
        float maxDist = 4096f)
    {
        if (pieces is null || pieces.Count == 0 || !float.IsFinite(maxDist) || maxDist <= 0f)
            return null;
        if (!IsFinite(rayOriginQuake) || !IsFinite(rayDirQuake))
            return null;

        float dirLenSq = rayDirQuake.LengthSquared();
        if (dirLenSq < 1e-10f)
            return null;
        Vector3 dir = rayDirQuake / MathF.Sqrt(dirLenSq);

        float bestT = maxDist;
        DecorPiecePickHit? bestHit = null;
        Vector3 pad = new(AabbPad, AabbPad, AabbPad);

        for (int i = 0; i < pieces.Count; i++)
        {
            DecorSolvedPiece piece = pieces[i];
            if (piece is null)
                continue;

            Vector3 bMin = Vector3.Min(piece.BoundsMin, piece.BoundsMax) - pad;
            Vector3 bMax = Vector3.Max(piece.BoundsMin, piece.BoundsMax) + pad;
            if (!RayIntersectsAabb(rayOriginQuake, dir, bMin, bMax, 0f, bestT, out float aabbT))
                continue;

            DecorMeshData? mesh = piece.Mesh;
            if (mesh is not null && !mesh.IsEmpty)
            {
                IReadOnlyList<Vector3> verts = mesh.Vertices;
                IReadOnlyList<int> indices = mesh.Indices;
                int triCount = indices.Count / 3;
                for (int t = 0; t < triCount; t++)
                {
                    int i0 = indices[t * 3];
                    int i1 = indices[t * 3 + 1];
                    int i2 = indices[t * 3 + 2];
                    if ((uint)i0 >= (uint)verts.Count || (uint)i1 >= (uint)verts.Count || (uint)i2 >= (uint)verts.Count)
                        continue;

                    Vector3 v0 = verts[i0];
                    Vector3 v1 = verts[i1];
                    Vector3 v2 = verts[i2];
                    if (RayIntersectsTriangle(rayOriginQuake, dir, v0, v1, v2, bestT, out float hitT, out Vector3 triNormal))
                    {
                        bestT = hitT;
                        bestHit = new DecorPiecePickHit(piece, hitT, rayOriginQuake + dir * hitT, triNormal);
                    }
                }
            }
            else if (aabbT < bestT)
            {
                bestT = aabbT;
                bestHit = new DecorPiecePickHit(piece, aabbT, rayOriginQuake + dir * aabbT, piece.AnchorNormal);
            }
        }

        return bestHit;
    }

    private static bool RayIntersectsAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 lo,
        Vector3 hi,
        float tMin,
        float tMax,
        out float tEnter)
    {
        tEnter = tMin;
        float tExit = tMax;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : (axis == 1 ? origin.Y : origin.Z);
            float d = axis == 0 ? dir.X : (axis == 1 ? dir.Y : dir.Z);
            float bMin = axis == 0 ? lo.X : (axis == 1 ? lo.Y : lo.Z);
            float bMax = axis == 0 ? hi.X : (axis == 1 ? hi.Y : hi.Z);

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < bMin || o > bMax)
                    return false;
            }
            else
            {
                float invD = 1f / d;
                float t0 = (bMin - o) * invD;
                float t1 = (bMax - o) * invD;
                if (t0 > t1) (t0, t1) = (t1, t0);
                if (t0 > tEnter) tEnter = t0;
                if (t1 < tExit) tExit = t1;
                if (tEnter > tExit)
                    return false;
            }
        }

        return tExit >= 0f;
    }

    private static bool RayIntersectsTriangle(
        Vector3 origin,
        Vector3 dir,
        Vector3 v0,
        Vector3 v1,
        Vector3 v2,
        float maxT,
        out float t,
        out Vector3 normal)
    {
        t = 0f;
        normal = Vector3.UnitZ;

        Vector3 e1 = v1 - v0;
        Vector3 e2 = v2 - v0;
        Vector3 pVec = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, pVec);
        if (MathF.Abs(det) < 1e-7f)
            return false;

        float invDet = 1f / det;
        Vector3 tVec = origin - v0;
        float u = Vector3.Dot(tVec, pVec) * invDet;
        if (u < -1e-5f || u > 1.00001f)
            return false;

        Vector3 qVec = Vector3.Cross(tVec, e1);
        float v = Vector3.Dot(dir, qVec) * invDet;
        if (v < -1e-5f || u + v > 1.00001f)
            return false;

        float hitT = Vector3.Dot(e2, qVec) * invDet;
        if (hitT < 0f || hitT >= maxT)
            return false;

        t = hitT;
        Vector3 rawN = Vector3.Cross(e2, e1);
        float len = rawN.Length();
        normal = len > 1e-6f ? rawN / len : Vector3.UnitZ;
        if (Vector3.Dot(normal, dir) > 0f)
            normal = -normal;
        return true;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

// =================================================================================================
//  P6 Build Cache Integration for Procedural Decoration ("decor" blob in baked.vcache)
// =================================================================================================

/// <summary>
/// High-level P6 build-cache helper wrapping <see cref="DecorCacheCodec"/> and <see cref="VmapBuildCache"/>
/// to load and store solved <see cref="DecorSolution"/> instances under <see cref="VmapBakedCache.DecorBlob"/>
/// (<c>"decor"</c>), strictly keyed by <c>(mapHash, recipeFingerprint, themeContentHash)</c>.
///
/// Preserves sibling Tier 2 blobs (such as <c>"lightmaps"</c> and <c>"occluders"</c>) when updating
/// <c>baked.vcache</c> for the same map document, and never silently serves stale decoration on any
/// map, recipe, seed, dial, override, or <c>.vtheme</c> content change.
/// </summary>
public static class DecorCacheHelper
{
    /// <summary>
    /// Compute a canonical, cross-platform lowercase SHA-256 fingerprint over a <see cref="DecorRecipeState"/>
    /// (and optional <see cref="DecorCorrection"/> list).
    /// </summary>
    public static string ComputeRecipeFingerprint(
        DecorRecipeState? recipe,
        IReadOnlyList<DecorCorrection>? corrections = null)
    {
        using var hasher = new BufferedHash();

        DecorRecipeState r = recipe ?? new DecorRecipeState();
        DecorDeterministicHash.WriteString(hasher, r.ThemeId);
        DecorDeterministicHash.WriteString(hasher, r.VariantId);
        DecorDeterministicHash.WriteInt(hasher, r.Seed);
        DecorDeterministicHash.WriteFloat(hasher, r.Detail);
        DecorDeterministicHash.WriteFloat(hasher, r.Wear);
        DecorDeterministicHash.WriteFloat(hasher, r.Clutter);
        DecorDeterministicHash.WriteFloat(hasher, r.Greenery);
        DecorDeterministicHash.WriteFloat(hasher, r.LightWarmth);
        DecorDeterministicHash.WriteFloat(hasher, r.Brightness);
        DecorDeterministicHash.WriteBool(hasher, r.KeepItems);
        DecorDeterministicHash.WriteBool(hasher, r.KeepCustomTextures);
        DecorDeterministicHash.WriteBool(hasher, r.KeepCustomLights);
        DecorDeterministicHash.WriteInt(hasher, (int)r.Districts);
        DecorDeterministicHash.WriteFloat(hasher, r.TeamColours);

        // Room overrides (sorted canonically by RoomKey)
        DecorRoomOverride[] sortedRooms = r.RoomOverrides
            .Where(static x => x is not null && !x.IsDefault)
            .OrderBy(static x => x.RoomKey, StringComparer.Ordinal)
            .ToArray();
        DecorDeterministicHash.WriteInt(hasher, sortedRooms.Length);
        for (int i = 0; i < sortedRooms.Length; i++)
        {
            DecorRoomOverride ro = sortedRooms[i];
            DecorDeterministicHash.WriteString(hasher, ro.RoomKey);
            DecorDeterministicHash.WriteString(hasher, ro.ThemeId ?? string.Empty);
            DecorDeterministicHash.WriteString(hasher, ro.VariantId ?? string.Empty);
            WriteNullableInt(hasher, ro.Seed);
            WriteNullableFloat(hasher, ro.Detail);
            WriteNullableFloat(hasher, ro.Wear);
            WriteNullableFloat(hasher, ro.Clutter);
            WriteNullableFloat(hasher, ro.Greenery);
            WriteNullableFloat(hasher, ro.LightWarmth);
            WriteNullableFloat(hasher, ro.Brightness);

            string[] hidden = ro.HiddenLayers
                .Where(static h => !string.IsNullOrWhiteSpace(h))
                .Select(static h => h.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static h => h, StringComparer.Ordinal)
                .ToArray();
            DecorDeterministicHash.WriteInt(hasher, hidden.Length);
            for (int h = 0; h < hidden.Length; h++)
                DecorDeterministicHash.WriteString(hasher, hidden[h]);
        }

        // Piece overrides (sorted canonically by PieceId)
        DecorPieceOverride[] sortedPieces = r.PieceOverrides
            .Where(static x => x is not null && !x.IsDefault)
            .OrderBy(static x => x.PieceId, StringComparer.Ordinal)
            .ToArray();
        DecorDeterministicHash.WriteInt(hasher, sortedPieces.Length);
        for (int i = 0; i < sortedPieces.Length; i++)
        {
            DecorPieceOverride po = sortedPieces[i];
            DecorDeterministicHash.WriteString(hasher, po.PieceId);
            DecorDeterministicHash.WriteBool(hasher, po.Pinned);
            DecorDeterministicHash.WriteBool(hasher, po.Removed);
            if (po.BecameBrushes) DecorDeterministicHash.WriteBool(hasher, true);
            DecorDeterministicHash.WriteString(hasher, po.SwapModuleOrPropId);
            DecorDeterministicHash.WriteVec3(hasher, po.NudgeOffset);
            DecorDeterministicHash.WriteFloat(hasher, po.YawOffsetDeg);
            WriteNullableFloat(hasher, po.LightIntensityOverride);
        }

        // Painted mask strokes (order preserved because strokes are additive/subtractive)
        DecorDeterministicHash.WriteInt(hasher, r.PaintedMasks.Count);
        for (int i = 0; i < r.PaintedMasks.Count; i++)
        {
            DecorPaintedMaskChannel pm = r.PaintedMasks[i];
            DecorDeterministicHash.WriteString(hasher, pm.TargetKey);
            DecorDeterministicHash.WriteString(hasher, pm.Channel);
            DecorDeterministicHash.WriteVec3(hasher, pm.Center);
            DecorDeterministicHash.WriteFloat(hasher, pm.Radius);
            DecorDeterministicHash.WriteFloat(hasher, pm.Strength);
        }

        // Optional Step 1 map-reading corrections (sorted canonically by TargetKey)
        if (corrections is { Count: > 0 })
        {
            DecorCorrection[] sortedCorr = corrections
                .Where(static c => c is not null)
                .OrderBy(static c => c.TargetKey, StringComparer.Ordinal)
                .ToArray();
            DecorDeterministicHash.WriteInt(hasher, sortedCorr.Length);
            for (int i = 0; i < sortedCorr.Length; i++)
            {
                DecorCorrection c = sortedCorr[i];
                DecorDeterministicHash.WriteString(hasher, c.TargetKey);
                DecorDeterministicHash.WriteString(hasher, c.OverrideClass);
                DecorDeterministicHash.WriteString(hasher, c.RoomName);
                DecorDeterministicHash.WriteString(hasher, c.RoomRole);
                DecorDeterministicHash.WriteBool(hasher, c.Ignore);
            }
        }
        else
        {
            DecorDeterministicHash.WriteInt(hasher, 0);
        }

        WriteHandPlacement(hasher, r);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    // Written only when there is something, so recipes without hand placement keep the hash they were cached under.
    internal static void WriteHandPlacement(BufferedHash hasher, DecorRecipeState r)
    {
        foreach (DecorPieceOverride po in r.PieceOverrides
            .Where(static x => x is not null && (x.MovedTo is not null || x.Scale != 1f))
            .OrderBy(static x => x.PieceId, StringComparer.Ordinal))
        {
            DecorDeterministicHash.WriteString(hasher, po.PieceId);
            DecorDeterministicHash.WriteBool(hasher, po.MovedTo.HasValue);
            DecorDeterministicHash.WriteVec3(hasher, po.MovedTo ?? default);
            DecorDeterministicHash.WriteVec3(hasher, po.MovedNormal);
            DecorDeterministicHash.WriteFloat(hasher, po.Scale);
        }
        foreach (DecorPlacedPiece pp in r.PlacedPieces)
        {
            DecorDeterministicHash.WriteString(hasher, pp.Id);
            DecorDeterministicHash.WriteString(hasher, pp.KitId);
            DecorDeterministicHash.WriteVec3(hasher, pp.Position);
            DecorDeterministicHash.WriteVec3(hasher, pp.Normal);
            DecorDeterministicHash.WriteFloat(hasher, pp.YawDeg);
            DecorDeterministicHash.WriteFloat(hasher, pp.Scale);
            DecorDeterministicHash.WriteInt(hasher, pp.Seed);
            WriteNullableFloat(hasher, pp.LightIntensity);
        }
    }

    /// <summary>
    /// Combine <paramref name="recipeFingerprint"/> and <paramref name="themeContentHash"/> into the
    /// <see cref="VmapBakedCache.RecipeHash"/> key stored in Tier 2 <c>baked.vcache</c>.
    /// </summary>
    public static string ComputeCacheRecipeHash(string recipeFingerprint, string themeContentHash)
    {
        using var hasher = new BufferedHash();
        DecorDeterministicHash.WriteInt(hasher, DecorCacheCodec.FormatVersion);
        DecorDeterministicHash.WriteString(hasher, recipeFingerprint ?? string.Empty);
        DecorDeterministicHash.WriteString(hasher, themeContentHash ?? string.Empty);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Try to load a validated <see cref="DecorSolution"/> from <paramref name="cacheDir"/>'s
    /// <c>baked.vcache</c> <c>"decor"</c> blob keyed by <c>(mapHash, recipeFingerprint, themeContentHash)</c>.
    /// </summary>
    public static bool TryLoad(
        string? cacheDir,
        string mapHash,
        string recipeFingerprint,
        string themeContentHash,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? missReason)
    {
        solution = null;
        if (string.IsNullOrWhiteSpace(mapHash))
        {
            missReason = "map hash is empty";
            return false;
        }
        if (string.IsNullOrWhiteSpace(recipeFingerprint))
        {
            missReason = "recipe fingerprint is empty";
            return false;
        }
        if (string.IsNullOrWhiteSpace(themeContentHash))
        {
            missReason = "theme content hash is empty";
            return false;
        }

        string combinedKey = ComputeCacheRecipeHash(recipeFingerprint, themeContentHash);
        if (!VmapBuildCache.TryLoadBaked(cacheDir, mapHash, combinedKey, out VmapBakedCache? baked, out missReason))
            return false;

        return TryExtractSolution(baked, themeContentHash, out solution, out missReason);
    }

    /// <summary>
    /// Convenience overload computing <c>mapHash</c>, <c>recipeFingerprint</c>, and <c>themeContentHash</c>
    /// directly from <paramref name="doc"/> and <paramref name="theme"/>.
    /// </summary>
    public static bool TryLoad(
        string? cacheDir,
        VmapDocument doc,
        DecorThemePack theme,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? missReason,
        DecorRecipeState? recipeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(theme);

        string mapHash = VmapBuildCache.ComputeDocumentHash(doc);
        string recipeFp = ComputeRecipeFingerprint(recipeOverride ?? doc.Decor.Recipe, doc.Decor.Corrections);
        string themeHash = theme.ComputeContentHash();
        return TryLoad(cacheDir, mapHash, recipeFp, themeHash, out solution, out missReason);
    }

    /// <summary>
    /// Try to load a shipped <see cref="DecorSolution"/> from a VFS-resident <c>baked.vcache</c>
    /// beside <paramref name="vmapVpath"/>.
    /// </summary>
    public static bool TryLoadFromVfs(
        VirtualFileSystem? vfs,
        string vmapVpath,
        string mapHash,
        string recipeFingerprint,
        string themeContentHash,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? missReason)
    {
        solution = null;
        if (string.IsNullOrWhiteSpace(mapHash)
            || string.IsNullOrWhiteSpace(recipeFingerprint)
            || string.IsNullOrWhiteSpace(themeContentHash))
        {
            missReason = "cache key component is empty";
            return false;
        }

        string combinedKey = ComputeCacheRecipeHash(recipeFingerprint, themeContentHash);
        if (!VmapBuildCache.TryLoadBakedFromVfs(vfs, vmapVpath, mapHash, out VmapBakedCache? baked, out missReason, combinedKey))
            return false;

        return TryExtractSolution(baked, themeContentHash, out solution, out missReason);
    }

    /// <summary>
    /// Persist <paramref name="solution"/> into <c>&lt;cacheDir&gt;/baked.vcache</c> under
    /// <see cref="VmapBakedCache.DecorBlob"/> keyed by <c>(mapHash, recipeFingerprint, themeContentHash)</c>,
    /// preserving any existing sibling blobs (e.g. <c>"lightmaps"</c>, <c>"occluders"</c>) for the same map.
    /// </summary>
    public static void Save(
        string cacheDir,
        string mapHash,
        string recipeFingerprint,
        string themeContentHash,
        DecorSolution solution)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDir);
        ArgumentException.ThrowIfNullOrEmpty(mapHash);
        ArgumentException.ThrowIfNullOrEmpty(recipeFingerprint);
        ArgumentException.ThrowIfNullOrEmpty(themeContentHash);
        ArgumentNullException.ThrowIfNull(solution);

        string combinedKey = ComputeCacheRecipeHash(recipeFingerprint, themeContentHash);
        var nextBaked = new VmapBakedCache
        {
            DocumentHash = mapHash,
            RecipeHash = combinedKey,
        };

        // Preserve any non-decor blobs (lightmaps, occluders) already cached for this exact document hash.
        if (VmapBuildCache.TryLoadBaked(cacheDir, mapHash, expectedRecipeHash: null, out VmapBakedCache? existing, out _))
        {
            foreach (KeyValuePair<string, byte[]> kv in existing.Blobs)
            {
                if (kv.Key is VmapBakedCache.DecorBlob or DecorRadiance.Blob)
                    continue;
                nextBaked.SetBlob(kv.Key, kv.Value, existing.GetBlobVersion(kv.Key));
            }
        }

        DecorCacheCodec.WriteToBakedCache(nextBaked, solution);
        VmapBuildCache.SaveBaked(cacheDir, mapHash, nextBaked);
    }

    /// <summary>
    /// Convenience overload computing <c>mapHash</c>, <c>recipeFingerprint</c>, and <c>themeContentHash</c>
    /// directly from <paramref name="doc"/> and <paramref name="theme"/>.
    /// </summary>
    public static void Save(
        string cacheDir,
        VmapDocument doc,
        DecorThemePack theme,
        DecorSolution solution,
        DecorRecipeState? recipeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(solution);

        string mapHash = VmapBuildCache.ComputeDocumentHash(doc);
        string recipeFp = ComputeRecipeFingerprint(recipeOverride ?? doc.Decor.Recipe, doc.Decor.Corrections);
        string themeHash = theme.ComputeContentHash();
        Save(cacheDir, mapHash, recipeFp, themeHash, solution);
    }

    /// <summary>
    /// Load a cached <see cref="DecorSolution"/> from P6 <c>baked.vcache</c> when valid; otherwise run
    /// <see cref="DecorSolver.Solve"/> and best-effort persist the solved result to <paramref name="cacheDir"/>.
    /// </summary>
    public static DecorSolution GetOrSolve(
        VmapDocument doc,
        InterpretedMap map,
        DecorThemePack theme,
        string? cacheDir,
        out bool cacheHit,
        out string? missReason,
        DecorRecipeState? recipeOverride = null,
        DecorFieldSampler? fields = null,
        DecorThemeCatalog? themeCatalog = null,
        DecorFairnessSettings? fairnessSettings = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(theme);

        string mapHash = VmapBuildCache.ComputeDocumentHash(doc);
        string recipeFp = ComputeRecipeFingerprint(recipeOverride ?? doc.Decor.Recipe, doc.Decor.Corrections);
        string themeHash = theme.ComputeContentHash();
        missReason = null;

        if (!string.IsNullOrEmpty(cacheDir)
            && TryLoad(cacheDir, mapHash, recipeFp, themeHash, out DecorSolution? cached, out missReason))
        {
            cacheHit = true;
            return cached;
        }

        if (string.IsNullOrEmpty(cacheDir))
            missReason = "no cache directory configured";

        cacheHit = false;
        DecorSolution solved = DecorSolver.Solve(doc, map, theme, recipeOverride, fields, themeCatalog, fairnessSettings);

        if (!string.IsNullOrEmpty(cacheDir))
        {
            try
            {
                Save(cacheDir, mapHash, recipeFp, themeHash, solved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cache write: read-only locations must never prevent live solving.
            }
        }

        return solved;
    }

    private static bool TryExtractSolution(
        VmapBakedCache baked,
        string expectedThemeHash,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? missReason)
    {
        if (!DecorCacheCodec.TryReadFromBakedCache(baked, out solution, out string? decodeError))
        {
            missReason = decodeError ?? "decor cache blob unreadable";
            solution = null;
            return false;
        }

        if (!string.IsNullOrEmpty(solution.ThemeContentHash)
            && !string.Equals(solution.ThemeContentHash, expectedThemeHash, StringComparison.Ordinal))
        {
            missReason = "decor cache stale: theme pack content hash mismatch";
            solution = null;
            return false;
        }

        missReason = null;
        return true;
    }

    private static void WriteNullableInt(BufferedHash hasher, int? v)
    {
        DecorDeterministicHash.WriteBool(hasher, v.HasValue);
        if (v.HasValue)
            DecorDeterministicHash.WriteInt(hasher, v.Value);
    }

    private static void WriteNullableFloat(BufferedHash hasher, float? v)
    {
        DecorDeterministicHash.WriteBool(hasher, v.HasValue);
        if (v.HasValue)
            DecorDeterministicHash.WriteFloat(hasher, v.Value);
    }
}
