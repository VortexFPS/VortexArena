using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Decor;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Decor;

/// <summary>
/// Comprehensive validation suite for all 41 shipped procedural decoration <c>.vtheme</c> packs
/// under <c>data/decor/themes/</c> (backlog D18 &amp; D19, plan §15 decision O3-A):
/// catalog loading, strict validator hygiene (zero errors, zero warnings), canonical round-trip
/// serialization, material resolution across all 17 surface roles &amp; variants, real kit geometry
/// generation for every rule, provenance doc presence, and real <c>shared.pk3</c> texture + skybox
/// verification when <c>shared.pk3</c> is present on disk.
/// </summary>
public sealed class DecorThemePackCatalogTests
{
    private readonly ITestOutputHelper _output;

    public DecorThemePackCatalogTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static readonly IReadOnlyDictionary<string, string[]> ExpectedThemesAndVariants =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            // D18 — Core shipped-texture styles + Void Platforms + None/Greybox
            ["installation"] = ["pristine", "damaged", "night_shift"],
            ["foundry"] = ["working", "abandoned", "flooded"],
            ["stone_keep"] = ["garrison", "overgrown", "winter"],
            ["hive"] = ["dormant", "awake", "overrun"],
            ["void_platforms"] = ["day", "void", "nebula"],
            ["none"] = ["neutral", "high_contrast"],

            // D19 — 12 Classic Arena-FPS styles
            ["cathedral"] = ["sanctified", "ruined", "crypt"],
            ["infernal"] = ["brimstone", "obsidian", "ashen"],
            ["brassworks"] = ["brassworks", "foundry", "verdigris"],
            ["sun_temple"] = ["noon", "tomb", "eclipse"],
            ["frozen_keep"] = ["glacier", "thaw", "aurora"],
            ["neon_district"] = ["rain", "arcade", "blackout"],
            ["orbital_station"] = ["operational", "decompressed", "red_alert"],
            ["elder_runic"] = ["mire", "sanctum", "blood_moon"],
            ["jungle_ruin"] = ["canopy", "monsoon", "dusk"],
            ["undercity"] = ["drain", "toxic", "substation"],
            ["dojo"] = ["autumn", "lantern", "mist"],
            ["tideglass"] = ["lagoon", "abyss", "salvage"],
            ["canopy_lab"] = ["sprout", "orchid", "quarantine"],
            ["salt_palace"] = ["alabaster", "rose", "geode"],
            ["deco_tower"] = ["gilded", "noir", "emerald"],

            // The second twenty
            ["marble_forum"] = ["marble", "dusk", "overgrown"],
            ["dragon_court"] = ["vermilion", "moonlit", "mist"],
            ["azulejo_court"] = ["glazed", "moonlit", "worn"],
            ["longhall"] = ["firelit", "dusk", "overgrown"],
            ["adobe_pueblo"] = ["high_desert", "dusk", "moonlit"],
            ["velvet_opera"] = ["opening_night", "moonlit", "worn"],
            ["grand_library"] = ["reading_hours", "dusk", "moonlit"],
            ["cloud_monastery"] = ["above_the_clouds", "dusk", "mist"],
            ["ossuary"] = ["candlelit", "moonlit", "worn"],
            ["modernist_gallery"] = ["opening", "dusk", "starlit"],
            ["atomic_age"] = ["tomorrow", "dusk", "starlit"],
            ["sunset_arcade"] = ["golden_hour", "moonlit", "starlit"],
            ["sugarworks"] = ["freshly_glazed", "dusk", "starlit"],
            ["polar_station"] = ["midday_sun", "moonlit", "mist"],
            ["reactor_core"] = ["criticality", "moonlit", "worn"],
            ["ironclad"] = ["under_steam", "dusk", "mist"],
            ["observatory"] = ["first_light", "starlit", "dusk"],
            ["crystal_hollow"] = ["resonance", "starlit", "mist"],
            ["coral_grotto"] = ["low_tide", "moonlit", "mist"],
            ["mycelium_grove"] = ["spore_fall", "starlit", "mist"],
        };

    private static readonly SurfaceRole[] AllSurfaceRoles = Enum.GetValues<SurfaceRole>();

    private static string ShippedThemesDir
    {
        get
        {
            Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
            return Path.Combine(TestPaths.RepoRoot, "data", "decor", "themes");
        }
    }

    [Fact]
    public void ReviewCycle_UsesEveryStyleAndOneConsistentSeededRecipe()
    {
        var catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        var styles = DecorReviewSettings.Cycle(catalog);
        Assert.Equal(ExpectedThemesAndVariants.Keys.Where(id => id != "none").Order(StringComparer.Ordinal),
            styles.Select(theme => theme.Id));
        var doc = new VmapDocument();
        foreach (var theme in styles)
        {
            DecorReviewSettings.Configure(doc, theme);
            var recipe = doc.Decor.Recipe;
            Assert.Equal(theme.Id, recipe.ThemeId);
            Assert.Equal(theme.DefaultVariant!.Id, recipe.VariantId);
            Assert.True(theme.Variants.Count >= 8, $"{theme.Id} has only {theme.Variants.Count} variants");
            var panel = Assert.Single(theme.KitRules, r => r.TargetClass == DecorTargetClass.Panel);
            Assert.True(DecorKitGeometry.IsPanel(panel.ProfileOrModuleId));
            Assert.NotEqual(DecorMaterialSet.None, DecorMaterials.Select(theme, SurfaceRole.WallMain));
            Assert.NotEqual(DecorMaterialSet.None, DecorMaterials.Select(theme, SurfaceRole.Floor));
            Assert.Equal(DecorDialKind.Detail, panel.ScaleDial);
            Assert.True(panel.LightColor.Length() > .5f);
            foreach (var variant in theme.Variants)
                Assert.NotEmpty(theme.ResolveMaterial(panel.SecondaryRole, variant)!.BaseTexture);
            Assert.Equal(47, recipe.Seed);
            Assert.False(recipe.KeepCustomTextures);
            Assert.False(recipe.KeepCustomLights);
        }
    }

    [Fact]
    public void ShippedCatalog_LoadsAll41ThemesCleanlyWithExpectedVariants()
    {
        Assert.True(Directory.Exists(ShippedThemesDir), $"Expected shipped themes directory at {ShippedThemesDir}");

        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);

        Assert.True(
            catalog.LoadErrors.Count == 0,
            "Theme catalog reported load errors:\n" + string.Join("\n", catalog.LoadErrors.Select(e => $"  {e.SourcePath}: {e.Reason}")));

        Assert.Equal(41, catalog.Packs.Count);

        foreach ((string themeId, string[] expectedVariants) in ExpectedThemesAndVariants)
        {
            Assert.True(catalog.TryGetById(themeId, out DecorThemePack pack), $"Missing shipped theme '{themeId}'.");
            Assert.Equal(themeId, pack.Id);
            Assert.False(string.IsNullOrWhiteSpace(pack.DisplayName), $"Theme '{themeId}' has empty DisplayName.");
            Assert.False(string.IsNullOrWhiteSpace(pack.Description), $"Theme '{themeId}' has empty Description.");
            Assert.NotEmpty(pack.Tags);
            Assert.Equal(DecorAssetSource.ShippedOnly, pack.AssetSource);
            Assert.True(pack.GameplayKeep.KeepCollision, $"Theme '{themeId}' violates keep_collision invariant.");
            Assert.True(pack.GameplayKeep.EffectiveKeepCollision);

            string[] actualVariants = pack.Variants.Select(v => v.Id).ToArray();
            Assert.Equal(expectedVariants, actualVariants.Take(expectedVariants.Length));

            // The rest are colour schemes: the style in other paint, in every one of its districts.
            var schemes = pack.Variants.Skip(expectedVariants.Length).ToArray();
            Assert.Equal(themeId == "none" ? 0 : 5, schemes.Length);
            foreach (var scheme in schemes)
            {
                Assert.Equal(pack.Districts.Select(d => d.Id).Order(), scheme.Paint.Keys.Order());
                foreach (var (own, painted) in pack.Districts.Zip(pack.DistrictsIn(scheme)))
                {
                    Assert.NotEqual(own.Wall, painted.Wall);
                    Assert.Equal((own.Id, own.Paving, own.Motif, own.Bays), (painted.Id, painted.Paving, painted.Motif, painted.Bays));
                }
            }
        }
    }

    [Fact]
    public void ShippedCatalog_EveryPackPassesValidatorWithZeroErrorsAndZeroWarnings()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);
        Assert.Equal(41, catalog.Packs.Count);

        foreach (DecorThemePack pack in catalog.Packs)
        {
            DecorThemeValidationResult result = DecorThemeValidator.Validate(pack);

            Assert.True(
                result.Errors.Count == 0,
                $"Theme '{pack.Id}' has validation errors:\n"
                + string.Join("\n", result.Errors.Select(d => $"  [{d.Code}] {d.Path}: {d.Message}")));

            Assert.True(
                result.Warnings.Count == 0,
                $"Theme '{pack.Id}' has validation warnings:\n"
                + string.Join("\n", result.Warnings.Select(d => $"  [{d.Code}] {d.Path}: {d.Message}")));
        }
    }

    [Fact]
    public void ShippedCatalog_EveryPackRoundTripsThroughParserWithIdenticalContentHash()
    {
        string[] files = Directory.GetFiles(ShippedThemesDir, "*.vtheme", SearchOption.TopDirectoryOnly);
        Assert.Equal(41, files.Length);

        foreach (string file in files)
        {
            string diskText = File.ReadAllText(file);
            DecorThemePack parsed = DecorThemeParser.Parse(diskText);

            string serialized = DecorThemeParser.Serialize(parsed);
            DecorThemePack reparsed = DecorThemeParser.Parse(serialized);
            string reserialized = DecorThemeParser.Serialize(reparsed);

            Assert.Equal(parsed.ComputeContentHash(), reparsed.ComputeContentHash());
            Assert.Equal(serialized, reserialized);

            // Verify disk text is already normalized to canonical format (ignoring CRLF vs LF)
            Assert.Equal(serialized, diskText.Replace("\r\n", "\n"));
        }
    }

    [Fact]
    public void ShippedCatalog_EveryRoleAndVariantResolvesDistinctValidMaterials()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);

        var contentHashes = new HashSet<string>(StringComparer.Ordinal);

        foreach (DecorThemePack pack in catalog.Packs)
        {
            Assert.True(contentHashes.Add(pack.ComputeContentHash()), $"Duplicate content hash for theme '{pack.Id}'.");

            // All 17 SurfaceRoles explicitly authored
            foreach (SurfaceRole role in AllSurfaceRoles)
            {
                Assert.True(
                    pack.Materials.ContainsKey(role),
                    $"Theme '{pack.Id}' is missing base material for role '{role}'.");
            }

            var variantSignatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (DecorVariantSpec variant in pack.Variants)
            {
                var sigParts = new List<string>
                {
                    variant.GlobalGrade.ToString(),
                    variant.DirtBias.ToString("R"),
                    variant.WearBias.ToString("R"),
                    variant.GreeneryBias.ToString("R"),
                    variant.SkyId,
                    variant.SunColor.ToString(),
                    variant.AmbientColor.ToString(),
                    variant.FogColor.ToString(),
                    string.Join(",", pack.DistrictsIn(variant)),
                };

                foreach (SurfaceRole role in AllSurfaceRoles)
                {
                    DecorResolvedMaterial? resolved = pack.ResolveMaterial(role, variant);
                    Assert.NotNull(resolved);
                    Assert.False(string.IsNullOrWhiteSpace(resolved.BaseTexture));
                    Assert.True(resolved.EffectiveBaseGrade.IsFiniteAndValid);
                    Assert.InRange(resolved.EffectiveLayers.Count, 0, DecorRoleMaterialSpec.MaxOverlayLayers);

                    foreach (DecorMaterialLayerSpec layer in resolved.EffectiveLayers)
                    {
                        Assert.False(string.IsNullOrWhiteSpace(layer.Texture));
                        Assert.InRange(layer.Strength, 0f, 1f);
                        Assert.True(layer.Grade.IsFiniteAndValid);
                    }

                    sigParts.Add($"{role}:{resolved.BaseTexture}:{resolved.EffectiveBaseGrade}:{resolved.EffectiveLayers.Count}");
                }

                Assert.True(
                    variantSignatures.Add(string.Join("|", sigParts)),
                    $"Theme '{pack.Id}' variant '{variant.Id}' is visually indistinguishable from another variant.");
            }
        }
    }

    [Fact]
    public void ShippedCatalog_EveryKitRuleGeneratesValidFiniteGeometryAndCoversEntireKit()
    {
        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir]);
        Assert.Empty(catalog.LoadErrors);

        var usedSweeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Vector3[] sampleRun = [new(0f, 0f, 0f), new(128f, 0f, 0f), new(128f, 128f, 0f)];

        foreach (DecorThemePack pack in catalog.Packs)
        {
            Assert.NotEmpty(pack.KitRules);

            foreach (DecorKitRule rule in pack.KitRules)
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(rule.PlainReason),
                    $"Theme '{pack.Id}' rule '{rule.RuleId}' missing D16 PlainReason.");

                DecorResolvedMaterial? mat = pack.ResolveMaterial(rule.MaterialRole, pack.DefaultVariant);
                Assert.NotNull(mat);

                DecorMeshData mesh1;
                DecorMeshData mesh2;

                switch (rule.Kind)
                {
                    case DecorKitRuleKind.Sweep:
                    {
                        usedSweeps.Add(rule.ProfileOrModuleId);
                        float relief = MathF.Max(rule.ReliefDepth, 1f);
                        float height = MathF.Max(rule.Height, 4f);
                        mesh1 = DecorKitGeometry.GenerateSweep(
                            rule.ProfileOrModuleId, sampleRun, Vector3.UnitY, relief, height, mat.BaseTexture, mat.EffectiveBaseGrade);
                        mesh2 = DecorKitGeometry.GenerateSweep(
                            rule.ProfileOrModuleId, sampleRun, Vector3.UnitY, relief, height, mat.BaseTexture, mat.EffectiveBaseGrade);
                        break;
                    }
                    case DecorKitRuleKind.Module:
                    {
                        usedModules.Add(rule.ProfileOrModuleId);
                        // The wainscot is laid by the wall order, which gives it its section.
                        if (DecorKitGeometry.IsOrder(rule.ProfileOrModuleId)) usedSweeps.Add(DecorKitGeometry.WainscotProfile);
                        float w = MathF.Max(rule.Width, 32f);
                        float h = MathF.Max(rule.Height, 24f);
                        float relief = MathF.Max(rule.ReliefDepth, 2f);
                        var spec = new DecorModuleSpec(
                            Origin: new Vector3(64f, 64f, 0f),
                            Right: Vector3.UnitX,
                            Up: Vector3.UnitZ,
                            Normal: Vector3.UnitY,
                            Width: w,
                            Height: h,
                            Depth: 48f,
                            ReliefDepth: relief,
                            FrameWidth: Math.Clamp(w * 0.15f, 6f, 20f),
                            Seed: 1337);
                        mesh1 = DecorKitGeometry.GenerateModule(rule.ProfileOrModuleId, spec, mat.BaseTexture, mat.EffectiveBaseGrade);
                        mesh2 = DecorKitGeometry.GenerateModule(rule.ProfileOrModuleId, spec, mat.BaseTexture, mat.EffectiveBaseGrade);
                        break;
                    }
                    case DecorKitRuleKind.Prop:
                    case DecorKitRuleKind.LightFixture:
                    case DecorKitRuleKind.FoliageCluster:
                    {
                        usedProps.Add(rule.ProfileOrModuleId);
                        Assert.Equal(
                            DecorKitGeometry.IsSoftProp(rule.ProfileOrModuleId),
                            rule.SoftPiece);
                        mesh1 = DecorKitGeometry.GenerateProp(
                            rule.ProfileOrModuleId,
                            new Vector3(32f, 48f, rule.MinHeightAboveFloor),
                            Vector3.UnitY,
                            Vector3.UnitZ,
                            scale: 1f,
                            seed: 42,
                            materialName: mat.BaseTexture,
                            colorGrade: mat.EffectiveBaseGrade);
                        mesh2 = DecorKitGeometry.GenerateProp(
                            rule.ProfileOrModuleId,
                            new Vector3(32f, 48f, rule.MinHeightAboveFloor),
                            Vector3.UnitY,
                            Vector3.UnitZ,
                            scale: 1f,
                            seed: 42,
                            materialName: mat.BaseTexture,
                            colorGrade: mat.EffectiveBaseGrade);
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"Unexpected rule kind '{rule.Kind}'.");
                }

                Assert.False(mesh1.IsEmpty, $"Theme '{pack.Id}' rule '{rule.RuleId}' ({rule.ProfileOrModuleId}) generated empty mesh.");
                Assert.True(
                    mesh1.ValidateGeometry(out string? err),
                    $"Theme '{pack.Id}' rule '{rule.RuleId}' ({rule.ProfileOrModuleId}) invalid geometry: {err}");
                Assert.Equal(mesh1.ComputeGeometryHash(), mesh2.ComputeGeometryHash());
            }
        }

        // Verify the 41-theme catalog exercises every single registered sweep, module, and prop in DecorKitGeometry
        Assert.Equal(DecorKitGeometry.SweepProfileIds.Count, usedSweeps.Count);
        Assert.Equal(DecorKitGeometry.ModuleIds.Count, usedModules.Count);
        Assert.Equal(DecorKitGeometry.PropIds.Count, usedProps.Count);
    }

    [Fact]
    public void ShippedCatalog_AllReferencedTexturesAndSkiesExistInSharedPk3()
    {
        string? sharedPk3 = LocateSharedPk3();
        if (sharedPk3 is null)
        {
            _output.WriteLine($"data/maps/shared.pk3 not found on disk — texture existence check skipped. {TestPaths.NoMapsReason}");
            return;
        }

        using var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(sharedPk3), $"Failed to mount {sharedPk3}");

        // Parse all sky shaders from shared.pk3
        var shaders = new Dictionary<string, ShaderDef>(StringComparer.OrdinalIgnoreCase);
        foreach (string shaderFile in vfs.Find("scripts/", "shader"))
        {
            string? text = vfs.ReadText(shaderFile);
            if (text is null)
                continue;
            foreach ((string name, ShaderDef def) in Q3ShaderParser.Parse(text))
                shaders[name] = def;
        }

        // Build available texture lookup set from all DDS texture entries in shared.pk3
        var availableTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string vpath in vfs.Find("dds/textures/", "dds"))
        {
            // "dds/textures/foo/bar.dds" -> "textures/foo/bar"
            string normalized = vpath["dds/".Length..^".dds".Length];
            availableTextures.Add(normalized);
        }
        Assert.NotEmpty(availableTextures);

        DecorThemeCatalog catalog = DecorThemeCatalog.LoadFromDirectories([ShippedThemesDir], availableTextures);
        Assert.Empty(catalog.LoadErrors);
        Assert.Equal(41, catalog.Packs.Count);

        var missingTextures = new List<string>();
        var brokenSkies = new List<string>();
        int texturesChecked = 0;
        int skiesChecked = 0;

        foreach (DecorThemeEntry entry in catalog.Entries)
        {
            DecorThemePack pack = entry.Pack;

            // DecorThemeValidator must emit ZERO warnings (including ZERO MISSING_TEXTURE warnings!)
            Assert.True(
                entry.Validation.Warnings.Count == 0,
                $"Theme '{pack.Id}' reported warnings against shared.pk3:\n"
                + string.Join("\n", entry.Validation.Warnings.Select(w => $"  [{w.Code}] {w.Path}: {w.Message}")));

            void CheckRoleSpec(string context, DecorRoleMaterialSpec spec)
            {
                texturesChecked++;
                if (vfs.ResolveImage(spec.BaseTexture) is null)
                    missingTextures.Add($"{pack.Id} {context}.base_texture -> '{spec.BaseTexture}'");

                for (int i = 0; i < spec.OverlayLayers.Count; i++)
                {
                    texturesChecked++;
                    string layerTex = spec.OverlayLayers[i].Texture;
                    if (vfs.ResolveImage(layerTex) is null)
                        missingTextures.Add($"{pack.Id} {context}.layer[{i}] -> '{layerTex}'");
                }
            }

            foreach ((SurfaceRole role, DecorRoleMaterialSpec spec) in pack.Materials)
                CheckRoleSpec($"materials.{role}", spec);

            foreach (DecorVariantSpec variant in pack.Variants)
            {
                foreach ((SurfaceRole role, DecorRoleMaterialSpec spec) in variant.MaterialOverrides)
                    CheckRoleSpec($"variant.{variant.Id}.overrides.{role}", spec);

                if (string.IsNullOrEmpty(variant.SkyId))
                    continue;

                skiesChecked++;

                // 1. Preview / diffuse image must resolve via VFS
                if (vfs.ResolveImage(variant.SkyId) is null)
                    brokenSkies.Add($"{pack.Id}.{variant.Id}: sky image '{variant.SkyId}' did not resolve via VFS");

                // 2. Sky shader must exist with IsSky == true and a valid skyParms farbox
                if (!shaders.TryGetValue(variant.SkyId, out ShaderDef? skyDef) || !skyDef.IsSky)
                {
                    brokenSkies.Add($"{pack.Id}.{variant.Id}: sky shader '{variant.SkyId}' not found or not flagged IsSky");
                    continue;
                }

                string? farBox = skyDef.SkyParms?.FarBox;
                if (string.IsNullOrWhiteSpace(farBox) || farBox == "-")
                {
                    brokenSkies.Add($"{pack.Id}.{variant.Id}: sky shader '{variant.SkyId}' has no skyParms farbox");
                    continue;
                }

                // 3. All 6 skybox faces must resolve through SkyboxPaths
                bool anyConventionComplete = false;
                foreach (IReadOnlyList<string> convention in SkyboxPaths.Suffixes)
                {
                    bool allSix = true;
                    foreach (string suf in convention)
                    {
                        bool faceFound = false;
                        foreach (string candidate in SkyboxPaths.FaceCandidates(farBox, suf))
                        {
                            if (vfs.ResolveImage(candidate) is not null)
                            {
                                faceFound = true;
                                break;
                            }
                        }
                        if (!faceFound)
                        {
                            allSix = false;
                            break;
                        }
                    }
                    if (allSix)
                    {
                        anyConventionComplete = true;
                        break;
                    }
                }

                if (!anyConventionComplete)
                    brokenSkies.Add($"{pack.Id}.{variant.Id}: sky farbox '{farBox}' is missing one or more 6-side skybox faces");
            }
        }

        Assert.True(
            missingTextures.Count == 0,
            "Broken texture references in shipped .vtheme packs:\n" + string.Join("\n", missingTextures));

        Assert.True(
            brokenSkies.Count == 0,
            "Broken skybox references in shipped .vtheme packs:\n" + string.Join("\n", brokenSkies));

        Assert.True(texturesChecked >= 21 * 17, $"Expected at least {21 * 17} texture checks, ran {texturesChecked}.");
        Assert.True(skiesChecked >= 50, $"Expected at least 50 variant sky checks, ran {skiesChecked}.");
        _output.WriteLine($"Verified {texturesChecked} texture references and {skiesChecked} 6-face skyboxes across all 41 packs against {sharedPk3}.");
    }

    [Fact]
    public void ProvenanceDoc_ExistsAndDocumentsAll41ThemesAndCc0OverridePath()
    {
        string docPath = Path.Combine(TestPaths.RepoRoot, "data", "licenses", "decor-themes.txt");
        Assert.True(File.Exists(docPath), $"Missing provenance doc at {docPath}");

        string text = File.ReadAllText(docPath);
        Assert.Contains("shared.pk3", text);
        Assert.Contains("decor/themes/", text);
        Assert.Contains("textures/decor_cc0/", text);
        Assert.Contains("ShippedAndCc0", text);
        Assert.Contains("O3-A", text);

        foreach (string themeId in ExpectedThemesAndVariants.Keys)
            Assert.Contains(themeId, text);
    }

    /// <summary>
    /// Locate <c>data/maps/shared.pk3</c> in the current checkout (<see cref="TestPaths.Data"/>) or,
    /// when running inside a git worktree whose maps live in the main checkout, resolve the main checkout
    /// cleanly via the worktree's <c>.git</c> pointer without hardcoding any machine path.
    /// </summary>
    private static string? LocateSharedPk3()
    {
        if (TestPaths.HasData)
        {
            string local = Path.Combine(TestPaths.Data, "maps", "shared.pk3");
            if (File.Exists(local))
                return local;
        }

        if (TestPaths.RepoRoot != TestPaths.Unresolved)
        {
            string dotGit = Path.Combine(TestPaths.RepoRoot, ".git");
            if (File.Exists(dotGit))
            {
                string line = File.ReadAllText(dotGit).Trim();
                const string prefix = "gitdir:";
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string gitDir = line[prefix.Length..].Trim();
                    if (!Path.IsPathRooted(gitDir))
                        gitDir = Path.GetFullPath(Path.Combine(TestPaths.RepoRoot, gitDir));

                    string commonDirFile = Path.Combine(gitDir, "commondir");
                    string commonGitDir = File.Exists(commonDirFile)
                        ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonDirFile).Trim()))
                        : Path.GetFullPath(Path.Combine(gitDir, "..", ".."));

                    string? mainRepo = Path.GetDirectoryName(commonGitDir);
                    if (!string.IsNullOrEmpty(mainRepo))
                    {
                        string mainShared = Path.Combine(mainRepo, "data", "maps", "shared.pk3");
                        if (File.Exists(mainShared))
                            return mainShared;
                    }
                }
            }
        }

        return null;
    }
}
