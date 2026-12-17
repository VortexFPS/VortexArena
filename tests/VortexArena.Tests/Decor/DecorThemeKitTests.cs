using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

public sealed class DecorThemeKitTests
{
    // =============================================================================================
    //  D11 — DecorColorGrade
    // =============================================================================================

    [Fact]
    public void ColorGrade_Identity_LeavesRgbUnchanged()
    {
        DecorColorGrade id = DecorColorGrade.Identity;
        Assert.True(id.IsIdentity);
        Assert.True(id.IsFiniteAndValid);

        Vector3[] samples =
        {
            new(0f, 0f, 0f),
            new(1f, 1f, 1f),
            new(0.25f, 0.55f, 0.85f),
            new(0.92f, 0.14f, 0.37f),
        };

        foreach (Vector3 s in samples)
        {
            Vector3 outRgb = id.ApplyToRgb(s);
            Assert.Equal(s.X, outRgb.X, precision: 5);
            Assert.Equal(s.Y, outRgb.Y, precision: 5);
            Assert.Equal(s.Z, outRgb.Z, precision: 5);
        }
    }

    [Fact]
    public void ColorGrade_HueShift_RotatesPrimaryColorsAndPreservesGreys()
    {
        var shift120 = new DecorColorGrade(Vector3.One, 120f, 1f, 1f, 1f);
        var shift240 = new DecorColorGrade(Vector3.One, 240f, 1f, 1f, 1f);
        var shift360 = new DecorColorGrade(Vector3.One, 360f, 1f, 1f, 1f);

        Vector3 red = new(1f, 0f, 0f);
        Vector3 toGreen = shift120.ApplyToRgb(red);
        Assert.InRange(toGreen.X, 0f, 1e-4f);
        Assert.InRange(toGreen.Y, 1f - 1e-4f, 1f);
        Assert.InRange(toGreen.Z, 0f, 1e-4f);

        Vector3 toBlue = shift240.ApplyToRgb(red);
        Assert.InRange(toBlue.X, 0f, 1e-4f);
        Assert.InRange(toBlue.Y, 0f, 1e-4f);
        Assert.InRange(toBlue.Z, 1f - 1e-4f, 1f);

        Vector3 backToRed = shift360.ApplyToRgb(red);
        Assert.InRange(backToRed.X, 1f - 1e-4f, 1f);
        Assert.InRange(backToRed.Y, 0f, 1e-4f);
        Assert.InRange(backToRed.Z, 0f, 1e-4f);

        // Pure neutral greys are invariant under arbitrary hue shift
        Vector3 grey = new(0.45f, 0.45f, 0.45f);
        Vector3 rotatedGrey = new DecorColorGrade(Vector3.One, 73f, 1f, 1f, 1f).ApplyToRgb(grey);
        Assert.Equal(grey.X, rotatedGrey.X, precision: 4);
        Assert.Equal(grey.Y, rotatedGrey.Y, precision: 4);
        Assert.Equal(grey.Z, rotatedGrey.Z, precision: 4);
    }

    [Fact]
    public void ColorGrade_ComposeAndClamping_BehaveDeterministically()
    {
        var baseGrade = new DecorColorGrade(new Vector3(0.9f, 0.8f, 0.7f), 150f, 1.2f, 1.1f, 0.95f);
        var variantGrade = new DecorColorGrade(new Vector3(1.1f, 0.9f, 1.0f), 60f, 0.8f, 1.05f, 1.1f);

        DecorColorGrade composed = DecorColorGrade.Compose(baseGrade, variantGrade);
        Assert.Equal(0.9f * 1.1f, composed.TintRgb.X, precision: 5);
        Assert.Equal(0.8f * 0.9f, composed.TintRgb.Y, precision: 5);
        Assert.Equal(0.7f * 1.0f, composed.TintRgb.Z, precision: 5);
        // 150 + 60 = 210 wraps to -150 in [-180, 180)
        Assert.Equal(-150f, composed.HueShiftDeg, precision: 4);
        Assert.Equal(1.2f * 0.8f, composed.Saturation, precision: 5);
        Assert.Equal(1.1f * 1.05f, composed.Contrast, precision: 5);
        Assert.Equal(0.95f * 1.1f, composed.Brightness, precision: 5);

        // Identity composition is exact
        Assert.Equal(baseGrade.Clamped(), DecorColorGrade.Compose(DecorColorGrade.Identity, baseGrade));
        Assert.Equal(baseGrade.Clamped(), DecorColorGrade.Compose(baseGrade, DecorColorGrade.Identity));

        // Extreme / non-finite grades clamp cleanly without producing NaN
        var extreme = new DecorColorGrade(new Vector3(99f, -5f, float.NaN), float.PositiveInfinity, 50f, -1f, 100f);
        Assert.False(extreme.IsFiniteAndValid);
        DecorColorGrade clamped = extreme.Clamped();
        Assert.True(clamped.IsFiniteAndValid);
        Assert.Equal(DecorColorGrade.MaxMultiplier, clamped.TintRgb.X);
        Assert.Equal(0f, clamped.TintRgb.Y);
        Assert.Equal(1f, clamped.TintRgb.Z);
        Assert.Equal(0f, clamped.HueShiftDeg);

        Vector3 rgb = extreme.ApplyToRgb(new Vector3(0.5f, 0.5f, 0.5f));
        Assert.InRange(rgb.X, 0f, 1f);
        Assert.InRange(rgb.Y, 0f, 1f);
        Assert.InRange(rgb.Z, 0f, 1f);
    }

    [Fact]
    public void ColorGrade_DesaturationAndContrast_ClampToUnitRange()
    {
        var desat = new DecorColorGrade(Vector3.One, 0f, 0f, 1f, 1f);
        Vector3 green = desat.ApplyToRgb(new Vector3(0f, 1f, 0f));
        Assert.Equal(green.X, green.Y, precision: 5);
        Assert.Equal(green.Y, green.Z, precision: 5);
        Assert.Equal(0.7152f, green.X, precision: 4);

        var highContrast = new DecorColorGrade(Vector3.One, 0f, 1f, 3f, 2f);
        Vector3 bright = highContrast.ApplyToRgb(new Vector3(0.9f, 0.1f, 0.5f));
        Assert.Equal(1f, bright.X);
        Assert.Equal(0f, bright.Y);
        Assert.Equal(1f, bright.Z);
    }

    // =============================================================================================
    //  D11 — .vtheme Parser & Serializer
    // =============================================================================================

    [Fact]
    public void ThemeParser_FullPack_RoundTripsByteIdentically()
    {
        DecorThemePack original = BuildSampleCathedralPack();

        string serialized1 = DecorThemeParser.Serialize(original);
        DecorThemePack reparsed = DecorThemeParser.Parse(serialized1);
        string serialized2 = DecorThemeParser.Serialize(reparsed);

        Assert.Equal(serialized1, serialized2);
        Assert.Equal(original.ComputeContentHash(), reparsed.ComputeContentHash());

        Assert.Equal(original.Id, reparsed.Id);
        Assert.Equal(original.DisplayName, reparsed.DisplayName);
        Assert.Equal(original.Version, reparsed.Version);
        Assert.Equal(original.Category, reparsed.Category);
        Assert.Equal(original.AssetSource, reparsed.AssetSource);
        Assert.Equal(original.Description, reparsed.Description);
        Assert.Equal(original.Tags, reparsed.Tags);
        Assert.Equal(original.GameplayKeep, reparsed.GameplayKeep);

        Assert.Equal(original.Materials.Count, reparsed.Materials.Count);
        DecorRoleMaterialSpec wall = reparsed.Materials[SurfaceRole.WallMain];
        Assert.Equal("textures/stein1x/stone_wall01", wall.BaseTexture);
        Assert.Equal(2, wall.OverlayLayers.Count);
        Assert.Equal(WeatheringChannel.Dirt, wall.OverlayLayers[0].Channel);
        Assert.Equal(WeatheringChannel.Moss, wall.OverlayLayers[1].Channel);
        Assert.Equal(48f, wall.OverlayLayers[0].HeightMax);

        Assert.Equal(2, reparsed.Variants.Count);
        Assert.Equal("ruined", reparsed.Variants[1].Id);
        Assert.Equal(2.1f, reparsed.Variants[1].GreeneryBias);
        Assert.True(reparsed.Variants[1].MaterialOverrides.ContainsKey(SurfaceRole.Floor));

        Assert.Equal(original.KitRules.Count, reparsed.KitRules.Count);
        DecorKitRule torchRule = reparsed.KitRules.Single(r => r.RuleId == "pillar_torches");
        Assert.True(torchRule.EmitsLight);
        Assert.Equal(320f, torchRule.LightRadius);
        Assert.Equal(DecorDialKind.Detail, torchRule.ScaleDial);
        Assert.Contains("pillars", torchRule.PlainReason);
    }

    [Fact]
    public void ThemeParser_SupportsHexColorsAndComments()
    {
        const string text = """
            // vtheme 1
            # Cathedral minimal test with hex colours
            theme "hex_test" {
              display_name "Hex Test"
              version 2
              category Gothic
              asset_source ShippedOnly
              tags "gothic" "hex"

              materials {
                role WallMain {
                  base_texture "textures/stein1x/wall01"
                  grade {
                    tint #ff8000
                    hue_shift -12.5
                    saturation 0.9
                    contrast 1.1
                    brightness 1.0
                  }
                }
              }

              variant "warm" {
                display_name "Warm"
                sun_color #fff3de
                sun_direction 0.5 -0.2 0.8
                ambient_color #1a1814
                fog_color #000000
              }
            }
            """;

        DecorThemePack pack = DecorThemeParser.Parse(text);
        Assert.Equal("hex_test", pack.Id);
        Assert.Equal(2, pack.Version);
        Vector3 wallTint = pack.Materials[SurfaceRole.WallMain].BaseGrade.TintRgb;
        Assert.Equal(1f, wallTint.X, precision: 3);
        Assert.Equal(128f / 255f, wallTint.Y, precision: 3);
        Assert.Equal(0f, wallTint.Z, precision: 3);
        Assert.Equal(255f / 255f, pack.Variants[0].SunColor.X, precision: 3);
        Assert.Equal(0xf3 / 255f, pack.Variants[0].SunColor.Y, precision: 3);
        Assert.Equal(0xde / 255f, pack.Variants[0].SunColor.Z, precision: 3);
    }

    [Theory]
    [InlineData("// vtheme 99\ntheme \"a\" {\n}\n", 1, "not supported")]
    [InlineData("theme \"a\" {\n  display_name \"A\"\n  bogus_field 123\n}\n", 3, "unknown theme directive")]
    [InlineData("theme \"a\" {\n  display_name \"unterminated\n}\n", 2, "unterminated quoted string")]
    [InlineData("theme \"a\" {\n  category NotACategory\n}\n", 2, "unknown DecorThemeCategory")]
    [InlineData("theme \"a\" {\n  category 3\n}\n", 2, "expected named")]
    [InlineData("theme \"a\" {\n  version not_an_int\n}\n", 2, "invalid integer")]
    [InlineData("theme \"a\" {\n  display_name \"A\"\n", 1, "unterminated 'theme' block")]
    public void ThemeParser_MalformedInput_ReportsExactLineNumber(string input, int expectedLine, string expectedFragment)
    {
        var ex = Assert.Throws<DecorThemeParseException>(() => DecorThemeParser.Parse(input));
        Assert.Equal(expectedLine, ex.LineNumber);
        Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =============================================================================================
    //  D11 — DecorThemeValidator & Material Resolution
    // =============================================================================================

    [Fact]
    public void ThemeValidator_ValidPack_PassesCleanlyAndWarnsOnlyOnMissingTextures()
    {
        DecorThemePack pack = BuildSampleCathedralPack();

        DecorThemeValidationResult withoutTexCheck = DecorThemeValidator.Validate(pack);
        Assert.True(withoutTexCheck.IsValid, string.Join("; ", withoutTexCheck.Errors.Select(e => e.Message)));
        Assert.Empty(withoutTexCheck.Errors);
        Assert.Empty(withoutTexCheck.Warnings);

        var partialTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "textures/stein1x/stone_wall01",
            "textures/phillipk2x/floor_stone01",
        };
        DecorThemeValidationResult withTexCheck = DecorThemeValidator.Validate(pack, partialTextures);
        Assert.True(withTexCheck.IsValid);
        Assert.NotEmpty(withTexCheck.Warnings);
        Assert.All(withTexCheck.Warnings, w => Assert.Equal("MISSING_TEXTURE", w.Code));
    }

    [Fact]
    public void ThemeValidator_CatchesInvalidFieldsAndFairnessViolations()
    {
        var broken = new DecorThemePack
        {
            Id = "../Escape!",
            DisplayName = "",
            Version = 0,
            GameplayKeep = new DecorGameplayKeepDefaults(KeepCollision: false, KeepItems: true, KeepCustomTextures: false, KeepCustomLights: false),
            Materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>
            {
                [SurfaceRole.WallMain] = new DecorRoleMaterialSpec
                {
                    Role = SurfaceRole.WallMain,
                    BaseTexture = "../secret/wall",
                    BaseGrade = new DecorColorGrade(new Vector3(-1f, 1f, 1f), float.NaN, 1f, 1f, 1f),
                    TexScale = 0f,
                    OverlayLayers = new[]
                    {
                        new DecorMaterialLayerSpec { Texture = "t1", Channel = WeatheringChannel.None, Strength = 1.5f, HeightMin = 80f, HeightMax = 20f },
                        new DecorMaterialLayerSpec { Texture = "t2", Channel = WeatheringChannel.Dirt },
                        new DecorMaterialLayerSpec { Texture = "t3", Channel = WeatheringChannel.Moss },
                        new DecorMaterialLayerSpec { Texture = "t4", Channel = WeatheringChannel.Vines },
                    },
                },
            },
            Variants = Array.Empty<DecorVariantSpec>(),
            KitRules = new[]
            {
                new DecorKitRule
                {
                    RuleId = "dup_rule",
                    Kind = DecorKitRuleKind.Sweep,
                    ProfileOrModuleId = "pointed_arch", // wrong kind: pointed_arch is a Module, not a Sweep!
                    ReliefDepth = 100f,
                    EmitsLight = true,
                    LightColor = Vector3.Zero,
                    LightIntensity = 0f,
                    LightRadius = -5f,
                    PlainReason = "",
                },
                new DecorKitRule
                {
                    RuleId = "dup_rule",
                    Kind = DecorKitRuleKind.Module,
                    ProfileOrModuleId = "nonexistent_module",
                    ReliefDepth = 12f, // exceeds touch limit of 8u below 96u -> warning
                    MinHeightAboveFloor = 0f,
                    PlainReason = "test",
                },
            },
        };

        DecorThemeValidationResult res = DecorThemeValidator.Validate(broken);
        Assert.False(res.IsValid);

        HashSet<string> errorCodes = res.Errors.Select(e => e.Code).ToHashSet();
        Assert.Contains("INVALID_THEME_ID", errorCodes);
        Assert.Contains("MISSING_DISPLAY_NAME", errorCodes);
        Assert.Contains("INVALID_VERSION", errorCodes);
        Assert.Contains("COLLISION_FAIRNESS_VIOLATION", errorCodes);
        Assert.Contains("NO_VARIANTS", errorCodes);
        Assert.Contains("UNSAFE_TEXTURE_PATH", errorCodes);
        Assert.Contains("INVALID_COLOR_GRADE", errorCodes);
        Assert.Contains("INVALID_TEX_SCALE", errorCodes);
        Assert.Contains("TOO_MANY_OVERLAY_LAYERS", errorCodes);
        Assert.Contains("INVALID_WEATHERING_CHANNEL", errorCodes);
        Assert.Contains("INVALID_LAYER_STRENGTH", errorCodes);
        Assert.Contains("INVERTED_HEIGHT_RANGE", errorCodes);
        Assert.Contains("UNKNOWN_KIT_ID", errorCodes);
        Assert.Contains("DUPLICATE_RULE_ID", errorCodes);
        Assert.Contains("INVALID_RELIEF_DEPTH", errorCodes);
        Assert.Contains("ZERO_LIGHT_COLOR", errorCodes);
        Assert.Contains("INVALID_LIGHT_INTENSITY", errorCodes);
        Assert.Contains("INVALID_LIGHT_RADIUS", errorCodes);

        HashSet<string> warnCodes = res.Warnings.Select(w => w.Code).ToHashSet();
        Assert.Contains("RELIEF_EXCEEDS_TOUCH_LIMIT", warnCodes);
        Assert.Contains("MISSING_REASON", warnCodes);
    }

    [Fact]
    public void ThemePack_ResolveMaterial_AppliesOverridesGradesAndWeatheringBiases()
    {
        DecorThemePack pack = BuildSampleCathedralPack();
        DecorVariantSpec ruined = pack.FindVariant("ruined")!;

        // WallMain inherits from base pack, graded with ruined GlobalGrade, moss boosted by GreeneryBias (2.1)
        DecorResolvedMaterial? wall = pack.ResolveMaterial(SurfaceRole.WallMain, ruined);
        Assert.NotNull(wall);
        Assert.Equal("textures/stein1x/stone_wall01", wall.BaseTexture);
        Assert.Equal(
            DecorColorGrade.Compose(pack.Materials[SurfaceRole.WallMain].BaseGrade, ruined.GlobalGrade),
            wall.EffectiveBaseGrade);

        DecorMaterialLayerSpec mossLayer = wall.EffectiveLayers.Single(l => l.Channel == WeatheringChannel.Moss);
        // Base moss strength 0.45 * ruined GreeneryBias 2.1 = 0.945
        Assert.Equal(0.45f * 2.1f, mossLayer.Strength, precision: 4);

        // Floor uses ruined variant override texture
        DecorResolvedMaterial? floor = pack.ResolveMaterial(SurfaceRole.Floor, ruined);
        Assert.NotNull(floor);
        Assert.Equal("textures/terrain01x/moss_flagstone", floor.BaseTexture);

        // Unauthored WallLower falls back cleanly to WallMain
        DecorResolvedMaterial? wallLower = pack.ResolveMaterial(SurfaceRole.WallLower, ruined);
        Assert.NotNull(wallLower);
        Assert.Equal("textures/stein1x/stone_wall01", wallLower.BaseTexture);
    }

    // =============================================================================================
    //  D11 — DecorThemeCatalog
    // =============================================================================================

    [Fact]
    public void ThemeCatalog_LoadsOverridesDeterministicallyAndSkipsInvalidFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "va_decor_catalog_" + Guid.NewGuid().ToString("N"));
        string shippedDir = Path.Combine(root, "shipped");
        string userDir = Path.Combine(root, "user");
        Directory.CreateDirectory(shippedDir);
        Directory.CreateDirectory(userDir);

        try
        {
            DecorThemePack cathedral = BuildSampleCathedralPack();
            DecorThemePack foundry = new()
            {
                Id = "foundry",
                DisplayName = "Foundry",
                Version = 1,
                Category = DecorThemeCategory.Industrial,
                Description = "Heavy industry: girders, pipes, grating, rust.",
                Tags = new[] { "industrial", "rust", "pipes" },
                Materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>
                {
                    [SurfaceRole.WallMain] = new DecorRoleMaterialSpec { Role = SurfaceRole.WallMain, BaseTexture = "textures/trak5x/base01" },
                },
                Variants = new[] { new DecorVariantSpec { Id = "working", DisplayName = "Working" } },
            };

            DecorThemePack cathedralOverride = new()
            {
                Id = "cathedral",
                DisplayName = "Cathedral (Custom)",
                Version = 2,
                Category = DecorThemeCategory.Gothic,
                Description = "User-overridden gothic cathedral pack.",
                Tags = new[] { "gothic", "custom" },
                Materials = cathedral.Materials,
                Variants = cathedral.Variants,
                KitRules = cathedral.KitRules,
            };

            File.WriteAllText(Path.Combine(shippedDir, "z_foundry.vtheme"), DecorThemeParser.Serialize(foundry));
            File.WriteAllText(Path.Combine(shippedDir, "a_cathedral.vtheme"), DecorThemeParser.Serialize(cathedral));
            File.WriteAllText(Path.Combine(shippedDir, "broken.vtheme"), "theme \"bad\" {\n  unknown_key 42\n}\n");
            File.WriteAllText(Path.Combine(userDir, "cathedral_override.vtheme"), DecorThemeParser.Serialize(cathedralOverride));

            DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories(new[] { shippedDir, userDir });

            Assert.Equal(2, catalog.Packs.Count);
            Assert.Single(catalog.LoadErrors);
            Assert.Contains("broken.vtheme", catalog.LoadErrors[0].SourcePath);

            // Deterministic alphabetical sort by DisplayName
            Assert.Equal("cathedral", catalog.Packs[0].Id);
            Assert.Equal("foundry", catalog.Packs[1].Id);

            // User override won
            Assert.True(catalog.TryGetEntry("cathedral", out DecorThemeEntry entry));
            Assert.True(entry.IsOverride);
            Assert.Equal(2, entry.Pack.Version);
            Assert.Equal("Cathedral (Custom)", entry.Pack.DisplayName);

            // Plain-word search
            IReadOnlyList<DecorThemePack> rustHits = catalog.Search("rust pipes");
            Assert.Single(rustHits);
            Assert.Equal("foundry", rustHits[0].Id);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // =============================================================================================
    //  D12 — Sweeps
    // =============================================================================================

    [Fact]
    public void KitGeometry_AllSweepProfiles_ProduceValidDeterministicGeometryAndRespectBounds()
    {
        Assert.Equal(12, DecorKitGeometry.SweepProfileIds.Count);

        // Straight wall run along +X with wall normal +Y
        Vector3[] straightRun = { new(0f, 0f, 0f), new(128f, 0f, 0f) };
        Vector3[] reversedRun = { new(128f, 0f, 0f), new(0f, 0f, 0f) };
        // L-shaped mitered room corner
        Vector3[] cornerRun = { new(0f, 0f, 0f), new(128f, 0f, 0f), new(128f, 128f, 0f) };
        // Closed square perimeter
        Vector3[] closedRoom = { new(0f, 0f, 0f), new(128f, 0f, 0f), new(128f, 128f, 0f), new(0f, 128f, 0f) };

        const float relief = 6f;
        const float height = 16f;

        foreach (string profileId in DecorKitGeometry.SweepProfileIds)
        {
            DecorMeshData straight1 = DecorKitGeometry.GenerateSweep(profileId, straightRun, Vector3.UnitY, relief, height, "textures/trim");
            DecorMeshData straight2 = DecorKitGeometry.GenerateSweep(profileId, straightRun, Vector3.UnitY, relief, height, "textures/trim");

            Assert.False(straight1.IsEmpty, $"Sweep '{profileId}' returned empty mesh.");
            Assert.True(straight1.ValidateGeometry(out string? err), $"Sweep '{profileId}' invalid: {err}");
            Assert.Equal(straight1.ComputeGeometryHash(), straight2.ComputeGeometryHash());

            // Straight run must strictly honor reliefDepth along +Y and height along +Z
            Assert.InRange(straight1.BoundsMin.Y, -1e-3f, relief + 1e-3f);
            Assert.InRange(straight1.BoundsMax.Y, 0.1f, relief + 1e-3f);
            Assert.InRange(straight1.BoundsMin.Z, -1e-3f, height + 1e-3f);
            Assert.InRange(straight1.BoundsMax.Z, 0.1f, height + 1e-3f);

            // Reversed direction along same wall stays right-side-up and outward-wound
            DecorMeshData rev = DecorKitGeometry.GenerateSweep(profileId, reversedRun, Vector3.UnitY, relief, height);
            Assert.True(rev.ValidateGeometry(out string? revErr), $"Reversed sweep '{profileId}' invalid: {revErr}");
            Assert.InRange(rev.BoundsMin.Z, -1e-3f, height + 1e-3f);
            Assert.InRange(rev.BoundsMax.Z, 0.1f, height + 1e-3f);

            // Mitered L-corner
            DecorMeshData corner = DecorKitGeometry.GenerateSweep(profileId, cornerRun, Vector3.UnitY, relief, height);
            Assert.False(corner.IsEmpty);
            Assert.True(corner.ValidateGeometry(out string? cornerErr), $"Corner sweep '{profileId}' invalid: {cornerErr}");

            // Closed room loop
            DecorMeshData loop = DecorKitGeometry.GenerateSweep(profileId, closedRoom, Vector3.UnitY, relief, height, closedLoop: true, capEnds: false);
            Assert.False(loop.IsEmpty);
            Assert.True(loop.ValidateGeometry(out string? loopErr), $"Loop sweep '{profileId}' invalid: {loopErr}");
        }
    }

    // =============================================================================================
    //  D12 — Parametric Modules (Doorways, Windows, Pillars, Ribs)
    // =============================================================================================

    [Fact]
    public void KitGeometry_AllModules_ProduceValidDeterministicMeshes()
    {
        Assert.Equal(24, DecorKitGeometry.ModuleIds.Count);

        var spec = new DecorModuleSpec(
            Origin: new Vector3(100f, 200f, 0f),
            Right: Vector3.UnitX,
            Up: Vector3.UnitZ,
            Normal: Vector3.UnitY,
            Width: 128f,
            Height: 160f,
            Depth: 64f,
            ReliefDepth: 8f,
            FrameWidth: 16f,
            Seed: 42);

        foreach (string moduleId in DecorKitGeometry.ModuleIds)
        {
            DecorMeshData m1 = DecorKitGeometry.GenerateModule(moduleId, spec, "textures/arch");
            DecorMeshData m2 = DecorKitGeometry.GenerateModule(moduleId, spec, "textures/arch");

            Assert.False(m1.IsEmpty, $"Module '{moduleId}' returned empty mesh.");
            Assert.True(m1.ValidateGeometry(out string? err), $"Module '{moduleId}' invalid: {err}");
            Assert.Equal(m1.ComputeGeometryHash(), m2.ComputeGeometryHash());
        }

        // Stained glass pane is flagged IsGlass = true
        DecorMeshData glass = DecorKitGeometry.GenerateModule("stained_glass_pane", spec, "textures/glass");
        Assert.True(glass.IsGlass);
        Assert.False(glass.IsSoft);
    }

    [Theory]
    [InlineData("pointed_arch")]
    [InlineData("round_arch")]
    [InlineData("flat_lintel")]
    [InlineData("industrial_frame")]
    [InlineData("tech_bulkhead_frame")]
    public void KitGeometry_DoorwayModules_NeverIntrudeInsideClearOpeningAndHonorReliefDepth(string moduleId)
    {
        (float W, float H, float R)[] openings =
        {
            (64f, 96f, 6f),
            (128f, 128f, 8f),
            (192f, 160f, 8f),
        };

        foreach ((float w, float h, float r) in openings)
        {
            Vector3 origin = new(256f, 64f, 16f);
            Vector3 right = Vector3.UnitX;
            Vector3 up = Vector3.UnitZ;
            Vector3 normal = Vector3.UnitY;

            var spec = new DecorModuleSpec(origin, right, up, normal, w, h, 0f, r, FrameWidth: 18f);
            DecorMeshData mesh = DecorKitGeometry.GenerateModule(moduleId, spec);

            Assert.False(mesh.IsEmpty);
            Assert.True(mesh.ValidateGeometry(out string? err), $"{moduleId} invalid: {err}");

            float halfW = w * 0.5f;
            const float eps = 1e-3f;

            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                Vector3 rel = mesh.Vertices[i] - origin;
                float x = Vector3.Dot(rel, right);
                float z = Vector3.Dot(rel, up);
                float d = Vector3.Dot(rel, normal);

                // Strictly within [0, ReliefDepth] along wall normal
                Assert.True(d >= -eps && d <= r + eps,
                    $"{moduleId} vertex {i} relief depth {d} outside [0, {r}].");

                // ZERO vertices strictly inside the clear doorway opening (-W/2, +W/2) x (0, H)
                bool intrudesOpening = MathF.Abs(x) < halfW - eps && z > eps && z < h - eps;
                Assert.False(intrudesOpening,
                    $"{moduleId} ({w}x{h}) vertex {i} at local (x={x}, z={z}) intrudes into clear doorway opening!");
            }
        }
    }

    [Theory]
    [InlineData("pillar_plinth_cap")]
    [InlineData("pillar_fluted_collar")]
    [InlineData("pillar_tech_brace")]
    public void KitGeometry_PillarModules_StayStrictlyWithinReliefDepth(string moduleId)
    {
        Vector3 origin = new(50f, -40f, 0f);
        const float w = 48f;
        const float d = 32f;
        const float h = 256f;
        const float r = 7f;
        const float eps = 1e-3f;

        var spec = new DecorModuleSpec(origin, Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY, w, h, d, r);
        DecorMeshData mesh = DecorKitGeometry.GenerateModule(moduleId, spec);

        Assert.False(mesh.IsEmpty);
        Assert.True(mesh.ValidateGeometry(out string? err), $"{moduleId} invalid: {err}");

        foreach (Vector3 v in mesh.Vertices)
        {
            Vector3 rel = v - origin;
            Assert.True(MathF.Abs(rel.X) <= w * 0.5f + r + eps, $"{moduleId} X={rel.X} exceeded {w * 0.5f + r}");
            Assert.True(MathF.Abs(rel.Y) <= d * 0.5f + r + eps, $"{moduleId} Y={rel.Y} exceeded {d * 0.5f + r}");
            Assert.True(rel.Z >= -eps && rel.Z <= h + eps, $"{moduleId} Z={rel.Z} outside [0, {h}]");
        }
    }

    [Theory]
    [InlineData("buttress_rib")]
    [InlineData("ceiling_girder")]
    [InlineData("vault_rib")]
    [InlineData("wall_pilaster")]
    [InlineData("bio_rib")]
    public void KitGeometry_BayAndVaultModules_StayWithinReliefDepth(string moduleId)
    {
        Vector3 origin = new(0f, 0f, 0f);
        const float r = 8f;
        const float eps = 1e-3f;

        var spec = new DecorModuleSpec(origin, Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY, 192f, 224f, 0f, r, FrameWidth: 20f);
        DecorMeshData mesh = DecorKitGeometry.GenerateModule(moduleId, spec);

        Assert.False(mesh.IsEmpty);
        Assert.True(mesh.ValidateGeometry(out string? err), $"{moduleId} invalid: {err}");

        foreach (Vector3 v in mesh.Vertices)
        {
            float d = Vector3.Dot(v - origin, Vector3.UnitY);
            Assert.True(d >= -eps && d <= r + eps, $"{moduleId} depth {d} outside [0, {r}].");
        }
    }

    // =============================================================================================
    //  D12 — Procedural Props & Soft Foliage
    // =============================================================================================

    [Fact]
    public void KitGeometry_AllPropsAndFoliage_ProduceValidDeterministicMeshes()
    {
        Assert.Equal(30, DecorKitGeometry.PropIds.Count);

        string[] greeneryIds = { "hanging_vines", "moss_clump", "ivy_patch", "fern_cluster",
            "grass_tuft", "spider_web", "alien_tendrils", "spore_cluster" };

        foreach (string propId in DecorKitGeometry.PropIds)
        {
            DecorMeshData p1 = DecorKitGeometry.GenerateProp(
                propId, new Vector3(12f, 34f, 56f), Vector3.UnitY, Vector3.UnitZ, scale: 1f, seed: 777, materialName: "textures/prop");
            DecorMeshData p2 = DecorKitGeometry.GenerateProp(
                propId, new Vector3(12f, 34f, 56f), Vector3.UnitY, Vector3.UnitZ, scale: 1f, seed: 777, materialName: "textures/prop");

            Assert.False(p1.IsEmpty, $"Prop '{propId}' returned empty mesh.");
            Assert.True(p1.ValidateGeometry(out string? err), $"Prop '{propId}' invalid: {err}");
            Assert.Equal(p1.ComputeGeometryHash(), p2.ComputeGeometryHash());

            if (greeneryIds.Contains(propId))
            {
                Assert.True(p1.IsSoft, $"Greenery prop '{propId}' must be tagged IsSoft = true.");

                // Greenery dial scaling cleanly grows bounding extents
                DecorMeshData small = DecorKitGeometry.GenerateProp(propId, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, scale: 0.5f, seed: 777);
                DecorMeshData large = DecorKitGeometry.GenerateProp(propId, Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, scale: 1.5f, seed: 777);
                Assert.True(small.ValidateGeometry(out _));
                Assert.True(large.ValidateGeometry(out _));
                Assert.True((large.BoundsMax - large.BoundsMin).Length() > (small.BoundsMax - small.BoundsMin).Length() * 2.5f);

                // Different seed produces distinct deterministic layout
                DecorMeshData altSeed = DecorKitGeometry.GenerateProp(propId, new Vector3(12f, 34f, 56f), Vector3.UnitY, Vector3.UnitZ, scale: 1f, seed: 999, materialName: "textures/prop");
                Assert.NotEqual(p1.ComputeGeometryHash(), altSeed.ComputeGeometryHash());
            }
        }
    }

    [Fact]
    public void MeshData_MergeAndMirrorTransform_PreserveValidOutwardWinding()
    {
        DecorMeshData a = DecorKitGeometry.GenerateProp("crate_box", new Vector3(0f, 0f, 0f), Vector3.UnitY, Vector3.UnitZ);
        DecorMeshData b = DecorKitGeometry.GenerateProp("barrel_cyl", new Vector3(64f, 0f, 0f), Vector3.UnitY, Vector3.UnitZ);

        DecorMeshData merged = DecorMeshData.MergeAll(new[] { a, b }, "textures/clutter");
        Assert.Equal(a.VertexCount + b.VertexCount, merged.VertexCount);
        Assert.Equal(a.TriangleCount + b.TriangleCount, merged.TriangleCount);
        Assert.True(merged.ValidateGeometry(out string? err), err);

        // Negative scale mirror must flip triangle winding to stay outward-wound
        merged.Transform(Matrix4x4.CreateScale(-1f, 1f, 1f));
        Assert.True(merged.ValidateGeometry(out string? mirrorErr), $"Mirrored mesh invalid: {mirrorErr}");
    }

    // =============================================================================================
    //  Fixtures
    // =============================================================================================

    private static DecorThemePack BuildSampleCathedralPack() => new()
    {
        Id = "cathedral",
        DisplayName = "Cathedral",
        Version = 1,
        Category = DecorThemeCategory.Gothic,
        AssetSource = DecorAssetSource.ShippedAndCc0,
        Description = "Gothic stone church with pointed arches, stained glass, and moss weathering.",
        Tags = new[] { "gothic", "church", "stone", "candle" },
        GameplayKeep = DecorGameplayKeepDefaults.Default,
        Materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>
        {
            [SurfaceRole.WallMain] = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.WallMain,
                BaseTexture = "textures/stein1x/stone_wall01",
                BaseGrade = new DecorColorGrade(new Vector3(0.95f, 0.90f, 0.82f), 4f, 0.92f, 1.06f, 1.0f),
                TexScale = 1f,
                OverlayLayers = new[]
                {
                    new DecorMaterialLayerSpec
                    {
                        Texture = "textures/terrain01x/dirt01",
                        Channel = WeatheringChannel.Dirt,
                        BlendMode = VmapBlend.Vertex,
                        Strength = 0.65f,
                        Contrast = 1.25f,
                        Scale = 1.5f,
                        HeightMin = 0f,
                        HeightMax = 48f,
                        Grade = new DecorColorGrade(new Vector3(0.75f, 0.68f, 0.60f), 0f, 0.85f, 1.1f, 0.9f),
                    },
                    new DecorMaterialLayerSpec
                    {
                        Texture = "textures/terrain01x/moss01",
                        Channel = WeatheringChannel.Moss,
                        BlendMode = VmapBlend.Vertex,
                        Strength = 0.45f,
                        Contrast = 1.4f,
                        Scale = 1.2f,
                        HeightMin = 0f,
                        HeightMax = 160f,
                        Grade = new DecorColorGrade(new Vector3(0.70f, 0.95f, 0.65f), -6f, 1.15f, 1.05f, 0.95f),
                    },
                },
            },
            [SurfaceRole.Floor] = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.Floor,
                BaseTexture = "textures/phillipk2x/floor_stone01",
                TexScale = 1.25f,
                OverlayLayers = new[]
                {
                    new DecorMaterialLayerSpec
                    {
                        Texture = "textures/terrain01x/grime01",
                        Channel = WeatheringChannel.Wear,
                        Strength = 0.4f,
                        Contrast = 1.1f,
                        Scale = 2f,
                    },
                },
            },
            [SurfaceRole.Trim] = new DecorRoleMaterialSpec
            {
                Role = SurfaceRole.Trim,
                BaseTexture = "textures/stein1x/trim01",
            },
        },
        Variants = new[]
        {
            new DecorVariantSpec
            {
                Id = "sanctified",
                DisplayName = "Sanctified",
                GlobalGrade = new DecorColorGrade(new Vector3(1.0f, 0.95f, 0.87f), 0f, 1.05f, 1.05f, 1.0f),
                DirtBias = 0.4f,
                WearBias = 0.25f,
                GreeneryBias = 0.1f,
                LightWarmth = 0.75f,
                Brightness = 1.05f,
                SunColor = new Vector3(1.0f, 0.9f, 0.72f),
                SunDirection = new Vector3(0.78f, -0.12f, 0.42f),
                AmbientColor = new Vector3(0.10f, 0.085f, 0.07f),
                FogColor = new Vector3(0.10f, 0.075f, 0.05f),
                FogDensity = 0.0005f,
                SkyId = "dusk_gold",
            },
            new DecorVariantSpec
            {
                Id = "ruined",
                DisplayName = "Ruined",
                GlobalGrade = new DecorColorGrade(new Vector3(0.84f, 0.90f, 0.96f), -8f, 0.82f, 1.08f, 0.92f),
                DirtBias = 1.6f,
                WearBias = 1.8f,
                GreeneryBias = 2.1f,
                LightWarmth = -0.35f,
                Brightness = 0.9f,
                SunColor = new Vector3(0.60f, 0.72f, 0.95f),
                SunDirection = new Vector3(0.5f, 0.2f, 0.75f),
                AmbientColor = new Vector3(0.06f, 0.08f, 0.11f),
                FogColor = new Vector3(0.05f, 0.07f, 0.10f),
                FogDensity = 0.0008f,
                SkyId = "overcast",
                MaterialOverrides = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>
                {
                    [SurfaceRole.Floor] = new DecorRoleMaterialSpec
                    {
                        Role = SurfaceRole.Floor,
                        BaseTexture = "textures/terrain01x/moss_flagstone",
                        TexScale = 1f,
                    },
                },
            },
        },
        KitRules = new[]
        {
            new DecorKitRule
            {
                RuleId = "wall_skirting",
                Kind = DecorKitRuleKind.Sweep,
                TargetClass = DecorTargetClass.WallFoot,
                ProfileOrModuleId = "skirting_bevel",
                MaterialRole = SurfaceRole.Trim,
                SecondaryRole = SurfaceRole.WallLower,
                ReliefDepth = 6f,
                Width = 8f,
                Height = 18f,
                MinSpan = 32f,
                ScaleDial = DecorDialKind.Detail,
                DialSensitivity = 1f,
                PlainReason = "Runs beveled stone skirting along wall bases to ground the room.",
            },
            new DecorKitRule
            {
                RuleId = "door_pointed_arch",
                Kind = DecorKitRuleKind.Module,
                TargetClass = DecorTargetClass.Doorway,
                ProfileOrModuleId = "pointed_arch",
                MaterialRole = SurfaceRole.DoorFrame,
                SecondaryRole = SurfaceRole.Arch,
                ReliefDepth = 8f,
                Width = 18f,
                Height = 24f,
                MinSpan = 48f,
                MaxSpan = 256f,
                ScaleDial = DecorDialKind.Detail,
                DialSensitivity = 1f,
                PlainReason = "Frames recognized doorways with a Gothic pointed arch without narrowing clearance.",
            },
            new DecorKitRule
            {
                RuleId = "pillar_torches",
                Kind = DecorKitRuleKind.LightFixture,
                TargetClass = DecorTargetClass.Pillar,
                ProfileOrModuleId = "torch_sconce",
                MaterialRole = SurfaceRole.MetalAccent,
                SecondaryRole = SurfaceRole.Detail,
                ReliefDepth = 10f,
                MinHeightAboveFloor = 120f,
                Spacing = 256f,
                ScaleDial = DecorDialKind.Detail,
                DialSensitivity = 0.8f,
                EmitsLight = true,
                LightColor = new Vector3(1.0f, 0.62f, 0.24f),
                LightIntensity = 1.4f,
                LightRadius = 320f,
                PlainReason = "Mounts iron wall torches on hall pillars facing walkways for warm gothic lighting.",
            },
            new DecorKitRule
            {
                RuleId = "upper_vines",
                Kind = DecorKitRuleKind.FoliageCluster,
                TargetClass = DecorTargetClass.WallHead,
                ProfileOrModuleId = "hanging_vines",
                MaterialRole = SurfaceRole.Detail,
                SecondaryRole = SurfaceRole.Detail,
                ReliefDepth = 8f,
                MinHeightAboveFloor = 144f,
                Spacing = 192f,
                ScaleDial = DecorDialKind.Greenery,
                DialSensitivity = 1.25f,
                SoftPiece = true,
                PlainReason = "Drapes soft hanging vines along upper walls when the Greenery dial is raised.",
            },
        },
    };
}
