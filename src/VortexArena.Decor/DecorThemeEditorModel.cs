using System.Numerics;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Pure Godot-free editing session and mutation model for the "Make your own style" editor
/// (backlog D21, plan §11.5–§11.6 &amp; §15 decision O3-A).
///
/// Wraps an editable draft <see cref="DecorThemePack"/> cloned from any shipped or custom theme (or created
/// blank), tracks a deep-snapshot undo/redo stack, runs live <see cref="DecorThemeValidator.Validate"/>
/// after every edit, raises <see cref="DraftChanged"/> for immediate viewport re-solving, and writes
/// validated <c>.vtheme</c> files atomically to the user gamedir (<c>decor/themes/&lt;id&gt;.vtheme</c>).
/// </summary>
public sealed class DecorThemeEditorSession
{
    /// <summary>Maximum number of undo snapshots retained per editing session.</summary>
    public const int MaxHistoryDepth = 128;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>All 17 architectural surface roles in canonical enum order.</summary>
    public static IReadOnlyList<SurfaceRole> AllSurfaceRoles { get; } = Enum.GetValues<SurfaceRole>();

    /// <summary>All active weathering &amp; plant-growth channels (excludes <see cref="WeatheringChannel.None"/>).</summary>
    public static IReadOnlyList<WeatheringChannel> ActiveWeatheringChannels { get; } =
        Enum.GetValues<WeatheringChannel>().Where(c => c != WeatheringChannel.None).ToArray();

    /// <summary>All theme categories in canonical order.</summary>
    public static IReadOnlyList<DecorThemeCategory> AllCategories { get; } = Enum.GetValues<DecorThemeCategory>();

    /// <summary>All kit rule geometry kinds in canonical order.</summary>
    public static IReadOnlyList<DecorKitRuleKind> AllKitRuleKinds { get; } = Enum.GetValues<DecorKitRuleKind>();

    /// <summary>All architectural target classes in canonical order.</summary>
    public static IReadOnlyList<DecorTargetClass> AllTargetClasses { get; } = Enum.GetValues<DecorTargetClass>();

    /// <summary>All user-dial bindings in canonical order.</summary>
    public static IReadOnlyList<DecorDialKind> AllDialKinds { get; } = Enum.GetValues<DecorDialKind>();

    /// <summary>All face-layer blend modes supported on overlay layers.</summary>
    public static IReadOnlyList<VmapBlend> AllBlendModes { get; } = Enum.GetValues<VmapBlend>();

    /// <summary>Shipped skybox identifiers verified across the bundled <c>data/decor/themes/*.vtheme</c> packs.</summary>
    public static IReadOnlyList<string> ShippedSkyIds { get; } = new[]
    {
        "textures/skies/calm_sea",
        "textures/skies/distant_sunset",
        "textures/skies/exosystem",
        "textures/skies/exosystem2",
        "textures/skies/extragalactic_asteroids",
        "textures/skies/extragalactic_nebulae",
        "textures/skies/extragalactic_planets",
        "textures/skies/heaven",
        "textures/skies/polluted_earth",
        "textures/skies/purple_nebulae",
    };

    private readonly record struct HistoryEntry(
        DecorThemePack Snapshot,
        string Description,
        string? CoalesceKey);

    private readonly List<HistoryEntry> _undoStack = new();
    private readonly List<HistoryEntry> _redoStack = new();
    private readonly Dictionary<string, float> _savedRuleWeights = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlySet<string>? _availableTextures;
    private string? _savedContentHash;
    private bool _coalesceOpen;

    private DecorThemeEditorSession(
        DecorThemePack initialDraft,
        string? sourceThemeId,
        IReadOnlySet<string>? availableTextures,
        bool initiallySaved)
    {
        Draft = initialDraft;
        SourceThemeId = sourceThemeId;
        _availableTextures = availableTextures;
        Validation = DecorThemeValidator.Validate(Draft, _availableTextures);
        _savedContentHash = initiallySaved ? Draft.ComputeContentHash() : null;
        IsDirty = !initiallySaved;
    }

    // =============================================================================================
    //  Factories
    // =============================================================================================

    /// <summary>
    /// Create an editable draft session by deep-cloning <paramref name="source"/> with a sanitized
    /// <c>[a-z0-9_]+</c> identifier and <see cref="DecorAssetSource.Custom"/> provenance.
    /// </summary>
    public static DecorThemeEditorSession CloneFrom(
        DecorThemePack source,
        string newId,
        string newDisplayName,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        string fallbackId = SanitizeId($"{source.Id}_custom", "custom_style");
        string sanitizedId = SanitizeId(newId, fallbackId);
        string resolvedName = string.IsNullOrWhiteSpace(newDisplayName)
            ? (string.IsNullOrWhiteSpace(source.DisplayName) ? "Custom Style" : $"{source.DisplayName} (Custom)")
            : newDisplayName.Trim();

        DecorThemePack cloned = DeepClone(source);
        DecorThemePack draft = new()
        {
            Id = sanitizedId,
            DisplayName = resolvedName,
            Version = Math.Max(1, cloned.Version),
            Category = cloned.Category,
            Description = cloned.Description,
            AssetSource = DecorAssetSource.Custom,
            Tags = cloned.Tags,
            Materials = cloned.Materials,
            Variants = cloned.Variants.Count > 0 ? cloned.Variants : new[] { CreateDefaultVariant() },
            KitRules = cloned.KitRules,
            Districts = cloned.Districts,
            Ground = cloned.Ground,
            Water = cloned.Water,
            Craft = cloned.Craft,
            GameplayKeep = new DecorGameplayKeepDefaults(
                KeepCollision: true,
                KeepItems: cloned.GameplayKeep.KeepItems,
                KeepCustomTextures: cloned.GameplayKeep.KeepCustomTextures,
                KeepCustomLights: cloned.GameplayKeep.KeepCustomLights),
        };

        return new DecorThemeEditorSession(draft, source.Id, availableTextures, initiallySaved: false);
    }

    /// <summary>
    /// Create a clean valid template draft with all 17 <see cref="SurfaceRole"/> materials populated
    /// from neutral shipped textures and one default variant.
    /// </summary>
    public static DecorThemeEditorSession CreateBlank(
        string newId,
        string newDisplayName,
        IReadOnlySet<string>? availableTextures = null)
    {
        string sanitizedId = SanitizeId(newId, "custom_style");
        string resolvedName = string.IsNullOrWhiteSpace(newDisplayName)
            ? "Custom Style"
            : newDisplayName.Trim();

        var materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>(AllSurfaceRoles.Count);
        for (int i = 0; i < AllSurfaceRoles.Count; i++)
        {
            SurfaceRole role = AllSurfaceRoles[i];
            materials[role] = CreateDefaultRoleMaterial(role);
        }

        DecorThemePack draft = new()
        {
            Id = sanitizedId,
            DisplayName = resolvedName,
            Version = 1,
            Category = DecorThemeCategory.Minimal,
            Description = "Custom procedural decoration style.",
            AssetSource = DecorAssetSource.Custom,
            Tags = new[] { "custom" },
            Materials = materials,
            Variants = new[] { CreateDefaultVariant() },
            KitRules = Array.Empty<DecorKitRule>(),
            GameplayKeep = DecorGameplayKeepDefaults.Default,
        };

        return new DecorThemeEditorSession(draft, sourceThemeId: null, availableTextures, initiallySaved: false);
    }

    /// <summary>
    /// Open an existing custom <see cref="DecorThemePack"/> directly for further editing while preserving
    /// its identifier (marked clean until the first edit).
    /// </summary>
    public static DecorThemeEditorSession EditExisting(
        DecorThemePack existing,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        DecorThemePack draft = DeepClone(existing);
        return new DecorThemeEditorSession(draft, existing.Id, availableTextures, initiallySaved: true);
    }

    // =============================================================================================
    //  State, Validation & Events
    // =============================================================================================

    /// <summary>Current immutable draft snapshot.</summary>
    public DecorThemePack Draft { get; private set; }

    /// <summary>Original theme ID if this draft was cloned or opened from an existing pack.</summary>
    public string? SourceThemeId { get; }

    /// <summary>Most recent live <see cref="DecorThemeValidator.Validate"/> result for <see cref="Draft"/>.</summary>
    public DecorThemeValidationResult Validation { get; private set; }

    /// <summary>Current live validation errors (must be empty before saving).</summary>
    public IReadOnlyList<DecorThemeDiagnostic> ValidationErrors => Validation.Errors;

    /// <summary>Current live validation warnings (fairness/reason/texture notices).</summary>
    public IReadOnlyList<DecorThemeDiagnostic> ValidationWarnings => Validation.Warnings;

    /// <summary>True when <see cref="Draft"/> has zero validation errors and can be written to disk.</summary>
    public bool IsValidToSave => Validation.IsValid;

    /// <summary>True when <see cref="Draft"/> has unsaved edits compared to the last save.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>Monotonic revision counter incremented on every edit, undo, or redo.</summary>
    public int Revision { get; private set; }

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;

    public string? LastUndoDescription => _undoStack.Count > 0 ? _undoStack[^1].Description : null;
    public string? LastRedoDescription => _redoStack.Count > 0 ? _redoStack[^1].Description : null;

    /// <summary>Raised after every draft mutation, undo, or redo for live preview re-solving.</summary>
    public event Action<DecorThemePack>? DraftChanged;

    // =============================================================================================
    //  Undo / Redo & Validation
    // =============================================================================================

    /// <summary>Step back to the previous draft snapshot.</summary>
    public bool Undo()
    {
        if (_undoStack.Count == 0)
            return false;

        HistoryEntry prev = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _redoStack.Add(new HistoryEntry(Draft, prev.Description, CoalesceKey: null));

        _coalesceOpen = false;
        ApplySnapshot(prev.Snapshot);
        return true;
    }

    /// <summary>Re-apply the most recently undone draft snapshot.</summary>
    public bool Redo()
    {
        if (_redoStack.Count == 0)
            return false;

        HistoryEntry next = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        _undoStack.Add(new HistoryEntry(Draft, next.Description, CoalesceKey: null));

        _coalesceOpen = false;
        ApplySnapshot(next.Snapshot);
        return true;
    }

    /// <summary>
    /// Close any active slider-drag coalescing group so the next edit pushes a fresh undo step.
    /// </summary>
    public void CommitCoalesceGroup() => _coalesceOpen = false;

    /// <summary>Re-run <see cref="DecorThemeValidator.Validate"/> (optionally updating the available texture set).</summary>
    public DecorThemeValidationResult Revalidate(IReadOnlySet<string>? availableTextures = null)
    {
        if (availableTextures is not null)
            _availableTextures = availableTextures;
        Validation = DecorThemeValidator.Validate(Draft, _availableTextures);
        return Validation;
    }

    // =============================================================================================
    //  Pack Metadata & Gameplay Keep
    // =============================================================================================

    /// <summary>
    /// Update the draft's theme identifier. When <paramref name="sanitize"/> is true, normalizes to
    /// <c>[a-z0-9_]+</c>; when false, stores the trimmed input as-is so live validation can diagnose mistakes.
    /// </summary>
    public void SetThemeId(string id, bool sanitize = true, string? coalesceKey = null)
    {
        string nextId = sanitize ? SanitizeId(id, "custom_style") : (id ?? string.Empty).Trim();
        if (string.Equals(Draft.Id, nextId, StringComparison.Ordinal))
            return;

        DecorThemePack next = WithPack(Draft, id: nextId);
        CommitEdit(next, "Change style ID", coalesceKey);
    }

    /// <summary>Edit top-level style metadata fields.</summary>
    public void SetMetadata(
        string? displayName = null,
        DecorThemeCategory? category = null,
        string? description = null,
        IReadOnlyList<string>? tags = null,
        DecorAssetSource? assetSource = null,
        int? version = null,
        string? coalesceKey = null)
    {
        string nextDisplayName = displayName ?? Draft.DisplayName;
        DecorThemeCategory nextCategory = category ?? Draft.Category;
        string nextDescription = description ?? Draft.Description;
        DecorAssetSource nextSource = assetSource ?? Draft.AssetSource;
        int nextVersion = version ?? Draft.Version;
        IReadOnlyList<string> nextTags = tags is not null ? CleanTags(tags) : Draft.Tags;

        if (string.Equals(nextDisplayName, Draft.DisplayName, StringComparison.Ordinal)
            && nextCategory == Draft.Category
            && string.Equals(nextDescription, Draft.Description, StringComparison.Ordinal)
            && nextSource == Draft.AssetSource
            && nextVersion == Draft.Version
            && TagsEqual(nextTags, Draft.Tags))
        {
            return;
        }

        DecorThemePack next = WithPack(
            Draft,
            displayName: nextDisplayName,
            version: nextVersion,
            category: nextCategory,
            description: nextDescription,
            assetSource: nextSource,
            tags: nextTags);

        CommitEdit(next, "Edit style metadata", coalesceKey);
    }

    /// <summary>Convenience helper that parses comma- or space-separated search tags.</summary>
    public void SetTagsFromText(string? rawTags, string? coalesceKey = null)
    {
        string[] parsed = string.IsNullOrWhiteSpace(rawTags)
            ? Array.Empty<string>()
            : rawTags.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        SetMetadata(tags: parsed, coalesceKey: coalesceKey);
    }

    /// <summary>
    /// Update default "Keep from original map" switches. <c>KeepCollision</c> is unconditionally locked to
    /// <c>true</c> by fairness rules.
    /// </summary>
    public void SetGameplayKeep(
        bool? keepItems = null,
        bool? keepCustomTextures = null,
        bool? keepCustomLights = null)
    {
        var nextKeep = new DecorGameplayKeepDefaults(
            KeepCollision: true,
            KeepItems: keepItems ?? Draft.GameplayKeep.KeepItems,
            KeepCustomTextures: keepCustomTextures ?? Draft.GameplayKeep.KeepCustomTextures,
            KeepCustomLights: keepCustomLights ?? Draft.GameplayKeep.KeepCustomLights);

        if (nextKeep == Draft.GameplayKeep)
            return;

        CommitEdit(WithPack(Draft, gameplayKeep: nextKeep), "Update keep switches");
    }

    // =============================================================================================
    //  Variant Operations
    // =============================================================================================

    /// <summary>Add a new variant with a unique sanitized ID and return its index.</summary>
    public int AddVariant(string id, string displayName)
    {
        string baseId = SanitizeId(id, "variant");
        string uniqueId = MakeUniqueVariantId(baseId);
        string resolvedName = string.IsNullOrWhiteSpace(displayName) ? ToTitleFromId(uniqueId) : displayName.Trim();

        DecorVariantSpec added = CreateDefaultVariant(uniqueId, resolvedName);
        var variants = new List<DecorVariantSpec>(Draft.Variants.Count + 1);
        variants.AddRange(Draft.Variants);
        variants.Add(added);

        CommitEdit(WithPack(Draft, variants: variants), $"Add variant '{resolvedName}'");
        return variants.Count - 1;
    }

    /// <summary>Deep-duplicate an existing variant (including overrides) and return the new index.</summary>
    public int DuplicateVariant(int variantIndex, string? newId = null, string? newDisplayName = null)
    {
        ValidateVariantIndex(variantIndex);
        DecorVariantSpec source = Draft.Variants[variantIndex];

        string baseId = SanitizeId(newId, $"{source.Id}_copy");
        string uniqueId = MakeUniqueVariantId(baseId);
        string resolvedName = string.IsNullOrWhiteSpace(newDisplayName)
            ? $"{source.DisplayName} Copy"
            : newDisplayName.Trim();

        DecorVariantSpec copy = CloneVariant(source, idOverride: uniqueId, displayNameOverride: resolvedName);
        var variants = new List<DecorVariantSpec>(Draft.Variants.Count + 1);
        variants.AddRange(Draft.Variants);
        int insertIndex = variantIndex + 1;
        variants.Insert(insertIndex, copy);

        CommitEdit(WithPack(Draft, variants: variants), $"Duplicate variant '{source.DisplayName}'");
        return insertIndex;
    }

    /// <summary>Rename a variant's identifier and display name.</summary>
    public void RenameVariant(int variantIndex, string newId, string newDisplayName, bool sanitizeId = true, string? coalesceKey = null)
    {
        ValidateVariantIndex(variantIndex);
        DecorVariantSpec current = Draft.Variants[variantIndex];

        string resolvedId = sanitizeId ? SanitizeId(newId, current.Id) : (newId ?? string.Empty).Trim();
        string resolvedName = newDisplayName ?? string.Empty;

        if (string.Equals(current.Id, resolvedId, StringComparison.Ordinal)
            && string.Equals(current.DisplayName, resolvedName, StringComparison.Ordinal))
        {
            return;
        }

        var variants = new List<DecorVariantSpec>(Draft.Variants);
        variants[variantIndex] = CloneVariant(current, idOverride: resolvedId, displayNameOverride: resolvedName);

        CommitEdit(WithPack(Draft, variants: variants), $"Rename variant '{current.DisplayName}'", coalesceKey);
    }

    /// <summary>
    /// Remove the variant at <paramref name="variantIndex"/>. Returns <c>false</c> if out of range or if it
    /// is the last remaining variant (every valid pack must define at least one variant).
    /// </summary>
    public bool RemoveVariant(int variantIndex)
    {
        if (variantIndex < 0 || variantIndex >= Draft.Variants.Count || Draft.Variants.Count <= 1)
            return false;

        DecorVariantSpec removed = Draft.Variants[variantIndex];
        var variants = new List<DecorVariantSpec>(Draft.Variants);
        variants.RemoveAt(variantIndex);

        CommitEdit(WithPack(Draft, variants: variants), $"Remove variant '{removed.DisplayName}'");
        return true;
    }

    /// <summary>Set the global <see cref="DecorColorGrade"/> for a variant.</summary>
    public void SetVariantColorGrade(int variantIndex, DecorColorGrade grade, string? coalesceKey = null)
    {
        ValidateVariantIndex(variantIndex);
        DecorVariantSpec current = Draft.Variants[variantIndex];
        if (current.GlobalGrade == grade)
            return;

        var variants = new List<DecorVariantSpec>(Draft.Variants);
        variants[variantIndex] = new DecorVariantSpec
        {
            Id = current.Id,
            DisplayName = current.DisplayName,
            GlobalGrade = grade,
            DirtBias = current.DirtBias,
            WearBias = current.WearBias,
            GreeneryBias = current.GreeneryBias,
            LightWarmth = current.LightWarmth,
            Brightness = current.Brightness,
            SunColor = current.SunColor,
            SunDirection = current.SunDirection,
            AmbientColor = current.AmbientColor,
            FogColor = current.FogColor,
            FogDensity = current.FogDensity,
            SkyId = current.SkyId,
            MaterialOverrides = current.MaterialOverrides,
            Paint = current.Paint,
        };

        CommitEdit(WithPack(Draft, variants: variants), $"Edit variant '{current.DisplayName}' colour grade", coalesceKey);
    }

    /// <summary>Update weathering biases, lighting, sky, and fog settings for a variant.</summary>
    public void UpdateVariantSettings(
        int variantIndex,
        float? dirtBias = null,
        float? wearBias = null,
        float? greeneryBias = null,
        float? lightWarmth = null,
        float? brightness = null,
        Vector3? sunColor = null,
        Vector3? sunDirection = null,
        Vector3? ambientColor = null,
        Vector3? fogColor = null,
        float? fogDensity = null,
        string? skyId = null,
        string? coalesceKey = null)
    {
        ValidateVariantIndex(variantIndex);
        DecorVariantSpec current = Draft.Variants[variantIndex];

        float nextDirt = dirtBias ?? current.DirtBias;
        float nextWear = wearBias ?? current.WearBias;
        float nextGreen = greeneryBias ?? current.GreeneryBias;
        float nextWarmth = lightWarmth ?? current.LightWarmth;
        float nextBright = brightness ?? current.Brightness;
        Vector3 nextSunColor = sunColor ?? current.SunColor;
        Vector3 nextSunDir = sunDirection ?? current.SunDirection;
        Vector3 nextAmbient = ambientColor ?? current.AmbientColor;
        Vector3 nextFogColor = fogColor ?? current.FogColor;
        float nextFogDensity = fogDensity ?? current.FogDensity;
        string nextSky = skyId is not null ? skyId.Trim() : current.SkyId;

        if (nextDirt == current.DirtBias
            && nextWear == current.WearBias
            && nextGreen == current.GreeneryBias
            && nextWarmth == current.LightWarmth
            && nextBright == current.Brightness
            && nextSunColor == current.SunColor
            && nextSunDir == current.SunDirection
            && nextAmbient == current.AmbientColor
            && nextFogColor == current.FogColor
            && nextFogDensity == current.FogDensity
            && string.Equals(nextSky, current.SkyId, StringComparison.Ordinal))
        {
            return;
        }

        var variants = new List<DecorVariantSpec>(Draft.Variants);
        variants[variantIndex] = new DecorVariantSpec
        {
            Id = current.Id,
            DisplayName = current.DisplayName,
            GlobalGrade = current.GlobalGrade,
            DirtBias = nextDirt,
            WearBias = nextWear,
            GreeneryBias = nextGreen,
            LightWarmth = nextWarmth,
            Brightness = nextBright,
            SunColor = nextSunColor,
            SunDirection = nextSunDir,
            AmbientColor = nextAmbient,
            FogColor = nextFogColor,
            FogDensity = nextFogDensity,
            SkyId = nextSky,
            MaterialOverrides = current.MaterialOverrides,
            Paint = current.Paint,
        };

        CommitEdit(WithPack(Draft, variants: variants), $"Edit variant '{current.DisplayName}' settings", coalesceKey);
    }

    // =============================================================================================
    //  Surface Role Materials & Weathering / Plant-Growth Layer Stacks (O3-A)
    // =============================================================================================

    /// <summary>
    /// Return the authored material specification for <paramref name="role"/>, or a neutral fallback template
    /// if the role has not yet been authored on this draft.
    /// </summary>
    public DecorRoleMaterialSpec GetRoleMaterial(SurfaceRole role)
    {
        if (Draft.Materials.TryGetValue(role, out DecorRoleMaterialSpec? existing))
            return existing;
        return CreateDefaultRoleMaterial(role);
    }

    /// <summary>Edit a surface role's base texture, UV scale, and/or base colour grade.</summary>
    public void SetRoleMaterial(
        SurfaceRole role,
        string? baseTexture = null,
        float? texScale = null,
        DecorColorGrade? baseGrade = null,
        string? coalesceKey = null)
    {
        DecorRoleMaterialSpec current = GetRoleMaterial(role);
        string nextTexture = baseTexture is not null ? baseTexture.Trim() : current.BaseTexture;
        float nextScale = texScale ?? current.TexScale;
        DecorColorGrade nextGrade = baseGrade ?? current.BaseGrade;

        if (Draft.Materials.ContainsKey(role)
            && string.Equals(nextTexture, current.BaseTexture, StringComparison.Ordinal)
            && nextScale == current.TexScale
            && nextGrade == current.BaseGrade)
        {
            return;
        }

        var materials = CloneMaterialMap(Draft.Materials);
        materials[role] = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = nextTexture,
            BaseGrade = nextGrade,
            TexScale = nextScale,
            OverlayLayers = CloneLayers(current.OverlayLayers),
        };

        CommitEdit(WithPack(Draft, materials: materials), $"Edit {role} material", coalesceKey);
    }

    /// <summary>
    /// Append a weathering or plant-growth overlay layer to <paramref name="role"/> (up to
    /// <see cref="DecorRoleMaterialSpec.MaxOverlayLayers"/> = 3). Returns <c>false</c> if already at capacity.
    /// </summary>
    public bool AddOverlayLayer(SurfaceRole role, DecorMaterialLayerSpec? layer = null)
    {
        DecorRoleMaterialSpec current = GetRoleMaterial(role);
        if (current.OverlayLayers.Count >= DecorRoleMaterialSpec.MaxOverlayLayers)
            return false;

        DecorMaterialLayerSpec added = layer is not null
            ? CloneLayer(layer)
            : CreateDefaultOverlayLayer(PickNextSuggestedChannel(current.OverlayLayers));

        var layers = CloneLayers(current.OverlayLayers);
        layers.Add(added);

        var materials = CloneMaterialMap(Draft.Materials);
        materials[role] = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = current.BaseTexture,
            BaseGrade = current.BaseGrade,
            TexScale = current.TexScale,
            OverlayLayers = layers,
        };

        CommitEdit(WithPack(Draft, materials: materials), $"Add {added.Channel} layer to {role}");
        return true;
    }

    /// <summary>Edit any field on an existing overlay layer for <paramref name="role"/>.</summary>
    public bool UpdateOverlayLayer(
        SurfaceRole role,
        int layerIndex,
        string? texture = null,
        WeatheringChannel? channel = null,
        VmapBlend? blendMode = null,
        float? strength = null,
        float? contrast = null,
        float? scale = null,
        float? heightMin = null,
        float? heightMax = null,
        DecorColorGrade? grade = null,
        string? coalesceKey = null)
    {
        if (!Draft.Materials.TryGetValue(role, out DecorRoleMaterialSpec? current))
            return false;
        if (layerIndex < 0 || layerIndex >= current.OverlayLayers.Count)
            return false;

        DecorMaterialLayerSpec old = current.OverlayLayers[layerIndex];
        string nextTexture = texture is not null ? texture.Trim() : old.Texture;
        WeatheringChannel nextChannel = channel ?? old.Channel;
        VmapBlend nextBlend = blendMode ?? old.BlendMode;
        float nextStrength = strength ?? old.Strength;
        float nextContrast = contrast ?? old.Contrast;
        float nextScale = scale ?? old.Scale;
        float nextHeightMin = heightMin ?? old.HeightMin;
        float nextHeightMax = heightMax ?? old.HeightMax;
        DecorColorGrade nextGrade = grade ?? old.Grade;

        if (string.Equals(nextTexture, old.Texture, StringComparison.Ordinal)
            && nextChannel == old.Channel
            && nextBlend == old.BlendMode
            && nextStrength == old.Strength
            && nextContrast == old.Contrast
            && nextScale == old.Scale
            && nextHeightMin == old.HeightMin
            && nextHeightMax == old.HeightMax
            && nextGrade == old.Grade)
        {
            return true;
        }

        var layers = CloneLayers(current.OverlayLayers);
        layers[layerIndex] = new DecorMaterialLayerSpec
        {
            Texture = nextTexture,
            Channel = nextChannel,
            BlendMode = nextBlend,
            Strength = nextStrength,
            Contrast = nextContrast,
            Scale = nextScale,
            HeightMin = nextHeightMin,
            HeightMax = nextHeightMax,
            Grade = nextGrade,
        };

        var materials = CloneMaterialMap(Draft.Materials);
        materials[role] = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = current.BaseTexture,
            BaseGrade = current.BaseGrade,
            TexScale = current.TexScale,
            OverlayLayers = layers,
        };

        CommitEdit(WithPack(Draft, materials: materials), $"Edit {role} overlay layer {layerIndex + 1}", coalesceKey);
        return true;
    }

    /// <summary>Remove an overlay layer from <paramref name="role"/>.</summary>
    public bool RemoveOverlayLayer(SurfaceRole role, int layerIndex)
    {
        if (!Draft.Materials.TryGetValue(role, out DecorRoleMaterialSpec? current))
            return false;
        if (layerIndex < 0 || layerIndex >= current.OverlayLayers.Count)
            return false;

        var layers = CloneLayers(current.OverlayLayers);
        layers.RemoveAt(layerIndex);

        var materials = CloneMaterialMap(Draft.Materials);
        materials[role] = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = current.BaseTexture,
            BaseGrade = current.BaseGrade,
            TexScale = current.TexScale,
            OverlayLayers = layers,
        };

        CommitEdit(WithPack(Draft, materials: materials), $"Remove {role} overlay layer {layerIndex + 1}");
        return true;
    }

    /// <summary>Reorder an overlay layer within <paramref name="role"/>'s layer stack.</summary>
    public bool MoveOverlayLayer(SurfaceRole role, int fromIndex, int toIndex)
    {
        if (!Draft.Materials.TryGetValue(role, out DecorRoleMaterialSpec? current))
            return false;
        if (fromIndex < 0 || fromIndex >= current.OverlayLayers.Count
            || toIndex < 0 || toIndex >= current.OverlayLayers.Count
            || fromIndex == toIndex)
        {
            return false;
        }

        var layers = CloneLayers(current.OverlayLayers);
        DecorMaterialLayerSpec moved = layers[fromIndex];
        layers.RemoveAt(fromIndex);
        layers.Insert(toIndex, moved);

        var materials = CloneMaterialMap(Draft.Materials);
        materials[role] = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = current.BaseTexture,
            BaseGrade = current.BaseGrade,
            TexScale = current.TexScale,
            OverlayLayers = layers,
        };

        CommitEdit(WithPack(Draft, materials: materials), $"Reorder {role} overlay layers");
        return true;
    }

    // =============================================================================================
    //  Kit Rule Operations
    // =============================================================================================

    /// <summary>Add a new valid <see cref="DecorKitRule"/> and return its index.</summary>
    public int AddKitRule(DecorKitRule? template = null)
    {
        DecorKitRule added;
        if (template is not null)
        {
            string uniqueId = MakeUniqueRuleId(SanitizeId(template.RuleId, "kit_rule"));
            string profile = DecorKitGeometry.IsKnownKitId(template.Kind, template.ProfileOrModuleId)
                ? template.ProfileOrModuleId
                : GetDefaultKitId(template.Kind);
            float fairRelief = ClampReliefToFairness(
                template.ReliefDepth, template.Kind, template.MinHeightAboveFloor, template.SoftPiece);

            added = CloneRule(template, ruleIdOverride: uniqueId, profileOverride: profile, reliefOverride: fairRelief);
        }
        else
        {
            string uniqueId = MakeUniqueRuleId($"{SanitizeId(Draft.Id, "style")}_rule");
            added = new DecorKitRule
            {
                RuleId = uniqueId,
                Kind = DecorKitRuleKind.Sweep,
                TargetClass = DecorTargetClass.WallFoot,
                ProfileOrModuleId = GetDefaultKitId(DecorKitRuleKind.Sweep),
                MaterialRole = SurfaceRole.Trim,
                SecondaryRole = SurfaceRole.WallLower,
                ReliefDepth = 6f,
                Width = 16f,
                Height = 16f,
                Spacing = 0f,
                MinSpan = 32f,
                MaxSpan = 0f,
                MinHeightAboveFloor = 0f,
                DensityWeight = 1f,
                ScaleDial = DecorDialKind.Detail,
                DialSensitivity = 1f,
                SoftPiece = false,
                EmitsLight = false,
                LightColor = Vector3.One,
                LightIntensity = 0f,
                LightRadius = 0f,
                PlainReason = "Custom wall skirting trim frames the transition between walls and floor.",
            };
        }

        var rules = new List<DecorKitRule>(Draft.KitRules.Count + 1);
        rules.AddRange(Draft.KitRules);
        rules.Add(added);

        CommitEdit(WithPack(Draft, kitRules: rules), $"Add kit rule '{added.RuleId}'");
        return rules.Count - 1;
    }

    /// <summary>Duplicate an existing kit rule with a unique identifier and return the new index.</summary>
    public int DuplicateKitRule(int ruleIndex)
    {
        ValidateRuleIndex(ruleIndex);
        DecorKitRule source = Draft.KitRules[ruleIndex];
        string uniqueId = MakeUniqueRuleId(SanitizeId($"{source.RuleId}_copy", "kit_rule"));
        DecorKitRule copy = CloneRule(source, ruleIdOverride: uniqueId);

        var rules = new List<DecorKitRule>(Draft.KitRules.Count + 1);
        rules.AddRange(Draft.KitRules);
        int insertIndex = ruleIndex + 1;
        rules.Insert(insertIndex, copy);

        CommitEdit(WithPack(Draft, kitRules: rules), $"Duplicate kit rule '{source.RuleId}'");
        return insertIndex;
    }

    /// <summary>Remove the kit rule at <paramref name="ruleIndex"/>.</summary>
    public bool RemoveKitRule(int ruleIndex)
    {
        if (ruleIndex < 0 || ruleIndex >= Draft.KitRules.Count)
            return false;

        DecorKitRule removed = Draft.KitRules[ruleIndex];
        var rules = new List<DecorKitRule>(Draft.KitRules);
        rules.RemoveAt(ruleIndex);

        CommitEdit(WithPack(Draft, kitRules: rules), $"Remove kit rule '{removed.RuleId}'");
        return true;
    }

    /// <summary>True when the kit rule is enabled (<c>DensityWeight &gt; 0</c>).</summary>
    public bool IsKitRuleEnabled(int ruleIndex)
    {
        ValidateRuleIndex(ruleIndex);
        return Draft.KitRules[ruleIndex].DensityWeight > 0f;
    }

    /// <summary>
    /// Enable or disable a kit rule losslessly by toggling its <c>DensityWeight</c> between <c>0</c> and its
    /// remembered positive density weight (default <c>1.0</c>).
    /// </summary>
    public bool SetKitRuleEnabled(int ruleIndex, bool enabled)
    {
        if (ruleIndex < 0 || ruleIndex >= Draft.KitRules.Count)
            return false;

        DecorKitRule rule = Draft.KitRules[ruleIndex];
        bool currentlyEnabled = rule.DensityWeight > 0f;
        if (currentlyEnabled == enabled)
            return true;

        float nextWeight;
        if (!enabled)
        {
            _savedRuleWeights[rule.RuleId] = rule.DensityWeight;
            nextWeight = 0f;
        }
        else
        {
            nextWeight = _savedRuleWeights.TryGetValue(rule.RuleId, out float saved) && saved > 0f
                ? saved
                : 1f;
        }

        UpdateKitRule(ruleIndex, densityWeight: nextWeight, clampReliefToFairness: false);
        return true;
    }

    /// <summary>Toggle a kit rule's enabled state (<see cref="SetKitRuleEnabled"/>).</summary>
    public bool ToggleKitRule(int ruleIndex)
    {
        if (ruleIndex < 0 || ruleIndex >= Draft.KitRules.Count)
            return false;
        return SetKitRuleEnabled(ruleIndex, !IsKitRuleEnabled(ruleIndex));
    }

    /// <summary>
    /// Update any fields on an existing <see cref="DecorKitRule"/>.
    /// When <paramref name="clampReliefToFairness"/> is <c>true</c> (default), <c>ReliefDepth</c> is clamped
    /// to fairness bounds (&lt;= 8u below 96u, &lt;= 24u at/above 96u for non-soft sweeps/modules, &lt;= 64u hard cap).
    /// Pass <c>clampReliefToFairness: false</c> to write raw values (e.g. so live validation surfaces warnings/errors).
    /// </summary>
    public void UpdateKitRule(
        int ruleIndex,
        string? ruleId = null,
        DecorKitRuleKind? kind = null,
        DecorTargetClass? targetClass = null,
        string? profileOrModuleId = null,
        SurfaceRole? materialRole = null,
        SurfaceRole? secondaryRole = null,
        float? reliefDepth = null,
        float? width = null,
        float? height = null,
        float? spacing = null,
        float? minSpan = null,
        float? maxSpan = null,
        float? minHeightAboveFloor = null,
        float? densityWeight = null,
        DecorDialKind? scaleDial = null,
        float? dialSensitivity = null,
        bool? softPiece = null,
        bool? emitsLight = null,
        Vector3? lightColor = null,
        float? lightIntensity = null,
        float? lightRadius = null,
        string? plainReason = null,
        bool clampReliefToFairness = true,
        string? coalesceKey = null)
    {
        ValidateRuleIndex(ruleIndex);
        DecorKitRule old = Draft.KitRules[ruleIndex];

        string nextRuleId = ruleId is not null ? ruleId.Trim() : old.RuleId;
        DecorKitRuleKind nextKind = kind ?? old.Kind;
        DecorTargetClass nextTarget = targetClass ?? old.TargetClass;

        string nextProfile;
        if (profileOrModuleId is not null)
        {
            nextProfile = profileOrModuleId.Trim();
        }
        else if (kind.HasValue && !DecorKitGeometry.IsKnownKitId(nextKind, old.ProfileOrModuleId))
        {
            // Automatically switch to a valid kit piece when the user changes rule Kind.
            nextProfile = GetDefaultKitId(nextKind);
        }
        else
        {
            nextProfile = old.ProfileOrModuleId;
        }

        SurfaceRole nextMatRole = materialRole ?? old.MaterialRole;
        SurfaceRole nextSecRole = secondaryRole ?? old.SecondaryRole;
        float nextMinHeight = minHeightAboveFloor ?? old.MinHeightAboveFloor;
        bool nextSoft = softPiece ?? old.SoftPiece;

        float rawRelief = reliefDepth ?? old.ReliefDepth;
        float nextRelief = clampReliefToFairness
            ? ClampReliefToFairness(rawRelief, nextKind, nextMinHeight, nextSoft)
            : rawRelief;

        float nextWidth = width ?? old.Width;
        float nextHeight = height ?? old.Height;
        float nextSpacing = spacing ?? old.Spacing;
        float nextMinSpan = minSpan ?? old.MinSpan;
        float nextMaxSpan = maxSpan ?? old.MaxSpan;
        float nextDensity = densityWeight ?? old.DensityWeight;
        DecorDialKind nextDial = scaleDial ?? old.ScaleDial;
        float nextDialSens = dialSensitivity ?? old.DialSensitivity;
        bool nextEmitsLight = emitsLight ?? old.EmitsLight;
        Vector3 nextLightColor = lightColor ?? old.LightColor;
        float nextLightIntensity = lightIntensity ?? old.LightIntensity;
        float nextLightRadius = lightRadius ?? old.LightRadius;

        // When enabling light emission on a previously unlit rule, supply sensible positive defaults
        // unless explicit light fields were passed in this call.
        if (nextEmitsLight && !old.EmitsLight)
        {
            if (!lightColor.HasValue && nextLightColor.LengthSquared() < 1e-6f)
                nextLightColor = new Vector3(1.0f, 0.88f, 0.70f);
            if (!lightIntensity.HasValue && nextLightIntensity <= 0f)
                nextLightIntensity = 1.25f;
            if (!lightRadius.HasValue && nextLightRadius <= 0f)
                nextLightRadius = 256f;
        }

        string nextReason = plainReason ?? old.PlainReason;

        if (nextDensity > 0f)
            _savedRuleWeights[nextRuleId] = nextDensity;

        var updated = new DecorKitRule
        {
            RuleId = nextRuleId,
            Kind = nextKind,
            TargetClass = nextTarget,
            ProfileOrModuleId = nextProfile,
            MaterialRole = nextMatRole,
            SecondaryRole = nextSecRole,
            ReliefDepth = nextRelief,
            Width = nextWidth,
            Height = nextHeight,
            Spacing = nextSpacing,
            MinSpan = nextMinSpan,
            MaxSpan = nextMaxSpan,
            MinHeightAboveFloor = nextMinHeight,
            DensityWeight = nextDensity,
            ScaleDial = nextDial,
            DialSensitivity = nextDialSens,
            SoftPiece = nextSoft,
            EmitsLight = nextEmitsLight,
            LightColor = nextLightColor,
            LightIntensity = nextLightIntensity,
            LightRadius = nextLightRadius,
            PlainReason = nextReason,
        };

        var rules = new List<DecorKitRule>(Draft.KitRules);
        rules[ruleIndex] = updated;

        CommitEdit(WithPack(Draft, kitRules: rules), $"Edit kit rule '{updated.RuleId}'", coalesceKey);
    }

    /// <summary>Clamp every kit rule's <c>ReliefDepth</c> to fairness bounds in one undoable operation.</summary>
    public bool ClampAllKitRulesToFairness()
    {
        bool anyChanged = false;
        var rules = new List<DecorKitRule>(Draft.KitRules.Count);

        for (int i = 0; i < Draft.KitRules.Count; i++)
        {
            DecorKitRule r = Draft.KitRules[i];
            float clamped = ClampReliefToFairness(r.ReliefDepth, r.Kind, r.MinHeightAboveFloor, r.SoftPiece);
            if (clamped != r.ReliefDepth)
            {
                anyChanged = true;
                rules.Add(CloneRule(r, reliefOverride: clamped));
            }
            else
            {
                rules.Add(r);
            }
        }

        if (!anyChanged)
            return false;

        CommitEdit(WithPack(Draft, kitRules: rules), "Clamp kit relief depths to fairness bounds");
        return true;
    }

    // =============================================================================================
    //  Serialization & Atomic Save
    // =============================================================================================

    /// <summary>Serialize the current draft to canonical <c>.vtheme</c> text.</summary>
    public string SerializeDraft() => DecorThemeParser.Serialize(Draft);

    /// <summary>
    /// Validate the current draft and atomically write it to <c>&lt;userThemesDir&gt;/&lt;id&gt;.vtheme</c>.
    /// Throws <see cref="InvalidOperationException"/> if validation fails without touching disk.
    /// </summary>
    public string SaveToDirectory(string userThemesDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userThemesDir);

        Validation = DecorThemeValidator.Validate(Draft, _availableTextures);
        if (!Validation.IsValid)
        {
            DecorThemeDiagnostic first = Validation.Errors[0];
            throw new InvalidOperationException(
                $"Cannot save style '{Draft.Id}': {Validation.Errors.Count} validation error(s). " +
                $"First error [{first.Code}] at {first.Path}: {first.Message}");
        }

        string dirFull = Path.GetFullPath(userThemesDir);
        string fileName = Draft.Id + DecorThemeCatalog.FileExtension;
        string targetPath = Path.GetFullPath(Path.Combine(dirFull, fileName));

        string dirPrefix = dirFull.EndsWith(Path.DirectorySeparatorChar)
            ? dirFull
            : dirFull + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(dirPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to write style outside target directory '{dirFull}'.");

        Directory.CreateDirectory(dirFull);

        string text = SerializeDraft();
        string tempPath = Path.Combine(dirFull, $".{Draft.Id}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(text);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }

        _savedContentHash = Draft.ComputeContentHash();
        IsDirty = false;
        return targetPath;
    }

    /// <summary>Non-throwing save wrapper for UI panels.</summary>
    public bool TrySaveToDirectory(string userThemesDir, out string savedPath, out string errorMessage)
    {
        try
        {
            savedPath = SaveToDirectory(userThemesDir);
            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            savedPath = string.Empty;
            errorMessage = ex.Message;
            return false;
        }
    }

    // =============================================================================================
    //  Static Helpers (Sanitization, Fairness, Kit Registry, Deep Cloning)
    // =============================================================================================

    /// <summary>
    /// Sanitize an arbitrary string into a valid lowercase <c>[a-z0-9_]+</c> style/variant/rule identifier
    /// within <see cref="DecorThemeValidator.MaxIdLength"/> characters.
    /// </summary>
    public static string SanitizeId(string? raw, string fallback = "custom_style")
    {
        string cleaned = SanitizeCore(raw);
        if (cleaned.Length > 0)
            return cleaned;

        string cleanedFallback = SanitizeCore(fallback);
        return cleanedFallback.Length > 0 ? cleanedFallback : "custom_style";
    }

    /// <summary>Return all registered kit geometry IDs valid for <paramref name="kind"/>.</summary>
    public static IReadOnlyList<string> GetKnownKitIds(DecorKitRuleKind kind) => kind switch
    {
        DecorKitRuleKind.Sweep => DecorKitGeometry.SweepProfileIds,
        DecorKitRuleKind.Module => DecorKitGeometry.ModuleIds,
        DecorKitRuleKind.Prop or DecorKitRuleKind.LightFixture or DecorKitRuleKind.FoliageCluster => DecorKitGeometry.PropIds,
        _ => DecorKitGeometry.SweepProfileIds,
    };

    /// <summary>Default valid kit piece identifier for <paramref name="kind"/>.</summary>
    public static string GetDefaultKitId(DecorKitRuleKind kind) => kind switch
    {
        DecorKitRuleKind.Sweep => "skirting_bevel",
        DecorKitRuleKind.Module => "flat_lintel",
        DecorKitRuleKind.LightFixture => "torch_sconce",
        DecorKitRuleKind.FoliageCluster => "moss_clump",
        DecorKitRuleKind.Prop => "crate_box",
        _ => "trim_strip",
    };

    /// <summary>Maximum fairness-compliant relief protrusion for a kit rule.</summary>
    public static float MaxFairReliefDepth(DecorKitRuleKind kind, float minHeightAboveFloor, bool softPiece)
    {
        if (!softPiece && kind is DecorKitRuleKind.Sweep or DecorKitRuleKind.Module)
        {
            return minHeightAboveFloor < DecorThemeValidator.TouchHeightThreshold
                ? DecorThemeValidator.TouchReliefLimit
                : DecorThemeValidator.HighReliefLimit;
        }

        return DecorThemeValidator.MaxSanityReliefDepth;
    }

    /// <summary>Clamp <paramref name="reliefDepth"/> safely into <c>[0, MaxFairReliefDepth]</c>.</summary>
    public static float ClampReliefToFairness(
        float reliefDepth,
        DecorKitRuleKind kind,
        float minHeightAboveFloor,
        bool softPiece)
    {
        if (!float.IsFinite(reliefDepth))
            return 0f;

        float max = MaxFairReliefDepth(kind, minHeightAboveFloor, softPiece);
        return Math.Clamp(reliefDepth, 0f, max);
    }

    /// <summary>Verified shipped texture suitable as a starter overlay for <paramref name="channel"/>.</summary>
    public static string DefaultOverlayTextureForChannel(WeatheringChannel channel) => channel switch
    {
        WeatheringChannel.Dirt => "textures/terrain01x/ground/mud01",
        WeatheringChannel.Grime => "textures/terrain01x/ground/goopit",
        WeatheringChannel.Wear => "textures/stein1x/base/base_cracks",
        WeatheringChannel.Damp => "textures/terrain01x/ground/mud01",
        WeatheringChannel.Moss => "textures/stein1x/terrain/terrain_mossystone01",
        WeatheringChannel.Vines => "textures/stein1x/terrain/terrain_mossystone03",
        WeatheringChannel.Soot => "textures/decals/scorch01",
        WeatheringChannel.Rust => "textures/exx/base/base_metal05rust",
        WeatheringChannel.Frost => "textures/terrain01x/ground/ice01",
        WeatheringChannel.Emissive => "textures/ex2x/light/light_beam_blue",
        _ => "textures/terrain01x/ground/mud01",
    };

    /// <summary>Create a complete deep copy of <paramref name="source"/> with zero shared mutable collections.</summary>
    public static DecorThemePack DeepClone(DecorThemePack source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var tags = new List<string>(source.Tags.Count);
        for (int i = 0; i < source.Tags.Count; i++)
            tags.Add(source.Tags[i]);

        var variants = new List<DecorVariantSpec>(source.Variants.Count);
        for (int i = 0; i < source.Variants.Count; i++)
            variants.Add(CloneVariant(source.Variants[i]));

        var rules = new List<DecorKitRule>(source.KitRules.Count);
        for (int i = 0; i < source.KitRules.Count; i++)
            rules.Add(CloneRule(source.KitRules[i]));

        return new DecorThemePack
        {
            Id = source.Id,
            DisplayName = source.DisplayName,
            Version = source.Version,
            Category = source.Category,
            Description = source.Description,
            AssetSource = source.AssetSource,
            Tags = tags,
            Materials = CloneMaterialMap(source.Materials),
            Variants = variants,
            KitRules = rules,
            Districts = source.Districts.ToArray(),
            Ground = source.Ground,
            Water = source.Water,
            Craft = source.Craft,
            GameplayKeep = source.GameplayKeep,
        };
    }

    // =============================================================================================
    //  Internal Implementation
    // =============================================================================================

    private void CommitEdit(DecorThemePack nextDraft, string description, string? coalesceKey = null)
    {
        bool canCoalesce = _coalesceOpen
            && !string.IsNullOrEmpty(coalesceKey)
            && _undoStack.Count > 0
            && string.Equals(_undoStack[^1].CoalesceKey, coalesceKey, StringComparison.Ordinal);

        if (!canCoalesce)
        {
            _undoStack.Add(new HistoryEntry(Draft, description, coalesceKey));
            if (_undoStack.Count > MaxHistoryDepth)
                _undoStack.RemoveAt(0);
        }

        _coalesceOpen = !string.IsNullOrEmpty(coalesceKey);
        _redoStack.Clear();

        ApplySnapshot(nextDraft);
    }

    private void ApplySnapshot(DecorThemePack snapshot)
    {
        Draft = snapshot;
        Revision++;
        Validation = DecorThemeValidator.Validate(Draft, _availableTextures);
        IsDirty = _savedContentHash is null
            || !string.Equals(Draft.ComputeContentHash(), _savedContentHash, StringComparison.Ordinal);
        DraftChanged?.Invoke(Draft);
    }

    private void ValidateVariantIndex(int variantIndex)
    {
        if (variantIndex < 0 || variantIndex >= Draft.Variants.Count)
            throw new ArgumentOutOfRangeException(nameof(variantIndex), $"Variant index {variantIndex} is out of range [0, {Draft.Variants.Count}).");
    }

    private void ValidateRuleIndex(int ruleIndex)
    {
        if (ruleIndex < 0 || ruleIndex >= Draft.KitRules.Count)
            throw new ArgumentOutOfRangeException(nameof(ruleIndex), $"Kit rule index {ruleIndex} is out of range [0, {Draft.KitRules.Count}).");
    }

    private string MakeUniqueVariantId(string baseId)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Draft.Variants.Count; i++)
            existing.Add(Draft.Variants[i].Id);

        return MakeUniqueId(baseId, existing);
    }

    private string MakeUniqueRuleId(string baseId)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Draft.KitRules.Count; i++)
            existing.Add(Draft.KitRules[i].RuleId);

        return MakeUniqueId(baseId, existing);
    }

    private static string MakeUniqueId(string baseId, HashSet<string> existing)
    {
        if (!existing.Contains(baseId))
            return baseId;

        for (int suffix = 2; suffix < 10_000; suffix++)
        {
            string tail = $"_{suffix}";
            int maxBaseLen = Math.Max(1, DecorThemeValidator.MaxIdLength - tail.Length);
            string trimmedBase = baseId.Length > maxBaseLen ? baseId[..maxBaseLen].TrimEnd('_') : baseId;
            if (trimmedBase.Length == 0)
                trimmedBase = "item";
            string candidate = trimmedBase + tail;
            if (!existing.Contains(candidate))
                return candidate;
        }

        return SanitizeId($"{baseId}_{Guid.NewGuid():N}");
    }

    private static string SanitizeCore(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(raw.Length, DecorThemeValidator.MaxIdLength));
        bool lastWasUnderscore = false;

        for (int i = 0; i < raw.Length && sb.Length < DecorThemeValidator.MaxIdLength; i++)
        {
            char c = char.ToLowerInvariant(raw[i]);
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
                lastWasUnderscore = false;
            }
            else if (sb.Length > 0 && !lastWasUnderscore)
            {
                sb.Append('_');
                lastWasUnderscore = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '_')
            sb.Length--;

        return sb.ToString();
    }

    private static string ToTitleFromId(string id)
    {
        string[] parts = id.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return "Variant";

        var sb = new StringBuilder(id.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
                sb.Append(' ');
            string p = parts[i];
            sb.Append(char.ToUpperInvariant(p[0]));
            if (p.Length > 1)
                sb.Append(p.AsSpan(1));
        }
        return sb.ToString();
    }

    private static WeatheringChannel PickNextSuggestedChannel(IReadOnlyList<DecorMaterialLayerSpec> existing)
    {
        WeatheringChannel[] preference =
        {
            WeatheringChannel.Dirt,
            WeatheringChannel.Moss,
            WeatheringChannel.Wear,
            WeatheringChannel.Grime,
            WeatheringChannel.Vines,
            WeatheringChannel.Damp,
        };

        for (int i = 0; i < preference.Length; i++)
        {
            bool used = false;
            for (int j = 0; j < existing.Count; j++)
            {
                if (existing[j].Channel == preference[i])
                {
                    used = true;
                    break;
                }
            }
            if (!used)
                return preference[i];
        }

        return WeatheringChannel.Dirt;
    }

    private static DecorMaterialLayerSpec CreateDefaultOverlayLayer(WeatheringChannel channel) => new()
    {
        Texture = DefaultOverlayTextureForChannel(channel),
        Channel = channel,
        BlendMode = VmapBlend.Vertex,
        Strength = 0.35f,
        Contrast = 1.25f,
        Scale = 1.4f,
        HeightMin = 0f,
        HeightMax = channel is WeatheringChannel.Dirt or WeatheringChannel.Damp ? 64f : 0f,
        Grade = DecorColorGrade.Identity,
    };

    private static DecorVariantSpec CreateDefaultVariant(string id = "default", string displayName = "Default") => new()
    {
        Id = id,
        DisplayName = displayName,
        GlobalGrade = DecorColorGrade.Identity,
        DirtBias = 1f,
        WearBias = 1f,
        GreeneryBias = 1f,
        LightWarmth = 0f,
        Brightness = 1f,
        SunColor = new Vector3(0.98f, 0.96f, 0.92f),
        SunDirection = new Vector3(0.5f, -0.3f, 0.81f),
        AmbientColor = new Vector3(0.20f, 0.20f, 0.22f),
        FogColor = Vector3.Zero,
        FogDensity = 0f,
        SkyId = "textures/skies/calm_sea",
        MaterialOverrides = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>(),
    };

    private static DecorRoleMaterialSpec CreateDefaultRoleMaterial(SurfaceRole role)
    {
        string texture = role switch
        {
            SurfaceRole.Floor => "textures/proceduralx/pattern/tiles01",
            SurfaceRole.FloorTrim => "textures/trak4x/base/base_concrete1a",
            SurfaceRole.WallLower => "textures/trak4x/base/base_concrete2a",
            SurfaceRole.WallMain => "textures/trak4x/base/base_concrete1b",
            SurfaceRole.WallUpper => "textures/trak4x/base/base_concrete1a",
            SurfaceRole.Ceiling => "textures/trak4x/base/base_concrete3",
            SurfaceRole.Pillar => "textures/stein1x/base/base_cement01",
            SurfaceRole.Arch => "textures/stein1x/trim/trim_cement01",
            SurfaceRole.StairTread => "textures/proceduralx/pattern/tiles02",
            SurfaceRole.StairRiser => "textures/trak4x/base/base_concrete2a",
            SurfaceRole.Ramp => "textures/proceduralx/pattern/tiles03",
            SurfaceRole.DoorFrame => "textures/stein1x/trim/trim_cement01",
            SurfaceRole.WindowFrame => "textures/stein1x/trim/trim_cement01",
            SurfaceRole.WindowGlass => "textures/glassx/base/hexglass",
            SurfaceRole.Trim => "textures/trak4x/base/base_concrete4a",
            SurfaceRole.MetalAccent => "textures/exx/base/base_metal02",
            SurfaceRole.Detail => "textures/proceduralx/pattern/tiles04",
            _ => "textures/trak4x/base/base_concrete1b",
        };

        return new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = texture,
            BaseGrade = DecorColorGrade.Identity,
            TexScale = 1f,
            OverlayLayers = Array.Empty<DecorMaterialLayerSpec>(),
        };
    }

    private static DecorThemePack WithPack(
        DecorThemePack p,
        string? id = null,
        string? displayName = null,
        int? version = null,
        DecorThemeCategory? category = null,
        string? description = null,
        DecorAssetSource? assetSource = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyDictionary<SurfaceRole, DecorRoleMaterialSpec>? materials = null,
        IReadOnlyList<DecorVariantSpec>? variants = null,
        IReadOnlyList<DecorKitRule>? kitRules = null,
        DecorGameplayKeepDefaults? gameplayKeep = null) => new()
    {
        Id = id ?? p.Id,
        DisplayName = displayName ?? p.DisplayName,
        Version = version ?? p.Version,
        Category = category ?? p.Category,
        Description = description ?? p.Description,
        AssetSource = assetSource ?? p.AssetSource,
        Tags = tags ?? p.Tags,
        Materials = materials ?? p.Materials,
        Variants = variants ?? p.Variants,
        KitRules = kitRules ?? p.KitRules,
        Districts = p.Districts,
        Ground = p.Ground,
        Water = p.Water,
        Craft = p.Craft,
        GameplayKeep = gameplayKeep ?? p.GameplayKeep,
    };

    private static Dictionary<SurfaceRole, DecorRoleMaterialSpec> CloneMaterialMap(
        IReadOnlyDictionary<SurfaceRole, DecorRoleMaterialSpec> source)
    {
        var map = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>(source.Count);
        foreach ((SurfaceRole role, DecorRoleMaterialSpec spec) in source)
        {
            map[role] = new DecorRoleMaterialSpec
            {
                Role = spec.Role,
                BaseTexture = spec.BaseTexture,
                BaseGrade = spec.BaseGrade,
                TexScale = spec.TexScale,
                OverlayLayers = CloneLayers(spec.OverlayLayers),
            };
        }
        return map;
    }

    private static List<DecorMaterialLayerSpec> CloneLayers(IReadOnlyList<DecorMaterialLayerSpec> layers)
    {
        var copy = new List<DecorMaterialLayerSpec>(layers.Count);
        for (int i = 0; i < layers.Count; i++)
            copy.Add(CloneLayer(layers[i]));
        return copy;
    }

    private static DecorMaterialLayerSpec CloneLayer(DecorMaterialLayerSpec l) => new()
    {
        Texture = l.Texture,
        Channel = l.Channel,
        BlendMode = l.BlendMode,
        Strength = l.Strength,
        Contrast = l.Contrast,
        Scale = l.Scale,
        HeightMin = l.HeightMin,
        HeightMax = l.HeightMax,
        Grade = l.Grade,
    };

    private static DecorVariantSpec CloneVariant(
        DecorVariantSpec v,
        string? idOverride = null,
        string? displayNameOverride = null) => new()
    {
        Id = idOverride ?? v.Id,
        DisplayName = displayNameOverride ?? v.DisplayName,
        GlobalGrade = v.GlobalGrade,
        DirtBias = v.DirtBias,
        WearBias = v.WearBias,
        GreeneryBias = v.GreeneryBias,
        LightWarmth = v.LightWarmth,
        Brightness = v.Brightness,
        SunColor = v.SunColor,
        SunDirection = v.SunDirection,
        AmbientColor = v.AmbientColor,
        FogColor = v.FogColor,
        FogDensity = v.FogDensity,
        SkyId = v.SkyId,
        MaterialOverrides = CloneMaterialMap(v.MaterialOverrides),
        Paint = v.Paint,
    };

    private static DecorKitRule CloneRule(
        DecorKitRule r,
        string? ruleIdOverride = null,
        string? profileOverride = null,
        float? reliefOverride = null) => new()
    {
        RuleId = ruleIdOverride ?? r.RuleId,
        Kind = r.Kind,
        TargetClass = r.TargetClass,
        ProfileOrModuleId = profileOverride ?? r.ProfileOrModuleId,
        MaterialRole = r.MaterialRole,
        SecondaryRole = r.SecondaryRole,
        ReliefDepth = reliefOverride ?? r.ReliefDepth,
        Width = r.Width,
        Height = r.Height,
        Spacing = r.Spacing,
        MinSpan = r.MinSpan,
        MaxSpan = r.MaxSpan,
        MinHeightAboveFloor = r.MinHeightAboveFloor,
        DensityWeight = r.DensityWeight,
        ScaleDial = r.ScaleDial,
        DialSensitivity = r.DialSensitivity,
        SoftPiece = r.SoftPiece,
        EmitsLight = r.EmitsLight,
        LightColor = r.LightColor,
        LightIntensity = r.LightIntensity,
        LightRadius = r.LightRadius,
        PlainReason = r.PlainReason,
    };

    private static List<string> CleanTags(IReadOnlyList<string> raw)
    {
        var list = new List<string>(raw.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < raw.Count; i++)
        {
            string trimmed = (raw[i] ?? string.Empty).Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list;
    }

    private static bool TagsEqual(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        return true;
    }
}
