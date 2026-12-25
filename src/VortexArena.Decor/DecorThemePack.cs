using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Broad visual category of a decoration theme pack (used for filtering in D15).</summary>
public enum DecorThemeCategory
{
    SciFi = 0,
    Industrial = 1,
    Medieval = 2,
    Gothic = 3,
    Infernal = 4,
    Steampunk = 5,
    Organic = 6,
    Ancient = 7,
    Cyber = 8,
    Minimal = 9,
}

/// <summary>Provenance of textures and assets referenced by a theme pack (plan §15 decision O3-A).</summary>
public enum DecorAssetSource
{
    /// <summary>Uses only shipped game textures, colour-graded and layered with procedural weathering/overgrowth.</summary>
    ShippedOnly = 0,

    /// <summary>Combines colour-graded/blended shipped textures with documented CC0 material packs.</summary>
    ShippedAndCc0 = 1,

    /// <summary>Community or map-bundled custom texture set.</summary>
    Custom = 2,
}

/// <summary>Semantic architectural role of a surface, matched by D9 map reading and D13 theme solving.</summary>
public enum SurfaceRole
{
    Floor = 0,
    FloorTrim = 1,
    WallLower = 2,
    WallMain = 3,
    WallUpper = 4,
    Ceiling = 5,
    Pillar = 6,
    Arch = 7,
    StairTread = 8,
    StairRiser = 9,
    Ramp = 10,
    DoorFrame = 11,
    WindowFrame = 12,
    WindowGlass = 13,
    Trim = 14,
    MetalAccent = 15,
    Detail = 16,
}

/// <summary>Procedural field channel that steers an overlay weathering or plant-growth blend layer.</summary>
public enum WeatheringChannel
{
    None = 0,
    Dirt = 1,
    Grime = 2,
    Wear = 3,
    Damp = 4,
    Moss = 5,
    Vines = 6,
    Soot = 7,
    Rust = 8,
    Frost = 9,
    Emissive = 10,
}

/// <summary>Kind of kit geometry emitted by a <see cref="DecorKitRule"/>.</summary>
public enum DecorKitRuleKind
{
    Sweep = 0,
    Module = 1,
    Prop = 2,
    LightFixture = 3,
    FoliageCluster = 4,
}

/// <summary>Interpreted architectural feature class a <see cref="DecorKitRule"/> attaches to.</summary>
public enum DecorTargetClass
{
    WallFoot = 0,
    WallHead = 1,
    WallBay = 2,
    CornerEdge = 3,
    CeilingRib = 4,
    Pillar = 5,
    Doorway = 6,
    Window = 7,
    StairEdge = 8,
    FloorMargin = 9,
    Alcove = 10,
    CeilingCenter = 11,
    Panel = 12,
    /// <summary>The whole open face of a wall: piers, rail, wainscot and field panels laid out together.</summary>
    WallField = 13,
}

/// <summary>Which user dial in Step 2 (D15) scales a <see cref="DecorKitRule"/>.</summary>
public enum DecorDialKind
{
    None = 0,
    Detail = 1,
    Clutter = 2,
    Greenery = 3,
}

/// <summary>
/// One weathering, grime, wear, or plant-growth blend layer stacked over a role's base material.
/// Maps directly onto F1/F2 layered face rendering (<see cref="VmapFaceLayer"/>) and D1 colour grading.
/// </summary>
public sealed class DecorMaterialLayerSpec
{
    /// <summary>Texture/shader path (e.g. <c>textures/terrain01x/moss01</c>).</summary>
    public string Texture { get; init; } = string.Empty;

    /// <summary>Procedural field channel driving the blend mask.</summary>
    public WeatheringChannel Channel { get; init; } = WeatheringChannel.Dirt;

    /// <summary>How this layer combines with layers beneath it (defaults to weight-map steered <see cref="VmapBlend.Vertex"/>).</summary>
    public VmapBlend BlendMode { get; init; } = VmapBlend.Vertex;

    /// <summary>Peak blend weight in <c>[0, 1]</c>.</summary>
    public float Strength { get; init; } = 0.5f;

    /// <summary>Height/mask contrast shaping how crisp the blend edge is (<c>&gt; 0</c>).</summary>
    public float Contrast { get; init; } = 1f;

    /// <summary>UV scale multiplier relative to the base material projection (<c>&gt; 0</c>).</summary>
    public float Scale { get; init; } = 1f;

    /// <summary>Lower bound above local floor (Quake units). When <see cref="HeightMax"/> &lt;= <see cref="HeightMin"/>, applies at all heights.</summary>
    public float HeightMin { get; init; }

    /// <summary>Upper bound above local floor (Quake units). When &lt;= <see cref="HeightMin"/>, applies at all heights.</summary>
    public float HeightMax { get; init; }

    /// <summary>Per-layer colour grading (tint, hue shift, saturation, contrast, brightness).</summary>
    public DecorColorGrade Grade { get; init; } = DecorColorGrade.Identity;
}

/// <summary>
/// Material stack for a single <see cref="SurfaceRole"/>: one colour-graded base texture plus up to
/// <see cref="MaxOverlayLayers"/> procedural weathering/overgrowth blend layers.
/// </summary>
public sealed class DecorRoleMaterialSpec
{
    /// <summary>Maximum overlay layers supported per role (matches the 3-4 RGBA channels of a blend map).</summary>
    public const int MaxOverlayLayers = 3;

    public SurfaceRole Role { get; init; }

    /// <summary>Base texture/shader path (shipped game texture or CC0/custom asset).</summary>
    public string BaseTexture { get; init; } = string.Empty;

    /// <summary>Base colour grading applied before variant global grading.</summary>
    public DecorColorGrade BaseGrade { get; init; } = DecorColorGrade.Identity;

    /// <summary>Texture projection scale multiplier (<c>1.0</c> = standard 64-unit repeat).</summary>
    public float TexScale { get; init; } = 1f;

    /// <summary>Up to 3 weathering/overgrowth overlay layers stacked above the base.</summary>
    public IReadOnlyList<DecorMaterialLayerSpec> OverlayLayers { get; init; } = Array.Empty<DecorMaterialLayerSpec>();
}

/// <summary>
/// A mood/condition variant within a theme (e.g. Cathedral's Sanctified, Ruined, and Crypt).
/// Overrides colour grading, dirt/wear/greenery biases, sky/sun/fog lighting, and optional per-role materials.
/// </summary>
public sealed class DecorVariantSpec
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Global colour grade composed onto every role material in this variant.</summary>
    public DecorColorGrade GlobalGrade { get; init; } = DecorColorGrade.Identity;

    /// <summary>Multiplier biasing dirt, grime, damp, and soot overlay layers (<c>1.0</c> = neutral).</summary>
    public float DirtBias { get; init; } = 1f;

    /// <summary>Multiplier biasing wear and rust overlay layers (<c>1.0</c> = neutral).</summary>
    public float WearBias { get; init; } = 1f;

    /// <summary>Multiplier biasing moss, vines, and foliage clusters (<c>1.0</c> = neutral).</summary>
    public float GreeneryBias { get; init; } = 1f;

    /// <summary>Lighting colour warmth shift (<c>-1</c> cool .. <c>0</c> neutral .. <c>+1</c> warm).</summary>
    public float LightWarmth { get; init; }

    /// <summary>Overall lighting intensity multiplier (<c>1.0</c> = default).</summary>
    public float Brightness { get; init; } = 1f;

    /// <summary>Directional sun RGB colour (zero vector disables sun).</summary>
    public Vector3 SunColor { get; init; } = Vector3.Zero;

    /// <summary>Directional sun unit vector pointing toward the sun in Quake Z-up space.</summary>
    public Vector3 SunDirection { get; init; } = new(0.5f, -0.3f, 0.81f);

    /// <summary>Ambient fill RGB colour.</summary>
    public Vector3 AmbientColor { get; init; } = new(0.12f, 0.12f, 0.14f);

    /// <summary>Distance fog RGB colour.</summary>
    public Vector3 FogColor { get; init; } = Vector3.Zero;

    /// <summary>Exponential fog density (<c>0</c> disables fog).</summary>
    public float FogDensity { get; init; }

    /// <summary>Skybox identifier (empty string keeps default/no sky).</summary>
    public string SkyId { get; init; } = string.Empty;

    /// <summary>Optional role material replacements specific to this variant.</summary>
    public IReadOnlyDictionary<SurfaceRole, DecorRoleMaterialSpec> MaterialOverrides { get; init; }
        = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>();

    /// <summary>The colours this variant gives to the districts of its theme, by district id. A district not named here keeps its own.</summary>
    public IReadOnlyDictionary<string, DecorDistrictPaint> Paint { get; init; } = new Dictionary<string, DecorDistrictPaint>();
}

/// <summary>Another set of colours for one district. Anything left out stays as the district has it.</summary>
public sealed record DecorDistrictPaint
{
    public Vector3? Wall { get; init; }
    public Vector3? Dado { get; init; }
    public Vector3? Frame { get; init; }
    public Vector3? Metal { get; init; }
    public Vector3? Accent { get; init; }
    public Vector3? Light { get; init; }
    public Vector3? Floor { get; init; }
    public Vector3? Tile { get; init; }

    internal IEnumerable<(string Name, Vector3? Color)> Colours =>
        [("wall", Wall), ("dado", Dado), ("frame", Frame), ("metal", Metal), ("accent", Accent), ("light", Light), ("floor", Floor), ("tile", Tile)];

    public DecorDistrict On(DecorDistrict d) => d with
    {
        Wall = Wall ?? d.Wall, Dado = Dado ?? d.Dado, Frame = Frame ?? d.Frame, Metal = Metal ?? d.Metal,
        Accent = Accent ?? d.Accent, Light = Light ?? d.Light, Floor = Floor ?? d.Floor, Tile = Tile ?? d.Tile,
    };
}

/// <summary>
/// One declarative placement rule in a theme's architectural kit: what geometry to generate, what
/// interpreted feature class it attaches to, its dimensional/fairness constraints, optional light emission,
/// and a plain-language explanation for Step 3's "Why is this here" inspector (D16).
/// </summary>
public sealed class DecorKitRule
{
    public string RuleId { get; init; } = string.Empty;

    public DecorKitRuleKind Kind { get; init; } = DecorKitRuleKind.Sweep;

    public DecorTargetClass TargetClass { get; init; } = DecorTargetClass.WallFoot;

    /// <summary>Known sweep profile, parametric module, or procedural prop/foliage identifier.</summary>
    public string ProfileOrModuleId { get; init; } = string.Empty;

    public SurfaceRole MaterialRole { get; init; } = SurfaceRole.Trim;

    public SurfaceRole SecondaryRole { get; init; } = SurfaceRole.Detail;

    /// <summary>Maximum outward relief protrusion in Quake units (fairness default: &lt;= 8 below 96u, &lt;= 24 above).</summary>
    public float ReliefDepth { get; init; } = 6f;

    /// <summary>Characteristic width or jamb/member width in Quake units.</summary>
    public float Width { get; init; } = 16f;

    /// <summary>Characteristic height or profile thickness in Quake units.</summary>
    public float Height { get; init; } = 16f;

    /// <summary>Repeat spacing along bays/runs in Quake units (0 for continuous sweeps or single placements).</summary>
    public float Spacing { get; init; }

    /// <summary>Minimum feature span required before this rule applies (Quake units).</summary>
    public float MinSpan { get; init; }

    /// <summary>Maximum feature span allowed (0 = unbounded).</summary>
    public float MaxSpan { get; init; }

    /// <summary>Minimum height above the local floor where this piece is placed (Quake units).</summary>
    public float MinHeightAboveFloor { get; init; }

    /// <summary>Relative placement probability/weight (<c>1.0</c> = standard).</summary>
    public float DensityWeight { get; init; } = 1f;

    /// <summary>Which user dial scales this rule's presence or density.</summary>
    public DecorDialKind ScaleDial { get; init; } = DecorDialKind.Detail;

    /// <summary>Strength with which <see cref="ScaleDial"/> modulates this rule (<c>0</c> = fixed, <c>1</c> = linear).</summary>
    public float DialSensitivity { get; init; } = 1f;

    /// <summary>True for non-blocking soft pieces (foliage, banners, hanging chains/lamps).</summary>
    public bool SoftPiece { get; init; }

    /// <summary>True when this piece emits a theme light in D17.</summary>
    public bool EmitsLight { get; init; }

    /// <summary>RGB colour of a panel inlay or emitted light.</summary>
    public Vector3 LightColor { get; init; } = Vector3.One;

    /// <summary>Light intensity when <see cref="EmitsLight"/> is true.</summary>
    public float LightIntensity { get; init; }

    /// <summary>Light radius in Quake units when <see cref="EmitsLight"/> is true.</summary>
    public float LightRadius { get; init; }

    /// <summary>Plain-language explanation displayed by D16's "Why is this here" panel.</summary>
    public string PlainReason { get; init; } = string.Empty;
}

/// <summary>
/// One quarter of a map. Every district of a theme shares its materials and its kit, and differs in pigment,
/// lamp colour and wall rhythm, so neighbouring areas can be told apart without leaving the style.
/// A colour of zero keeps the stock colour of the theme.
/// </summary>
public sealed record DecorDistrict
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    /// <summary>Linear reflectance of the wall above the rail.</summary>
    public Vector3 Wall { get; init; }
    /// <summary>Wainscot below the rail.</summary>
    public Vector3 Dado { get; init; }
    /// <summary>Piers, posts and frames.</summary>
    public Vector3 Frame { get; init; }
    /// <summary>Caps, studs, fillets and other fittings.</summary>
    public Vector3 Metal { get; init; }
    /// <summary>The one strong colour. Used sparingly on inlays and painted courses.</summary>
    public Vector3 Accent { get; init; }
    /// <summary>Multiplies the colour of every lamp in the district.</summary>
    public Vector3 Light { get; init; } = Vector3.One;
    /// <summary>The coloured glass a team hangs over its lamps, and how much of the light it colours. Not part of a theme.</summary>
    internal Vector4 Lamp { get; init; }
    /// <summary>Scales the distance between piers.</summary>
    public float Bays { get; init; } = 1;
    /// <summary>Which of the wall patterns of the theme's order to use.</summary>
    public int Motif { get; init; }
    /// <summary>How the floors are laid.</summary>
    public DecorPaving Paving { get; init; }
    public Vector3 Floor { get; init; }
    /// <summary>The second colour of the paving.</summary>
    public Vector3 Tile { get; init; }
    /// <summary>How the ceilings are built.</summary>
    public DecorPaving Soffit { get; init; }
}

/// <summary>
/// The natural ground of a theme: the rock of its cliffs and what lies loose on top of it. It is the same all over the map,
/// whatever district borders on it. Colours of zero are derived from the principal district.
/// </summary>
public sealed record DecorGroundSpec
{
    /// <summary>Linear reflectance of bare rock.</summary>
    public Vector3 Rock { get; init; }
    /// <summary>Sand, snow, moss, ash or whatever else gathers where the rock is level.</summary>
    public Vector3 Soil { get; init; }
    /// <summary>How far up a slope it lies: 0 for level ground only, 1 for all but the steepest faces.</summary>
    public float Cover { get; init; } = .4f;
    /// <summary>From 0, smooth as snow, to 1, coarse gravel.</summary>
    public float Grain { get; init; } = .5f;

    /// <summary>The same ground with its open colours filled in from <paramref name="paint"/>.</summary>
    internal DecorGroundSpec For(DecorDistrict? paint)
    {
        if (paint == null || Rock != default && Soil != default) return this;
        float grey = Vector3.Dot(paint.Wall, new Vector3(.2126f, .7152f, .0722f));
        return this with
        {
            Rock = Rock != default ? Rock : Vector3.Lerp(new(grey), paint.Wall, .55f) * .62f,
            Soil = Soil != default ? Soil : paint.Floor,
        };
    }
}

/// <summary>Colour of a theme's water. Slime and lava keep the colours of the map.</summary>
public sealed record DecorWaterSpec
{
    /// <summary>Linear colour that deep water scatters. Zero keeps the hue of the map's own water.</summary>
    public Vector3 Body { get; init; }
    /// <summary>1 for a clear pool, less for silt and algae, more for spring water.</summary>
    public float Clarity { get; init; } = 1f;
}

/// <summary>
/// How a theme is made, where it does not have a workshop of its own. The joinery, fittings and carving of a wall are drawn by code, and a
/// theme file says whose it uses. The colours always come from the file.
/// </summary>
public sealed record DecorCraftSpec
{
    /// <summary>The built-in theme whose frames, fittings, props and mouldings this one uses. Empty for its own.</summary>
    public string Like { get; init; } = string.Empty;
    /// <summary>The theme whose lamps hang here, or one of <see cref="DecorKitGeometry.LampStyles"/>. Empty for those of <see cref="Like"/>.</summary>
    public string Lamps { get; init; } = string.Empty;
    /// <summary>The centrepiece of a long wall: one of <see cref="DecorKitGeometry.CrestStyles"/>. Empty for that of <see cref="Like"/>.</summary>
    public string Crest { get; init; } = string.Empty;
    /// <summary>The theme whose wear, stains and paintwork the walls show. Empty for those of <see cref="Like"/>.</summary>
    public string Paint { get; init; } = string.Empty;
    /// <summary>What walls and ceilings are made of. None for the material of <see cref="Like"/>.</summary>
    public DecorMaterialSet Walls { get; init; }
    public DecorMaterialSet Floors { get; init; }
}

/// <summary>Pattern of a floor or a ceiling, laid out from the middle of each space and bordered along its walls.</summary>
public enum DecorPaving : byte
{
    None,
    // Floors
    Flag, Checker, Hex, Herringbone, Parquet, Tatami, Plate, Octagon, Cobble, Lozenge, Plank,
    // Ceilings
    Coffer, Panel, Board,
}

/// <summary>
/// Default "Keep from original map" switches for a theme (plan §11.2 &amp; §11.6).
/// Collision is ALWAYS preserved by fairness rules; <see cref="EffectiveKeepCollision"/> is unconditionally true.
/// </summary>
public readonly record struct DecorGameplayKeepDefaults(
    bool KeepCollision,
    bool KeepItems,
    bool KeepCustomTextures,
    bool KeepCustomLights)
{
    public static DecorGameplayKeepDefaults Default => new(
        KeepCollision: true,
        KeepItems: true,
        KeepCustomTextures: false,
        KeepCustomLights: false);

    /// <summary>Enforced fairness invariant: decoration never alters collision.</summary>
    public bool EffectiveKeepCollision => true;
}

/// <summary>
/// A resolved role material with variant overrides, global colour grading, and weathering biases applied.
/// </summary>
public sealed class DecorResolvedMaterial
{
    public SurfaceRole Role { get; init; }
    public string BaseTexture { get; init; } = string.Empty;
    public DecorColorGrade EffectiveBaseGrade { get; init; } = DecorColorGrade.Identity;
    public float TexScale { get; init; } = 1f;
    public IReadOnlyList<DecorMaterialLayerSpec> EffectiveLayers { get; init; } = Array.Empty<DecorMaterialLayerSpec>();
}

/// <summary>
/// Complete data-only theme pack (<c>.vtheme</c>): metadata, colour-graded/blended role materials,
/// variants with lighting/sky/weathering biases, declarative kit geometry rules, and gameplay keep defaults.
/// Contains zero executable code.
/// </summary>
public sealed class DecorThemePack
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public int Version { get; init; } = 1;

    public DecorThemeCategory Category { get; init; } = DecorThemeCategory.Minimal;

    public string Description { get; init; } = string.Empty;

    public DecorAssetSource AssetSource { get; init; } = DecorAssetSource.ShippedOnly;

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<SurfaceRole, DecorRoleMaterialSpec> Materials { get; init; }
        = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>();

    public IReadOnlyList<DecorVariantSpec> Variants { get; init; } = Array.Empty<DecorVariantSpec>();

    public IReadOnlyList<DecorKitRule> KitRules { get; init; } = Array.Empty<DecorKitRule>();

    /// <summary>Colour and rhythm of the areas of a map, the principal area first. Empty for one uniform style.</summary>
    public IReadOnlyList<DecorDistrict> Districts { get; init; } = Array.Empty<DecorDistrict>();

    public DecorGroundSpec Ground { get; init; } = new();

    public DecorWaterSpec Water { get; init; } = new();

    public DecorCraftSpec Craft { get; init; } = new();

    // The names by which the solver and the renderer choose shapes. A theme with a workshop of its own goes by its id.
    internal string Joinery => Craft.Like.Length > 0 ? Craft.Like : Id;
    internal string LampStyle => Craft.Lamps.Length > 0 ? Craft.Lamps : Joinery;
    internal string CrestStyle => Craft.Crest.Length > 0 ? Craft.Crest : Joinery;
    internal string PaintStyle => Craft.Paint.Length > 0 ? Craft.Paint : Joinery;

    public DecorGameplayKeepDefaults GameplayKeep { get; init; } = DecorGameplayKeepDefaults.Default;

    /// <summary>First variant in the pack, or null if the pack defines none.</summary>
    public DecorVariantSpec? DefaultVariant => Variants.Count > 0 ? Variants[0] : null;

    /// <summary>The districts of this theme in the colours of one variant.</summary>
    public IReadOnlyList<DecorDistrict> DistrictsIn(DecorVariantSpec? variant)
        => variant is not { Paint.Count: > 0 } ? Districts
            : [.. Districts.Select(d => variant.Paint.TryGetValue(d.Id, out var paint) ? paint.On(d) : d)];

    /// <summary>Find a variant by id (case-insensitive), or null if not found.</summary>
    public DecorVariantSpec? FindVariant(string? variantId)
    {
        if (string.IsNullOrEmpty(variantId))
            return DefaultVariant;
        for (int i = 0; i < Variants.Count; i++)
            if (string.Equals(Variants[i].Id, variantId, StringComparison.OrdinalIgnoreCase))
                return Variants[i];
        return null;
    }

    /// <summary>
    /// Resolve the effective graded and bias-adjusted material stack for <paramref name="role"/> under an
    /// optional <paramref name="variant"/>, walking sensible role fallbacks when a role is not explicitly authored.
    /// </summary>
    public DecorResolvedMaterial? ResolveMaterial(SurfaceRole role, DecorVariantSpec? variant = null)
    {
        DecorRoleMaterialSpec? spec = FindMaterialWithFallback(role, variant);
        if (spec is null)
            return null;

        DecorColorGrade globalGrade = variant?.GlobalGrade ?? DecorColorGrade.Identity;
        float dirtBias = variant?.DirtBias ?? 1f;
        float wearBias = variant?.WearBias ?? 1f;
        float greeneryBias = variant?.GreeneryBias ?? 1f;

        var resolvedLayers = new List<DecorMaterialLayerSpec>(spec.OverlayLayers.Count);
        for (int i = 0; i < spec.OverlayLayers.Count; i++)
        {
            DecorMaterialLayerSpec layer = spec.OverlayLayers[i];
            float bias = layer.Channel switch
            {
                WeatheringChannel.Dirt or WeatheringChannel.Grime or WeatheringChannel.Damp or WeatheringChannel.Soot
                    => dirtBias,
                WeatheringChannel.Wear or WeatheringChannel.Rust
                    => wearBias,
                WeatheringChannel.Moss or WeatheringChannel.Vines
                    => greeneryBias,
                _ => 1f,
            };

            float effectiveStrength = Math.Clamp(layer.Strength * Math.Max(0f, bias), 0f, 1f);
            resolvedLayers.Add(new DecorMaterialLayerSpec
            {
                Texture = layer.Texture,
                Channel = layer.Channel,
                BlendMode = layer.BlendMode,
                Strength = effectiveStrength,
                Contrast = layer.Contrast,
                Scale = layer.Scale,
                HeightMin = layer.HeightMin,
                HeightMax = layer.HeightMax,
                Grade = DecorColorGrade.Compose(layer.Grade, globalGrade),
            });
        }

        return new DecorResolvedMaterial
        {
            Role = role,
            BaseTexture = spec.BaseTexture,
            EffectiveBaseGrade = DecorColorGrade.Compose(spec.BaseGrade, globalGrade),
            TexScale = spec.TexScale,
            EffectiveLayers = resolvedLayers,
        };
    }

    /// <summary>
    /// Deterministic SHA-256 hex digest of this pack's canonical serialized <c>.vtheme</c> form
    /// (for build-cache keying in P6/D13).
    /// </summary>
    public string ComputeContentHash()
    {
        string canonical = DecorThemeParser.Serialize(this);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private DecorRoleMaterialSpec? FindMaterialWithFallback(SurfaceRole role, DecorVariantSpec? variant)
    {
        if (TryGetRole(role, variant, out DecorRoleMaterialSpec? direct))
            return direct;

        foreach (SurfaceRole fallback in FallbackChain(role))
            if (TryGetRole(fallback, variant, out DecorRoleMaterialSpec? found))
                return found;

        return null;
    }

    private bool TryGetRole(SurfaceRole role, DecorVariantSpec? variant, out DecorRoleMaterialSpec? spec)
    {
        if (variant is not null && variant.MaterialOverrides.TryGetValue(role, out spec))
            return true;
        return Materials.TryGetValue(role, out spec);
    }

    private static ReadOnlySpan<SurfaceRole> FallbackChain(SurfaceRole role) => role switch
    {
        SurfaceRole.FloorTrim => [SurfaceRole.Trim, SurfaceRole.Floor],
        SurfaceRole.WallLower => [SurfaceRole.WallMain],
        SurfaceRole.WallUpper => [SurfaceRole.WallMain],
        SurfaceRole.Pillar => [SurfaceRole.WallMain, SurfaceRole.Trim],
        SurfaceRole.Arch => [SurfaceRole.Trim, SurfaceRole.WallMain],
        SurfaceRole.StairTread => [SurfaceRole.Floor, SurfaceRole.Trim],
        SurfaceRole.StairRiser => [SurfaceRole.Trim, SurfaceRole.Floor],
        SurfaceRole.Ramp => [SurfaceRole.Floor],
        SurfaceRole.DoorFrame => [SurfaceRole.Trim, SurfaceRole.WallMain],
        SurfaceRole.WindowFrame => [SurfaceRole.Trim, SurfaceRole.WallMain],
        SurfaceRole.MetalAccent => [SurfaceRole.Trim, SurfaceRole.Detail],
        SurfaceRole.Detail => [SurfaceRole.Trim, SurfaceRole.WallMain],
        _ => ReadOnlySpan<SurfaceRole>.Empty,
    };
}
