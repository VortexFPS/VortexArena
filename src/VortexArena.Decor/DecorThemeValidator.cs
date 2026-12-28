using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public enum DecorDiagnosticSeverity
{
    Warning = 0,
    Error = 1,
}

/// <summary>One validation finding on a <see cref="DecorThemePack"/>.</summary>
public readonly record struct DecorThemeDiagnostic(
    DecorDiagnosticSeverity Severity,
    string Code,
    string Path,
    string Message);

/// <summary>Result of running <see cref="DecorThemeValidator.Validate"/> on a <see cref="DecorThemePack"/>.</summary>
public sealed class DecorThemeValidationResult
{
    public DecorThemeValidationResult(IReadOnlyList<DecorThemeDiagnostic> diagnostics)
    {
        Diagnostics = diagnostics;
        Errors = diagnostics.Where(d => d.Severity == DecorDiagnosticSeverity.Error).ToArray();
        Warnings = diagnostics.Where(d => d.Severity == DecorDiagnosticSeverity.Warning).ToArray();
    }

    public IReadOnlyList<DecorThemeDiagnostic> Diagnostics { get; }
    public IReadOnlyList<DecorThemeDiagnostic> Errors { get; }
    public IReadOnlyList<DecorThemeDiagnostic> Warnings { get; }
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Strict data-only validator for <see cref="DecorThemePack"/> (backlog D11, plan §11.5–§11.6).
/// Verifies identifiers, uniqueness, variants, role materials, weathering/overgrowth layer caps,
/// finite colour grades, kit profile/module/prop registry membership, fairness relief sanity limits,
/// and optional texture-existence warnings. Executes zero untrusted code.
/// </summary>
public static class DecorThemeValidator
{
    /// <summary>Default fairness relief limit where a player can touch a wall (up to 96 units above floor).</summary>
    public const float TouchReliefLimit = 8f;

    /// <summary>Default fairness relief limit above player reach (96+ units above floor).</summary>
    public const float HighReliefLimit = 24f;

    /// <summary>Hard sanity cap beyond which a relief rule is treated as an error.</summary>
    public const float MaxSanityReliefDepth = 64f;

    /// <summary>Height above floor below which touch-level relief limits apply.</summary>
    public const float TouchHeightThreshold = 96f;

    /// <summary>Maximum allowed identifier length.</summary>
    public const int MaxIdLength = 64;

    /// <summary>
    /// Validate <paramref name="pack"/>. Optionally pass <paramref name="availableTextures"/> to emit
    /// warnings for any referenced textures not present in the game/pack texture set.
    /// </summary>
    public static DecorThemeValidationResult Validate(
        DecorThemePack pack,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(pack);

        var diags = new List<DecorThemeDiagnostic>();

        // Metadata
        if (!IsValidIdentifier(pack.Id))
            AddError(diags, "INVALID_THEME_ID", "theme.id", $"Theme id '{pack.Id}' must be 1..{MaxIdLength} lowercase ASCII [a-z0-9_-].");

        if (string.IsNullOrWhiteSpace(pack.DisplayName))
            AddError(diags, "MISSING_DISPLAY_NAME", "theme.display_name", "Theme must have a non-empty display name.");

        if (pack.Version < 1)
            AddError(diags, "INVALID_VERSION", "theme.version", $"Theme version must be >= 1 (got {pack.Version}).");

        if (!Enum.IsDefined(pack.Category))
            AddError(diags, "INVALID_CATEGORY", "theme.category", $"Unknown theme category '{pack.Category}'.");

        if (!Enum.IsDefined(pack.AssetSource))
            AddError(diags, "INVALID_ASSET_SOURCE", "theme.asset_source", $"Unknown asset source '{pack.AssetSource}'.");

        // Fairness: KeepCollision must always be true
        if (!pack.GameplayKeep.KeepCollision)
        {
            AddError(diags, "COLLISION_FAIRNESS_VIOLATION", "theme.gameplay_keep.keep_collision",
                "keep_collision must always be true; decoration is never allowed to alter map collision.");
        }

        // Base role materials (validate in deterministic enum order)
        foreach (SurfaceRole role in pack.Materials.Keys.OrderBy(r => (int)r))
        {
            ValidateRoleMaterial(diags, $"materials.{role}", role, pack.Materials[role], availableTextures);
        }

        // Variants
        if (pack.Variants.Count == 0)
        {
            AddError(diags, "NO_VARIANTS", "theme.variants", "Theme must define at least one variant.");
        }
        else
        {
            var seenVariantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pack.Variants.Count; i++)
            {
                DecorVariantSpec v = pack.Variants[i];
                string vPath = $"variants[{i}]";

                if (!IsValidIdentifier(v.Id))
                    AddError(diags, "INVALID_VARIANT_ID", $"{vPath}.id", $"Variant id '{v.Id}' must be 1..{MaxIdLength} lowercase ASCII [a-z0-9_-].");
                else if (!seenVariantIds.Add(v.Id))
                    AddError(diags, "DUPLICATE_VARIANT_ID", $"{vPath}.id", $"Duplicate variant id '{v.Id}'.");

                if (string.IsNullOrWhiteSpace(v.DisplayName))
                    AddError(diags, "MISSING_VARIANT_NAME", $"{vPath}.display_name", $"Variant '{v.Id}' must have a non-empty display name.");

                ValidateGrade(diags, $"{vPath}.grade", v.GlobalGrade);

                CheckRange(diags, "INVALID_BIAS", $"{vPath}.dirt_bias", v.DirtBias, 0f, 4f);
                CheckRange(diags, "INVALID_BIAS", $"{vPath}.wear_bias", v.WearBias, 0f, 4f);
                CheckRange(diags, "INVALID_BIAS", $"{vPath}.greenery_bias", v.GreeneryBias, 0f, 4f);
                CheckRange(diags, "INVALID_LIGHT_WARMTH", $"{vPath}.light_warmth", v.LightWarmth, -2f, 2f);
                CheckRange(diags, "INVALID_BRIGHTNESS", $"{vPath}.brightness", v.Brightness, 0.05f, 4f);

                ValidateColorVec(diags, $"{vPath}.sun_color", v.SunColor, maxChannel: 16f);
                ValidateColorVec(diags, $"{vPath}.ambient_color", v.AmbientColor, maxChannel: 4f);
                ValidateColorVec(diags, $"{vPath}.fog_color", v.FogColor, maxChannel: 4f);
                CheckRange(diags, "INVALID_FOG_DENSITY", $"{vPath}.fog_density", v.FogDensity, 0f, 1f);

                if (!IsFiniteVec3(v.SunDirection))
                    AddError(diags, "NON_FINITE_VECTOR", $"{vPath}.sun_direction", "Sun direction must be finite.");
                else if (v.SunColor.LengthSquared() > 1e-6f && v.SunDirection.LengthSquared() < 1e-6f)
                    AddError(diags, "ZERO_SUN_DIRECTION", $"{vPath}.sun_direction", "Sun direction must be non-zero when sun_color is active.");

                if (!string.IsNullOrEmpty(v.SkyId) && !IsSafeAssetPath(v.SkyId))
                    AddError(diags, "UNSAFE_SKY_ID", $"{vPath}.sky", $"Sky id '{v.SkyId}' contains disallowed path characters.");

                foreach (SurfaceRole role in v.MaterialOverrides.Keys.OrderBy(r => (int)r))
                {
                    ValidateRoleMaterial(diags, $"{vPath}.overrides.{role}", role, v.MaterialOverrides[role], availableTextures);
                }

                foreach (var (district, paint) in v.Paint)
                {
                    if (!pack.Districts.Any(d => string.Equals(d.Id, district, StringComparison.OrdinalIgnoreCase)))
                        AddError(diags, "UNKNOWN_DISTRICT", $"{vPath}.paint.{district}", $"Variant '{v.Id}' paints district '{district}', which the theme does not have.");
                    foreach (var (name, color) in paint.Colours)
                        if (color is { } c) ValidateColorVec(diags, $"{vPath}.paint.{district}.{name}", c, maxChannel: name == "light" ? 4f : 1f);
                }
            }
        }

        ValidateColorVec(diags, "ground.rock", pack.Ground.Rock, maxChannel: 1f);
        ValidateColorVec(diags, "ground.soil", pack.Ground.Soil, maxChannel: 1f);
        CheckRange(diags, "INVALID_GROUND_COVER", "ground.cover", pack.Ground.Cover, 0f, 1f);
        CheckRange(diags, "INVALID_GROUND_GRAIN", "ground.grain", pack.Ground.Grain, 0f, 1f);

        ValidateColorVec(diags, "water.body", pack.Water.Body, maxChannel: 1f);
        CheckRange(diags, "INVALID_WATER_CLARITY", "water.clarity", pack.Water.Clarity, .1f, 4f);

        // A style that is not known would quietly give plain walls and the standard lamp.
        foreach (var (name, style, known) in new[]
        {
            ("like", pack.Craft.Like, DecorKitGeometry.CrestThemes), ("paint", pack.Craft.Paint, DecorKitGeometry.CrestThemes),
            ("lamps", pack.Craft.Lamps, DecorKitGeometry.LampStyles), ("crest", pack.Craft.Crest, DecorKitGeometry.CrestStyles),
        })
            if (style.Length > 0 && !known.Contains(style))
                AddError(diags, "UNKNOWN_CRAFT", $"craft.{name}", $"'{style}' is not one of the built-in styles: {string.Join(", ", known)}.");
        foreach (var (name, set) in new[] { ("walls", pack.Craft.Walls), ("floors", pack.Craft.Floors) })
            if (!Enum.IsDefined(set)) AddError(diags, "UNKNOWN_CRAFT", $"craft.{name}", $"Unknown material '{set}'.");

        var districtIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pack.Districts.Count; i++)
        {
            var d = pack.Districts[i];
            string path = $"districts[{i}]";
            if (!IsValidIdentifier(d.Id))
                AddError(diags, "INVALID_DISTRICT_ID", $"{path}.id", $"District id '{d.Id}' must be 1..{MaxIdLength} lowercase ASCII [a-z0-9_-].");
            else if (!districtIds.Add(d.Id))
                AddError(diags, "DUPLICATE_DISTRICT_ID", $"{path}.id", $"Duplicate district id '{d.Id}'.");
            if (string.IsNullOrWhiteSpace(d.DisplayName))
                AddError(diags, "MISSING_DISTRICT_NAME", $"{path}.display_name", $"District '{d.Id}' must have a display name.");
            foreach (var (name, color) in new[] { ("wall", d.Wall), ("dado", d.Dado), ("frame", d.Frame), ("metal", d.Metal), ("accent", d.Accent),
                ("floor", d.Floor), ("tile", d.Tile) })
                ValidateColorVec(diags, $"{path}.{name}", color, maxChannel: 1f);
            ValidateColorVec(diags, $"{path}.light", d.Light, maxChannel: 4f);
            CheckRange(diags, "INVALID_BAYS", $"{path}.bays", d.Bays, .5f, 2f);
            CheckRange(diags, "INVALID_MOTIF", $"{path}.motif", d.Motif, 0, 7);
            if (d.Paving is >= DecorPaving.Coffer || !Enum.IsDefined(d.Paving))
                AddError(diags, "INVALID_PAVING", $"{path}.paving", $"'{d.Paving}' is not a floor pattern.");
            if (d.Soffit is not (DecorPaving.None or DecorPaving.Coffer or DecorPaving.Panel or DecorPaving.Board))
                AddError(diags, "INVALID_SOFFIT", $"{path}.soffit", $"'{d.Soffit}' is not a ceiling pattern.");
        }

        // Kit rules
        var seenRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pack.KitRules.Count; i++)
        {
            DecorKitRule r = pack.KitRules[i];
            string rPath = $"kit[{i}]";

            if (!IsValidIdentifier(r.RuleId))
                AddError(diags, "INVALID_RULE_ID", $"{rPath}.rule_id", $"Kit rule id '{r.RuleId}' must be 1..{MaxIdLength} lowercase ASCII [a-z0-9_-].");
            else if (!seenRuleIds.Add(r.RuleId))
                AddError(diags, "DUPLICATE_RULE_ID", $"{rPath}.rule_id", $"Duplicate kit rule id '{r.RuleId}'.");

            bool validKind = Enum.IsDefined(r.Kind);
            if (!validKind)
                AddError(diags, "INVALID_RULE_KIND", $"{rPath}.kind", $"Unknown kit rule kind '{r.Kind}'.");

            if (!Enum.IsDefined(r.TargetClass))
                AddError(diags, "INVALID_TARGET_CLASS", $"{rPath}.target", $"Unknown target class '{r.TargetClass}'.");

            if (!Enum.IsDefined(r.MaterialRole))
                AddError(diags, "INVALID_MATERIAL_ROLE", $"{rPath}.material_role", $"Unknown material role '{r.MaterialRole}'.");

            if (!Enum.IsDefined(r.SecondaryRole))
                AddError(diags, "INVALID_SECONDARY_ROLE", $"{rPath}.secondary_role", $"Unknown secondary role '{r.SecondaryRole}'.");

            if (!Enum.IsDefined(r.ScaleDial))
                AddError(diags, "INVALID_DIAL", $"{rPath}.dial", $"Unknown dial kind '{r.ScaleDial}'.");

            if (string.IsNullOrWhiteSpace(r.ProfileOrModuleId))
            {
                AddError(diags, "MISSING_KIT_ID", $"{rPath}.profile", $"Kit rule '{r.RuleId}' must specify a profile/module/prop id.");
            }
            else if (validKind && !DecorKitGeometry.IsKnownKitId(r.Kind, r.ProfileOrModuleId))
            {
                AddError(diags, "UNKNOWN_KIT_ID", $"{rPath}.profile",
                    $"Kit id '{r.ProfileOrModuleId}' is not a known {r.Kind} profile/module/prop.");
            }

            if (r.TargetClass == DecorTargetClass.Panel)
            {
                if (r.Kind != DecorKitRuleKind.Module || !DecorKitGeometry.IsPanel(r.ProfileOrModuleId ?? string.Empty))
                    AddError(diags, "INVALID_PANEL", $"{rPath}.profile", "Panels require a surface-mounted panel module.");
                if (!r.EmitsLight)
                    ValidateColorVec(diags, $"{rPath}.light_color", r.LightColor, maxChannel: 16f);
            }

            if ((r.TargetClass == DecorTargetClass.WallField) != DecorKitGeometry.IsOrder(r.ProfileOrModuleId))
                AddError(diags, "INVALID_WALL_ORDER", $"{rPath}.profile", "A wall field takes an order_* module, and an order_* module needs a wall field.");
            else if (r.TargetClass == DecorTargetClass.WallField && (r.Kind != DecorKitRuleKind.Module || r.Width < 64 || r.Height is not (0 or >= 24 and <= 80)))
                AddError(diags, "INVALID_WALL_ORDER", $"{rPath}.width", "A wall order is a module with bays of 64 or more and a rail at 0 or 24 to 80.");

            // Dimensions & fairness relief sanity checks
            if (!float.IsFinite(r.ReliefDepth) || r.ReliefDepth < 0f || r.ReliefDepth > MaxSanityReliefDepth)
            {
                AddError(diags, "INVALID_RELIEF_DEPTH", $"{rPath}.relief_depth",
                    $"Relief depth {r.ReliefDepth} is out of valid range [0, {MaxSanityReliefDepth}].");
            }
            else if (!r.SoftPiece && r.Kind is DecorKitRuleKind.Sweep or DecorKitRuleKind.Module)
            {
                if (r.MinHeightAboveFloor < TouchHeightThreshold && r.ReliefDepth > TouchReliefLimit)
                {
                    AddWarning(diags, "RELIEF_EXCEEDS_TOUCH_LIMIT", $"{rPath}.relief_depth",
                        $"Rule '{r.RuleId}' protrudes {r.ReliefDepth:0.##} units below {TouchHeightThreshold}u (default fairness touch limit is {TouchReliefLimit}u).");
                }
                else if (r.ReliefDepth > HighReliefLimit)
                {
                    AddWarning(diags, "RELIEF_EXCEEDS_HIGH_LIMIT", $"{rPath}.relief_depth",
                        $"Rule '{r.RuleId}' protrudes {r.ReliefDepth:0.##} units (default upper fairness limit is {HighReliefLimit}u).");
                }
            }

            CheckNonNegativeFinite(diags, "INVALID_DIMENSION", $"{rPath}.width", r.Width);
            CheckNonNegativeFinite(diags, "INVALID_DIMENSION", $"{rPath}.height", r.Height);
            CheckNonNegativeFinite(diags, "INVALID_SPACING", $"{rPath}.spacing", r.Spacing);
            CheckNonNegativeFinite(diags, "INVALID_SPAN", $"{rPath}.min_span", r.MinSpan);
            CheckNonNegativeFinite(diags, "INVALID_SPAN", $"{rPath}.max_span", r.MaxSpan);
            if (float.IsFinite(r.MinSpan) && float.IsFinite(r.MaxSpan) && r.MaxSpan > 0f && r.MinSpan > r.MaxSpan)
                AddError(diags, "INVERTED_SPAN_RANGE", $"{rPath}.min_span", $"min_span ({r.MinSpan}) exceeds max_span ({r.MaxSpan}).");

            CheckNonNegativeFinite(diags, "INVALID_MIN_HEIGHT", $"{rPath}.min_height", r.MinHeightAboveFloor);
            CheckRange(diags, "INVALID_DENSITY", $"{rPath}.density_weight", r.DensityWeight, 0f, 10f);
            CheckRange(diags, "INVALID_DIAL_SENSITIVITY", $"{rPath}.dial_sensitivity", r.DialSensitivity, 0f, 4f);

            if (r.EmitsLight)
            {
                ValidateColorVec(diags, $"{rPath}.light_color", r.LightColor, maxChannel: 16f);
                if (IsFiniteVec3(r.LightColor) && r.LightColor.LengthSquared() < 1e-6f)
                    AddError(diags, "ZERO_LIGHT_COLOR", $"{rPath}.light_color", "Emissive rule must have non-zero light_color.");
                if (!float.IsFinite(r.LightIntensity) || r.LightIntensity <= 0f)
                    AddError(diags, "INVALID_LIGHT_INTENSITY", $"{rPath}.light_intensity", "Emissive rule must have positive light_intensity.");
                if (!float.IsFinite(r.LightRadius) || r.LightRadius <= 0f)
                    AddError(diags, "INVALID_LIGHT_RADIUS", $"{rPath}.light_radius", "Emissive rule must have positive light_radius.");
            }

            if (string.IsNullOrWhiteSpace(r.PlainReason))
            {
                AddWarning(diags, "MISSING_REASON", $"{rPath}.reason",
                    $"Rule '{r.RuleId}' has no plain-language reason for the D16 'Why is this here' inspector.");
            }
        }

        return new DecorThemeValidationResult(diags);
    }

    private static void ValidateRoleMaterial(
        List<DecorThemeDiagnostic> diags,
        string path,
        SurfaceRole keyRole,
        DecorRoleMaterialSpec spec,
        IReadOnlySet<string>? availableTextures)
    {
        if (!Enum.IsDefined(keyRole))
            AddError(diags, "INVALID_SURFACE_ROLE", path, $"Unknown surface role '{keyRole}'.");
        else if (spec.Role != keyRole)
            AddError(diags, "MISMATCHED_SURFACE_ROLE", path, $"Material entry under '{keyRole}' declares Role '{spec.Role}'.");

        ValidateTextureRef(diags, $"{path}.base_texture", spec.BaseTexture, availableTextures);
        ValidateGrade(diags, $"{path}.base_grade", spec.BaseGrade);

        if (!float.IsFinite(spec.TexScale) || spec.TexScale <= 0f || spec.TexScale > 256f)
            AddError(diags, "INVALID_TEX_SCALE", $"{path}.tex_scale", $"tex_scale must be finite in (0, 256] (got {spec.TexScale}).");

        if (spec.OverlayLayers.Count > DecorRoleMaterialSpec.MaxOverlayLayers)
        {
            AddError(diags, "TOO_MANY_OVERLAY_LAYERS", $"{path}.overlay_layers",
                $"Role '{keyRole}' defines {spec.OverlayLayers.Count} overlay layers; maximum supported is {DecorRoleMaterialSpec.MaxOverlayLayers}.");
        }

        for (int i = 0; i < spec.OverlayLayers.Count; i++)
        {
            DecorMaterialLayerSpec layer = spec.OverlayLayers[i];
            string lPath = $"{path}.layer[{i}]";

            ValidateTextureRef(diags, $"{lPath}.texture", layer.Texture, availableTextures);

            if (!Enum.IsDefined(layer.Channel) || layer.Channel == WeatheringChannel.None)
                AddError(diags, "INVALID_WEATHERING_CHANNEL", $"{lPath}.channel",
                    $"Overlay layer must specify an active WeatheringChannel (got '{layer.Channel}').");

            if (!Enum.IsDefined(layer.BlendMode))
                AddError(diags, "INVALID_BLEND_MODE", $"{lPath}.blend", $"Unknown blend mode '{layer.BlendMode}'.");

            CheckRange(diags, "INVALID_LAYER_STRENGTH", $"{lPath}.strength", layer.Strength, 0f, 1f);
            CheckRange(diags, "INVALID_LAYER_CONTRAST", $"{lPath}.contrast", layer.Contrast, 0.05f, 16f);

            if (!float.IsFinite(layer.Scale) || layer.Scale <= 0f || layer.Scale > 256f)
                AddError(diags, "INVALID_LAYER_SCALE", $"{lPath}.scale", $"Layer scale must be finite in (0, 256] (got {layer.Scale}).");

            if (!float.IsFinite(layer.HeightMin) || !float.IsFinite(layer.HeightMax))
                AddError(diags, "NON_FINITE_HEIGHT", $"{lPath}.height", "Layer height_min and height_max must be finite.");
            else if (layer.HeightMax > 0f && layer.HeightMin > layer.HeightMax)
                AddError(diags, "INVERTED_HEIGHT_RANGE", $"{lPath}.height", $"height_min ({layer.HeightMin}) exceeds height_max ({layer.HeightMax}).");

            ValidateGrade(diags, $"{lPath}.grade", layer.Grade);
        }
    }

    private static void ValidateTextureRef(
        List<DecorThemeDiagnostic> diags,
        string path,
        string texture,
        IReadOnlySet<string>? availableTextures)
    {
        if (string.IsNullOrWhiteSpace(texture))
        {
            AddError(diags, "MISSING_TEXTURE_NAME", path, "Texture reference must be non-empty.");
            return;
        }
        if (!IsSafeAssetPath(texture))
        {
            AddError(diags, "UNSAFE_TEXTURE_PATH", path, $"Texture path '{texture}' contains disallowed path traversal or control characters.");
            return;
        }
        if (availableTextures is not null && !availableTextures.Contains(texture))
        {
            AddWarning(diags, "MISSING_TEXTURE", path, $"Texture '{texture}' was not found in the available texture set.");
        }
    }

    private static void ValidateGrade(List<DecorThemeDiagnostic> diags, string path, DecorColorGrade grade)
    {
        if (!grade.IsFiniteAndValid)
        {
            AddError(diags, "INVALID_COLOR_GRADE", path,
                "Color grade must have finite values with non-negative tint, saturation, contrast, and brightness.");
            return;
        }

        if (grade.TintRgb.X > DecorColorGrade.MaxMultiplier
            || grade.TintRgb.Y > DecorColorGrade.MaxMultiplier
            || grade.TintRgb.Z > DecorColorGrade.MaxMultiplier
            || grade.Saturation > DecorColorGrade.MaxMultiplier
            || grade.Contrast > DecorColorGrade.MaxMultiplier
            || grade.Brightness > DecorColorGrade.MaxMultiplier)
        {
            AddError(diags, "COLOR_GRADE_OUT_OF_RANGE", path,
                $"Color grade multipliers must be <= {DecorColorGrade.MaxMultiplier}.");
        }
    }

    private static void ValidateColorVec(List<DecorThemeDiagnostic> diags, string path, Vector3 v, float maxChannel)
    {
        if (!IsFiniteVec3(v))
        {
            AddError(diags, "NON_FINITE_COLOR", path, "Color vector must be finite.");
            return;
        }
        if (v.X < 0f || v.Y < 0f || v.Z < 0f || v.X > maxChannel || v.Y > maxChannel || v.Z > maxChannel)
        {
            AddError(diags, "COLOR_OUT_OF_RANGE", path, $"Color components must be in [0, {maxChannel}].");
        }
    }

    private static void CheckRange(
        List<DecorThemeDiagnostic> diags, string code, string path, float value, float min, float max)
    {
        if (!float.IsFinite(value) || value < min || value > max)
            AddError(diags, code, path, $"Value {value} must be finite and within [{min}, {max}].");
    }

    private static void CheckNonNegativeFinite(List<DecorThemeDiagnostic> diags, string code, string path, float value)
    {
        if (!float.IsFinite(value) || value < 0f)
            AddError(diags, code, path, $"Value {value} must be finite and >= 0.");
    }

    private static bool IsFiniteVec3(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static bool IsValidIdentifier(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
            return false;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool ok = (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '_'
                || c == '-';
            if (!ok)
                return false;
        }
        return true;
    }

    private static bool IsSafeAssetPath(string path)
    {
        if (path.StartsWith('/') || path.StartsWith('\\') || path.Contains("..", StringComparison.Ordinal))
            return false;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (char.IsControl(c) || c == ':')
                return false;
        }
        return true;
    }

    private static void AddError(List<DecorThemeDiagnostic> diags, string code, string path, string msg)
        => diags.Add(new DecorThemeDiagnostic(DecorDiagnosticSeverity.Error, code, path, msg));

    private static void AddWarning(List<DecorThemeDiagnostic> diags, string code, string path, string msg)
        => diags.Add(new DecorThemeDiagnostic(DecorDiagnosticSeverity.Warning, code, path, msg));
}
