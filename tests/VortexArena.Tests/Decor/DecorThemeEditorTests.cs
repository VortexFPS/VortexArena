using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Unit tests for the Godot-free Style Editor session &amp; mutation model (backlog D21):
/// cloning real shipped <c>.vtheme</c> packs (<c>cathedral</c> and <c>installation</c>), blank template
/// creation, metadata/variant/colour-grade/weathering-overgrowth/kit-rule mutations, fairness relief
/// clamping, live validation diagnostics, draft undo/redo + coalescing, and atomic save + reload via
/// <see cref="DecorThemeCatalog"/>.
/// </summary>
public sealed class DecorThemeEditorTests
{
    private static readonly Regex SanitizedIdPattern = new("^[a-z0-9_]+$", RegexOptions.Compiled);

    private static string ShippedThemesDir
    {
        get
        {
            Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
            return Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");
        }
    }

    private static DecorThemePack LoadShippedPack(string id)
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);
        Assert.True(catalog.TryGetById(id, out DecorThemePack pack), $"Expected shipped theme '{id}'.");
        return pack;
    }

    [Theory]
    [InlineData("cathedral", "My Gothic Cathedral!! v2", "my_gothic_cathedral_v2")]
    [InlineData("installation", "  Neon-Installation / Mk.3  ", "neon_installation_mk_3")]
    public void CloneFrom_RealShippedTheme_ProducesSanitizedDeepCustomCopy(
        string shippedId,
        string requestedId,
        string expectedSanitizedId)
    {
        DecorThemePack source = LoadShippedPack(shippedId);
        string sourceHashBefore = source.ComputeContentHash();

        DecorThemeEditorSession session = DecorThemeEditorSession.CloneFrom(source, requestedId, "Custom Test Style");

        Assert.Equal(expectedSanitizedId, session.Draft.Id);
        Assert.Matches(SanitizedIdPattern, session.Draft.Id);
        Assert.Equal("Custom Test Style", session.Draft.DisplayName);
        Assert.Equal(DecorAssetSource.Custom, session.Draft.AssetSource);
        Assert.Equal(shippedId, session.SourceThemeId);
        Assert.True(session.IsValidToSave);
        Assert.Empty(session.ValidationErrors);
        Assert.Empty(session.ValidationWarnings);
        Assert.True(session.IsDirty);
        Assert.Equal(source.Materials.Count, session.Draft.Materials.Count);
        Assert.Equal(source.Variants.Count, session.Draft.Variants.Count);
        Assert.Equal(source.KitRules.Count, session.Draft.KitRules.Count);
        Assert.True(session.Draft.GameplayKeep.KeepCollision);

        // Mutating draft must never mutate the original source pack.
        session.SetMetadata(displayName: "Mutated Draft Name", description: "Changed description");
        session.SetVariantColorGrade(0, new DecorColorGrade(new Vector3(1.2f, 0.9f, 0.8f), 15f, 1.15f, 1.05f, 0.95f));
        Assert.Equal(sourceHashBefore, source.ComputeContentHash());
        Assert.NotEqual(source.DisplayName, session.Draft.DisplayName);
    }

    [Fact]
    public void WaterColour_SurvivesCloningAndSavingAndIsChecked()
    {
        DecorThemePack source = LoadShippedPack("sun_temple");
        Assert.NotEqual(new DecorWaterSpec(), source.Water);
        DecorThemePack copy = DecorThemeEditorSession.CloneFrom(source, "copy", "Copy").Draft;
        Assert.Equal(source.Water, copy.Water);
        Assert.Equal(source.Water, DecorThemeParser.Parse(DecorThemeParser.Serialize(copy)).Water);

        string text = System.Text.RegularExpressions.Regex.Replace(DecorThemeParser.Serialize(copy), @"clarity [\d.]+", "clarity 40");
        Assert.Contains(DecorThemeValidator.Validate(DecorThemeParser.Parse(text)).Diagnostics, d => d.Code == "INVALID_WATER_CLARITY");
    }

    [Fact]
    public void CreateBlank_HasAll17RolesAndDefaultVariantAndPassesValidationCleanly()
    {
        DecorThemeEditorSession session = DecorThemeEditorSession.CreateBlank("My Blank!! Theme", "My Blank Theme");

        Assert.Equal("my_blank_theme", session.Draft.Id);
        Assert.Matches(SanitizedIdPattern, session.Draft.Id);
        Assert.Equal("My Blank Theme", session.Draft.DisplayName);
        Assert.Equal(DecorAssetSource.Custom, session.Draft.AssetSource);
        Assert.Equal(Enum.GetValues<SurfaceRole>().Length, session.Draft.Materials.Count);
        Assert.Single(session.Draft.Variants);
        Assert.True(session.IsValidToSave);
        Assert.Empty(session.ValidationErrors);
        Assert.Empty(session.ValidationWarnings);

        // Round-trips cleanly through parser.
        string text = session.SerializeDraft();
        DecorThemePack parsed = DecorThemeParser.Parse(text);
        Assert.Equal(session.Draft.ComputeContentHash(), parsed.ComputeContentHash());
    }

    [Fact]
    public void VariantMutations_AddDuplicateRenameDeleteAndGradeBiasLightingSkyFog()
    {
        DecorThemePack cathedral = LoadShippedPack("cathedral");
        DecorThemeEditorSession session = DecorThemeEditorSession.CloneFrom(cathedral, "cathedral_remix", "Cathedral Remix");

        int initialVariants = session.Draft.Variants.Count;
        Assert.True(initialVariants >= 3);

        // Add variant
        int addedIdx = session.AddVariant("Blood Moon!", "Blood Moon");
        Assert.Equal(initialVariants, addedIdx);
        Assert.Equal("blood_moon", session.Draft.Variants[addedIdx].Id);
        Assert.Equal("Blood Moon", session.Draft.Variants[addedIdx].DisplayName);

        // Duplicate variant (ensures unique ID & clones overrides)
        int dupIdx = session.DuplicateVariant(0);
        Assert.Equal(1, dupIdx);
        Assert.NotEqual(session.Draft.Variants[0].Id, session.Draft.Variants[dupIdx].Id);
        Assert.Equal(session.Draft.Variants[0].MaterialOverrides.Count, session.Draft.Variants[dupIdx].MaterialOverrides.Count);

        // Rename variant
        session.RenameVariant(dupIdx, "Twilight Nave", "Twilight Nave");
        Assert.Equal("twilight_nave", session.Draft.Variants[dupIdx].Id);
        Assert.Equal("Twilight Nave", session.Draft.Variants[dupIdx].DisplayName);

        // Colour grade + weathering biases + lighting + sky + fog
        var customGrade = new DecorColorGrade(new Vector3(0.88f, 0.94f, 1.12f), -12f, 1.2f, 1.14f, 0.92f);
        session.SetVariantColorGrade(dupIdx, customGrade);
        session.UpdateVariantSettings(
            dupIdx,
            dirtBias: 1.45f,
            wearBias: 1.3f,
            greeneryBias: 2.1f,
            lightWarmth: -0.35f,
            brightness: 1.15f,
            sunColor: new Vector3(0.75f, 0.85f, 1.2f),
            sunDirection: new Vector3(0.3f, 0.4f, 0.86f),
            ambientColor: new Vector3(0.14f, 0.16f, 0.22f),
            fogColor: new Vector3(0.12f, 0.15f, 0.24f),
            fogDensity: 0.008f,
            skyId: "textures/skies/purple_nebulae");

        DecorVariantSpec v = session.Draft.Variants[dupIdx];
        Assert.Equal(customGrade, v.GlobalGrade);
        Assert.Equal(1.45f, v.DirtBias);
        Assert.Equal(1.3f, v.WearBias);
        Assert.Equal(2.1f, v.GreeneryBias);
        Assert.Equal(-0.35f, v.LightWarmth);
        Assert.Equal(1.15f, v.Brightness);
        Assert.Equal(new Vector3(0.75f, 0.85f, 1.2f), v.SunColor);
        Assert.Equal(new Vector3(0.3f, 0.4f, 0.86f), v.SunDirection);
        Assert.Equal(new Vector3(0.14f, 0.16f, 0.22f), v.AmbientColor);
        Assert.Equal(new Vector3(0.12f, 0.15f, 0.24f), v.FogColor);
        Assert.Equal(0.008f, v.FogDensity);
        Assert.Equal("textures/skies/purple_nebulae", v.SkyId);
        Assert.True(session.IsValidToSave);

        // Remove down to 1 variant; deleting the final remaining variant must be refused.
        while (session.Draft.Variants.Count > 1)
            Assert.True(session.RemoveVariant(session.Draft.Variants.Count - 1));

        Assert.Single(session.Draft.Variants);
        Assert.False(session.RemoveVariant(0));
        Assert.True(session.IsValidToSave);
    }

    [Fact]
    public void SurfaceRoleAndWeatheringPlantGrowthLayers_SupportUpTo3LayersAndGrading()
    {
        DecorThemeEditorSession session = DecorThemeEditorSession.CreateBlank("mossy_test", "Mossy Test");

        var baseGrade = new DecorColorGrade(new Vector3(0.95f, 0.90f, 0.84f), 5f, 0.92f, 1.1f, 0.96f);
        session.SetRoleMaterial(
            SurfaceRole.WallMain,
            baseTexture: "textures/stein1x/wall/wall_cement01",
            texScale: 1.25f,
            baseGrade: baseGrade);

        // Add 3 weathering/plant-growth layers (Dirt, Moss, Vines); 4th must be refused.
        Assert.True(session.AddOverlayLayer(SurfaceRole.WallMain, new DecorMaterialLayerSpec
        {
            Texture = "textures/terrain01x/ground/mud01",
            Channel = WeatheringChannel.Dirt,
            BlendMode = VmapBlend.Vertex,
            Strength = 0.42f,
            Contrast = 1.3f,
            Scale = 1.5f,
            HeightMin = 0f,
            HeightMax = 64f,
            Grade = new DecorColorGrade(new Vector3(0.75f, 0.68f, 0.56f), 0f, 0.85f, 1.1f, 0.86f),
        }));
        Assert.True(session.AddOverlayLayer(SurfaceRole.WallMain, new DecorMaterialLayerSpec
        {
            Texture = "textures/stein1x/terrain/terrain_mossystone01",
            Channel = WeatheringChannel.Moss,
            BlendMode = VmapBlend.Vertex,
            Strength = 0.55f,
            Contrast = 1.4f,
            Scale = 1.3f,
            HeightMin = 0f,
            HeightMax = 144f,
            Grade = new DecorColorGrade(new Vector3(0.66f, 0.98f, 0.58f), -5f, 1.2f, 1.05f, 0.9f),
        }));
        Assert.True(session.AddOverlayLayer(SurfaceRole.WallMain, new DecorMaterialLayerSpec
        {
            Texture = "textures/stein1x/terrain/terrain_mossystone03",
            Channel = WeatheringChannel.Vines,
            BlendMode = VmapBlend.Alpha,
            Strength = 0.48f,
            Contrast = 1.5f,
            Scale = 1.2f,
            HeightMin = 96f,
            HeightMax = 256f,
            Grade = DecorColorGrade.Identity,
        }));

        // Cap at MaxOverlayLayers (3)
        Assert.False(session.AddOverlayLayer(SurfaceRole.WallMain));
        Assert.Equal(3, session.Draft.Materials[SurfaceRole.WallMain].OverlayLayers.Count);

        // Edit middle layer
        Assert.True(session.UpdateOverlayLayer(
            SurfaceRole.WallMain,
            layerIndex: 1,
            strength: 0.72f,
            contrast: 1.75f,
            heightMax: 180f));

        DecorMaterialLayerSpec editedMoss = session.Draft.Materials[SurfaceRole.WallMain].OverlayLayers[1];
        Assert.Equal(WeatheringChannel.Moss, editedMoss.Channel);
        Assert.Equal(0.72f, editedMoss.Strength);
        Assert.Equal(1.75f, editedMoss.Contrast);
        Assert.Equal(180f, editedMoss.HeightMax);

        // Move & remove
        Assert.True(session.MoveOverlayLayer(SurfaceRole.WallMain, 2, 0));
        Assert.Equal(WeatheringChannel.Vines, session.Draft.Materials[SurfaceRole.WallMain].OverlayLayers[0].Channel);
        Assert.True(session.RemoveOverlayLayer(SurfaceRole.WallMain, 0));
        Assert.Equal(2, session.Draft.Materials[SurfaceRole.WallMain].OverlayLayers.Count);
        Assert.True(session.IsValidToSave);
    }

    [Fact]
    public void KitRules_EditToggleFairnessClampAndLiveValidationDiagnostics()
    {
        DecorThemePack installation = LoadShippedPack("installation");
        DecorThemeEditorSession session = DecorThemeEditorSession.CloneFrom(
            installation, "install_custom", "Installation Custom");

        int initialRules = session.Draft.KitRules.Count;
        Assert.True(initialRules > 0);

        // Add rule -> starts valid with fairness-clamped relief and non-empty reason
        int idx = session.AddKitRule();
        Assert.Equal(initialRules, idx);
        Assert.True(session.IsValidToSave);
        Assert.Empty(session.ValidationWarnings);

        // Default fairness clamp keeps relief <= 8 below 96u, <= 24 at/above 96u
        session.UpdateKitRule(idx, kind: DecorKitRuleKind.Sweep, minHeightAboveFloor: 0f, reliefDepth: 22f, clampReliefToFairness: true);
        Assert.Equal(DecorThemeValidator.TouchReliefLimit, session.Draft.KitRules[idx].ReliefDepth);

        session.UpdateKitRule(idx, minHeightAboveFloor: 128f, reliefDepth: 40f, clampReliefToFairness: true);
        Assert.Equal(DecorThemeValidator.HighReliefLimit, session.Draft.KitRules[idx].ReliefDepth);

        // Switching Kind automatically switches ProfileOrModuleId to a valid DecorKitGeometry ID
        session.UpdateKitRule(idx, kind: DecorKitRuleKind.Module);
        Assert.True(DecorKitGeometry.IsKnownModule(session.Draft.KitRules[idx].ProfileOrModuleId));

        // Enabling EmitsLight populates valid positive light fields
        session.UpdateKitRule(idx, kind: DecorKitRuleKind.LightFixture, emitsLight: true);
        Assert.True(session.Draft.KitRules[idx].EmitsLight);
        Assert.True(session.Draft.KitRules[idx].LightIntensity > 0f);
        Assert.True(session.Draft.KitRules[idx].LightRadius > 0f);
        Assert.True(session.IsValidToSave);

        // Toggle disable & re-enable preserves prior positive density weight
        session.UpdateKitRule(idx, densityWeight: 0.75f);
        Assert.True(session.IsKitRuleEnabled(idx));
        Assert.True(session.ToggleKitRule(idx));
        Assert.False(session.IsKitRuleEnabled(idx));
        Assert.Equal(0f, session.Draft.KitRules[idx].DensityWeight);
        Assert.True(session.IsValidToSave);

        Assert.True(session.ToggleKitRule(idx));
        Assert.True(session.IsKitRuleEnabled(idx));
        Assert.Equal(0.75f, session.Draft.KitRules[idx].DensityWeight);

        // Live validation catches bad relief (touch warning, high warning, hard sanity error) & missing reason!
        session.UpdateKitRule(idx, kind: DecorKitRuleKind.Sweep, profileOrModuleId: "skirting_heavy",
            minHeightAboveFloor: 0f, reliefDepth: 16f, softPiece: false, clampReliefToFairness: false);
        Assert.Contains(session.ValidationWarnings, d => d.Code == "RELIEF_EXCEEDS_TOUCH_LIMIT");
        Assert.True(session.IsValidToSave); // Warning only

        session.UpdateKitRule(idx, minHeightAboveFloor: 128f, reliefDepth: 36f, clampReliefToFairness: false);
        Assert.Contains(session.ValidationWarnings, d => d.Code == "RELIEF_EXCEEDS_HIGH_LIMIT");

        session.UpdateKitRule(idx, reliefDepth: 80f, clampReliefToFairness: false);
        Assert.Contains(session.ValidationErrors, d => d.Code == "INVALID_RELIEF_DEPTH");
        Assert.False(session.IsValidToSave);

        // Missing plain reason triggers MISSING_REASON warning
        session.UpdateKitRule(idx, plainReason: "", clampReliefToFairness: false);
        Assert.Contains(session.ValidationWarnings, d => d.Code == "MISSING_REASON");

        // Unknown kit profile triggers UNKNOWN_KIT_ID error
        session.UpdateKitRule(idx, profileOrModuleId: "not_a_real_profile", clampReliefToFairness: false);
        Assert.Contains(session.ValidationErrors, d => d.Code == "UNKNOWN_KIT_ID");
        Assert.False(session.IsValidToSave);

        // Fix profile + reason + one-click fairness clamp restores clean validation
        session.UpdateKitRule(idx, profileOrModuleId: "cornice_stepped", plainReason: "Upper stepped cornice.", clampReliefToFairness: false);
        Assert.True(session.ClampAllKitRulesToFairness());
        Assert.Equal(DecorThemeValidator.HighReliefLimit, session.Draft.KitRules[idx].ReliefDepth);
        Assert.True(session.IsValidToSave);
        Assert.Empty(session.ValidationErrors);
        Assert.Empty(session.ValidationWarnings);

        // Duplicate & Remove
        int dupIdx = session.DuplicateKitRule(idx);
        Assert.Equal(idx + 1, dupIdx);
        Assert.NotEqual(session.Draft.KitRules[idx].RuleId, session.Draft.KitRules[dupIdx].RuleId);
        Assert.True(session.RemoveKitRule(dupIdx));
        Assert.Equal(initialRules + 1, session.Draft.KitRules.Count);
    }

    [Fact]
    public void UndoRedoAndSliderCoalescing_RestoreExactDraftSnapshotsAndFireDraftChanged()
    {
        DecorThemePack cathedral = LoadShippedPack("cathedral");
        DecorThemeEditorSession session = DecorThemeEditorSession.CloneFrom(cathedral, "cathedral_undo", "Cathedral Undo");

        int changeEvents = 0;
        session.DraftChanged += _ => changeEvents++;

        string hash0 = session.Draft.ComputeContentHash();

        // Step 1: metadata edit
        session.SetMetadata(displayName: "Step One");
        string hash1 = session.Draft.ComputeContentHash();

        // Step 2: coalesced slider drag (3 updates with same coalesceKey -> 1 undo frame)
        session.SetVariantColorGrade(0, new DecorColorGrade(new Vector3(1.1f, 1f, 1f), 0f, 1f, 1f, 1f), coalesceKey: "var.grade");
        session.SetVariantColorGrade(0, new DecorColorGrade(new Vector3(1.2f, 1f, 1f), 10f, 1f, 1f, 1f), coalesceKey: "var.grade");
        session.SetVariantColorGrade(0, new DecorColorGrade(new Vector3(1.3f, 0.9f, 0.8f), 20f, 1.2f, 1.1f, 1.05f), coalesceKey: "var.grade");
        session.CommitCoalesceGroup();
        string hash2 = session.Draft.ComputeContentHash();

        // Step 3: add kit rule
        session.AddKitRule();
        string hash3 = session.Draft.ComputeContentHash();

        Assert.Equal(3, session.UndoCount);
        Assert.Equal(0, session.RedoCount);
        Assert.Equal(5, changeEvents); // 1 meta + 3 live grade updates + 1 add rule

        // Undo step-by-step back to initial clone
        Assert.True(session.Undo());
        Assert.Equal(hash2, session.Draft.ComputeContentHash());
        Assert.True(session.Undo());
        Assert.Equal(hash1, session.Draft.ComputeContentHash());
        Assert.True(session.Undo());
        Assert.Equal(hash0, session.Draft.ComputeContentHash());
        Assert.False(session.Undo());
        Assert.Equal(3, session.RedoCount);

        // Redo forward to hash3
        Assert.True(session.Redo());
        Assert.Equal(hash1, session.Draft.ComputeContentHash());
        Assert.True(session.Redo());
        Assert.Equal(hash2, session.Draft.ComputeContentHash());
        Assert.True(session.Redo());
        Assert.Equal(hash3, session.Draft.ComputeContentHash());
        Assert.False(session.Redo());

        // New edit after Undo clears Redo stack
        Assert.True(session.Undo());
        Assert.Equal(1, session.RedoCount);
        session.SetMetadata(description: "New branch");
        Assert.Equal(0, session.RedoCount);
    }

    [Fact]
    public void SaveToDirectory_RefusesInvalidDraftAndAtomicallySavesValidDraftReloadableByCatalog()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"va_d21_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            DecorThemePack cathedral = LoadShippedPack("cathedral");
            DecorThemeEditorSession session = DecorThemeEditorSession.CloneFrom(
                cathedral, "verdigris_cathedral", "Verdigris Cathedral");

            // Make draft invalid and verify SaveToDirectory refuses without writing any file.
            session.SetMetadata(displayName: "");
            Assert.False(session.IsValidToSave);
            Assert.Contains(session.ValidationErrors, d => d.Code == "MISSING_DISPLAY_NAME");
            Assert.Throws<InvalidOperationException>(() => session.SaveToDirectory(tempDir));
            Assert.Empty(Directory.GetFiles(tempDir));
            Assert.False(session.TrySaveToDirectory(tempDir, out _, out string errMsg));
            Assert.Contains("validation error", errMsg, StringComparison.OrdinalIgnoreCase);

            // Restore valid metadata and apply rich edits across colour grade, overlays, lighting, and kit rules.
            session.Undo();
            session.SetMetadata(
                category: DecorThemeCategory.Gothic,
                description: "Verdigris stone cathedral with heavy moss and twilight lighting.",
                tags: new[] { "gothic", "verdigris", "moss", "custom" });
            session.SetVariantColorGrade(0, new DecorColorGrade(new Vector3(0.84f, 1.06f, 0.98f), -8f, 1.12f, 1.15f, 0.95f));
            session.UpdateVariantSettings(
                0,
                dirtBias: 1.25f,
                wearBias: 1.4f,
                greeneryBias: 1.9f,
                fogColor: new Vector3(0.10f, 0.16f, 0.15f),
                fogDensity: 0.006f,
                skyId: "textures/skies/distant_sunset");

            // Customize FloorTrim with a new moss overlay layer
            Assert.True(session.AddOverlayLayer(SurfaceRole.FloorTrim, new DecorMaterialLayerSpec
            {
                Texture = "textures/stein1x/terrain/terrain_mossystone02",
                Channel = WeatheringChannel.Moss,
                BlendMode = VmapBlend.Vertex,
                Strength = 0.52f,
                Contrast = 1.45f,
                Scale = 1.35f,
                HeightMin = 0f,
                HeightMax = 32f,
                Grade = new DecorColorGrade(new Vector3(0.65f, 1.02f, 0.62f), -4f, 1.15f, 1.05f, 0.92f),
            }));

            // Add a custom kit rule
            int newRuleIdx = session.AddKitRule();
            session.UpdateKitRule(
                newRuleIdx,
                ruleId: "verdigris_banner",
                kind: DecorKitRuleKind.Prop,
                targetClass: DecorTargetClass.WallBay,
                profileOrModuleId: "wall_banner",
                materialRole: SurfaceRole.Detail,
                reliefDepth: 6f,
                spacing: 256f,
                densityWeight: 0.9f,
                scaleDial: DecorDialKind.Clutter,
                dialSensitivity: 1.1f,
                softPiece: true,
                plainReason: "Custom teal-gold banner hangs across nave bays.");

            Assert.True(session.IsValidToSave);
            Assert.Empty(session.ValidationErrors);
            Assert.Empty(session.ValidationWarnings);

            string expectedSerialized = session.SerializeDraft();
            string expectedHash = session.Draft.ComputeContentHash();

            string savedPath = session.SaveToDirectory(tempDir);
            Assert.Equal(Path.Combine(tempDir, "verdigris_cathedral.vtheme"), savedPath);
            Assert.True(File.Exists(savedPath));
            Assert.False(session.IsDirty);

            // No leftover temp files from atomic write
            Assert.Single(Directory.GetFiles(tempDir));

            // Reload strictly from user dir via DecorThemeCatalog
            DecorThemeCatalog userCatalog = DecorThemeCatalog.LoadFromDirectories([tempDir]);
            Assert.Empty(userCatalog.LoadErrors);
            Assert.True(userCatalog.TryGetById("verdigris_cathedral", out DecorThemePack reloaded));
            Assert.Equal(expectedHash, reloaded.ComputeContentHash());
            Assert.Equal(expectedSerialized, DecorThemeParser.Serialize(reloaded));
            Assert.Equal(DecorAssetSource.Custom, reloaded.AssetSource);

            // Also verify layering user dir OVER shipped themes works cleanly
            DecorThemeCatalog combined = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir, tempDir]);
            Assert.Empty(combined.LoadErrors);
            Assert.Equal(42, combined.Packs.Count);
            Assert.True(combined.TryGetById("verdigris_cathedral", out DecorThemePack combinedPack));
            Assert.Equal(expectedHash, combinedPack.ComputeContentHash());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
