using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using VortexArena.Common.Diagnostics;
using VortexArena.Formats;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Lighting;

namespace VortexArena.Decor;

/// <summary>
/// Diagnostic summary emitted by <see cref="DecorRuntimePolicy.ResolveForRuntime"/> describing whether
/// decoration applied, whether the P6 <c>baked.vcache</c> <c>"decor"</c> blob hit or missed, and any
/// non-fatal warnings (such as a missing theme pack).
/// </summary>
public sealed class DecorRuntimeResolveInfo
{
    public bool ShouldRender { get; init; }
    public bool CacheHit { get; init; }
    public bool CachePopulated { get; init; }
    public string ThemeId { get; init; } = string.Empty;
    public string VariantId { get; init; } = string.Empty;
    public string MapHash { get; init; } = string.Empty;
    public string RecipeFingerprint { get; init; } = string.Empty;
    public string ThemeContentHash { get; init; } = string.Empty;
    public string CacheRecipeHash { get; init; } = string.Empty;
    public string? Warning { get; init; }
    public double ElapsedMs { get; init; }
    public InterpretedMap? InterpretedMap { get; init; }
}

/// <summary>
/// Runtime decoration loading policy enforcing overhaul plan §15 decision <b>O5-B</b>:
/// <i>"The map decides, with no player override."</i>
///
/// <para>On normal <c>.vmap</c> boot, decoration rendering obeys the map's saved <see cref="VmapDecorState.Recipe"/>
/// strictly so every player sees the exact same arena, lighting, and silhouettes. There is deliberately no client
/// override cvar or plain-look bypass.</para>
///
/// <para>Pure Godot-free so both the game host (<c>NetGame.cs</c> P5 boot) and headless tools/tests share one
/// authoritative resolver.</para>
/// </summary>
public static class DecorRuntimePolicy
{
    /// <summary>Plan §15 decision identifier enforced by this runtime policy.</summary>
    public const string PolicyId = "O5-B";

    /// <summary>Explicit compile-time invariant: players cannot override a map's authored decoration style.</summary>
    public const bool AllowPlayerOverride = false;

    /// <summary>Canonical greybox / undecorated theme identifier.</summary>
    public const string GreyboxThemeId = "none";

    /// <summary>
    /// Decide whether <paramref name="doc"/> should render procedural decoration at runtime under decision
    /// <b>O5-B</b>. Returns <c>true</c> iff <see cref="VmapDecorState.HasActiveRecipe"/> is true and
    /// <see cref="DecorRecipeState.ThemeId"/> is not <c>"none"</c>. NEVER consults any player override.
    /// </summary>
    public static bool ShouldRenderDecoration(VmapDocument? doc)
    {
        if (doc?.Decor is null || !doc.Decor.HasActiveRecipe)
            return false;

        string themeId = doc.Decor.Recipe.ThemeId.Trim();
        return !string.Equals(themeId, GreyboxThemeId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compute a deterministic, platform-independent SHA-256 fingerprint over all recipe dials, overrides,
    /// painted masks, and persistent map-reading corrections stored in <paramref name="decor"/>.
    /// </summary>
    public static string ComputeRecipeFingerprint(VmapDecorState decor)
    {
        ArgumentNullException.ThrowIfNull(decor);

        using var hasher = new BufferedHash();
        DecorRecipeState r = decor.Recipe ?? new DecorRecipeState();

        DecorDeterministicHash.WriteString(hasher, (r.ThemeId ?? string.Empty).Trim().ToLowerInvariant());
        DecorDeterministicHash.WriteString(hasher, (r.VariantId ?? string.Empty).Trim().ToLowerInvariant());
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

        DecorRoomOverride[] sortedRooms = r.RoomOverrides
            .Where(static x => x is not null)
            .OrderBy(static x => x.RoomKey ?? string.Empty, StringComparer.Ordinal)
            .ToArray();
        DecorDeterministicHash.WriteInt(hasher, sortedRooms.Length);
        for (int i = 0; i < sortedRooms.Length; i++)
        {
            DecorRoomOverride ro = sortedRooms[i];
            DecorDeterministicHash.WriteString(hasher, ro.RoomKey ?? string.Empty);
            DecorDeterministicHash.WriteBool(hasher, ro.ThemeId is not null);
            if (ro.ThemeId is not null)
                DecorDeterministicHash.WriteString(hasher, ro.ThemeId.Trim().ToLowerInvariant());
            DecorDeterministicHash.WriteBool(hasher, ro.VariantId is not null);
            if (ro.VariantId is not null)
                DecorDeterministicHash.WriteString(hasher, ro.VariantId.Trim().ToLowerInvariant());
            DecorDeterministicHash.WriteBool(hasher, ro.Seed.HasValue);
            if (ro.Seed.HasValue)
                DecorDeterministicHash.WriteInt(hasher, ro.Seed.Value);
            WriteNullableFloat(hasher, ro.Detail);
            WriteNullableFloat(hasher, ro.Wear);
            WriteNullableFloat(hasher, ro.Clutter);
            WriteNullableFloat(hasher, ro.Greenery);
            WriteNullableFloat(hasher, ro.LightWarmth);
            WriteNullableFloat(hasher, ro.Brightness);

            string[] hidden = ro.HiddenLayers
                .Where(static s => !string.IsNullOrEmpty(s))
                .OrderBy(static s => s, StringComparer.Ordinal)
                .ToArray();
            DecorDeterministicHash.WriteInt(hasher, hidden.Length);
            for (int h = 0; h < hidden.Length; h++)
                DecorDeterministicHash.WriteString(hasher, hidden[h]);
        }

        DecorPieceOverride[] sortedPieces = r.PieceOverrides
            .Where(static x => x is not null)
            .OrderBy(static x => x.PieceId ?? string.Empty, StringComparer.Ordinal)
            .ToArray();
        DecorDeterministicHash.WriteInt(hasher, sortedPieces.Length);
        for (int i = 0; i < sortedPieces.Length; i++)
        {
            DecorPieceOverride po = sortedPieces[i];
            DecorDeterministicHash.WriteString(hasher, po.PieceId ?? string.Empty);
            DecorDeterministicHash.WriteBool(hasher, po.Pinned);
            DecorDeterministicHash.WriteBool(hasher, po.Removed);
            if (po.BecameBrushes) DecorDeterministicHash.WriteBool(hasher, true);
            DecorDeterministicHash.WriteString(hasher, po.SwapModuleOrPropId ?? string.Empty);
            DecorDeterministicHash.WriteVec3(hasher, po.NudgeOffset);
            DecorDeterministicHash.WriteFloat(hasher, po.YawOffsetDeg);
            WriteNullableFloat(hasher, po.LightIntensityOverride);
        }

        DecorDeterministicHash.WriteInt(hasher, r.PaintedMasks.Count);
        for (int i = 0; i < r.PaintedMasks.Count; i++)
        {
            DecorPaintedMaskChannel m = r.PaintedMasks[i];
            DecorDeterministicHash.WriteString(hasher, m.TargetKey ?? string.Empty);
            DecorDeterministicHash.WriteString(hasher, m.Channel ?? string.Empty);
            DecorDeterministicHash.WriteVec3(hasher, m.Center);
            DecorDeterministicHash.WriteFloat(hasher, m.Radius);
            DecorDeterministicHash.WriteFloat(hasher, m.Strength);
        }

        DecorCorrection[] sortedCorr = decor.Corrections
            .Where(static x => x is not null)
            .OrderBy(static x => x.TargetKey ?? string.Empty, StringComparer.Ordinal)
            .ToArray();
        DecorDeterministicHash.WriteInt(hasher, sortedCorr.Length);
        for (int i = 0; i < sortedCorr.Length; i++)
        {
            DecorCorrection c = sortedCorr[i];
            DecorDeterministicHash.WriteString(hasher, c.TargetKey ?? string.Empty);
            DecorDeterministicHash.WriteString(hasher, c.OverrideClass ?? string.Empty);
            DecorDeterministicHash.WriteString(hasher, c.RoomName ?? string.Empty);
            DecorDeterministicHash.WriteString(hasher, c.RoomRole ?? string.Empty);
            DecorDeterministicHash.WriteBool(hasher, c.Ignore);
        }

        DecorCacheHelper.WriteHandPlacement(hasher, r);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Compute the composite P6 <see cref="VmapBakedCache.RecipeHash"/> combining the recipe fingerprint,
    /// primary theme content hash, and any per-room override theme content hashes.
    /// </summary>
    public static string ComputeRecipeThemeHash(
        VmapDecorState decor,
        DecorThemePack theme,
        DecorThemeCatalog? catalog = null,
        string? precomputedRecipeFingerprint = null,
        string? precomputedThemeContentHash = null,
        LightingPath lighting = LightingPath.Legacy)
    {
        ArgumentNullException.ThrowIfNull(decor);
        ArgumentNullException.ThrowIfNull(theme);

        string recipeFp = string.IsNullOrEmpty(precomputedRecipeFingerprint)
            ? ComputeRecipeFingerprint(decor)
            : precomputedRecipeFingerprint;
        string themeHash = string.IsNullOrEmpty(precomputedThemeContentHash)
            ? theme.ComputeContentHash()
            : precomputedThemeContentHash;

        using var hasher = new BufferedHash();
        // Settings are already in the document hash. Version the transport
        // separately so a solver change cannot reuse an obsolete lighting mask.
        DecorDeterministicHash.WriteString(hasher, lighting == LightingPath.Legacy
            ? "decor-cache-v1" : "decor-transport-v2");
        DecorDeterministicHash.WriteString(hasher, recipeFp);
        DecorDeterministicHash.WriteString(hasher, themeHash);

        if (catalog is not null && decor.Recipe is not null && decor.Recipe.RoomOverrides.Count > 0)
        {
            DecorRoomOverride[] roomThemeOverrides = decor.Recipe.RoomOverrides
                .Where(static ro => ro is not null && !string.IsNullOrWhiteSpace(ro.ThemeId))
                .OrderBy(static ro => ro.RoomKey ?? string.Empty, StringComparer.Ordinal)
                .ToArray();

            DecorDeterministicHash.WriteInt(hasher, roomThemeOverrides.Length);
            for (int i = 0; i < roomThemeOverrides.Length; i++)
            {
                DecorRoomOverride ro = roomThemeOverrides[i];
                string ovThemeId = ro.ThemeId!.Trim();
                DecorDeterministicHash.WriteString(hasher, ro.RoomKey ?? string.Empty);
                DecorDeterministicHash.WriteString(hasher, ovThemeId.ToLowerInvariant());
                string ovHash = catalog.TryGetById(ovThemeId, out DecorThemePack ovPack)
                    ? ovPack.ComputeContentHash()
                    : string.Empty;
                DecorDeterministicHash.WriteString(hasher, ovHash);
            }
        }
        else
        {
            DecorDeterministicHash.WriteInt(hasher, 0);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Resolve runtime decoration for <paramref name="doc"/> under policy <b>O5-B</b>:
    /// <list type="number">
    ///   <item>Checks <see cref="ShouldRenderDecoration"/> (returns <c>null</c> for greybox/<c>none</c>/undecorated maps).</item>
    ///   <item>Resolves <see cref="DecorThemePack"/> from <paramref name="catalog"/> (missing themes warn gracefully and return <c>null</c>).</item>
    ///   <item>Checks P6 <see cref="VmapBakedCache.DecorBlob"/> via <see cref="DecorCacheCodec"/> matching
    ///         <c>(mapHash, recipeFingerprint, themeContentHash)</c>.</item>
    ///   <item>On cache miss, runs deterministic <see cref="MapInterpreter.Interpret"/> + <see cref="DecorSolver.Solve"/>
    ///         (which enforces <see cref="DecorFairnessChecker"/>) and optionally populates <c>DecorBlob</c>.</item>
    /// </list>
    /// </summary>
    public static DecorSolution? ResolveForRuntime(
        VmapDocument doc,
        DecorThemeCatalog catalog,
        VmapBakedCache? bakedCache = null,
        string? cacheDir = null,
        string? mapKey = null,
        bool populateCache = true,
        DecorFairnessSettings? fairnessSettings = null,
        Action<string>? warn = null)
        => ResolveForRuntime(doc, catalog, out _, bakedCache, cacheDir, mapKey, populateCache, fairnessSettings, warn);

    /// <summary>
    /// Same as <see cref="ResolveForRuntime(VmapDocument, DecorThemeCatalog, VmapBakedCache?, string?, string?, bool, DecorFairnessSettings?, Action{string}?)"/>,
    /// returning structured <paramref name="info"/> diagnostics (cache hit/miss, hashes, warnings, timing).
    /// The game can supply the hash it computed before collision assigned runtime submodel names.
    /// <paramref name="beforeSolving"/> runs when nothing stored fits, before the document is read as a whole.
    /// </summary>
    public static DecorSolution? ResolveForRuntime(
        VmapDocument doc,
        DecorThemeCatalog catalog,
        out DecorRuntimeResolveInfo info,
        VmapBakedCache? bakedCache = null,
        string? cacheDir = null,
        string? mapKey = null,
        bool populateCache = true,
        DecorFairnessSettings? fairnessSettings = null,
        Action<string>? warn = null,
        string? documentHashBeforeCollision = null,
        Action? beforeSolving = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(catalog);

        var sw = Stopwatch.StartNew(); // capture-audit: elapsed time for the decoration report
        string mapLabel = !string.IsNullOrWhiteSpace(mapKey)
            ? mapKey.Trim()
            : (!string.IsNullOrWhiteSpace(doc.Manifest?.Name) ? doc.Manifest.Name : "<unnamed>");

        // 1. O5-B gate: map recipe decides, zero player override.
        if (!ShouldRenderDecoration(doc))
        {
            sw.Stop();
            info = new DecorRuntimeResolveInfo
            {
                ShouldRender = false,
                CacheHit = false,
                CachePopulated = false,
                ThemeId = doc.Decor?.Recipe?.ThemeId?.Trim() ?? string.Empty,
                VariantId = doc.Decor?.Recipe?.VariantId?.Trim() ?? string.Empty,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
            return null;
        }

        DecorRecipeState recipe = doc.Decor.Recipe;
        string requestedThemeId = recipe.ThemeId.Trim();

        // 2. Resolve theme pack gracefully.
        if (!catalog.TryGetById(requestedThemeId, out DecorThemePack theme))
        {
            string missingWarning =
                $"[DecorRuntimePolicy] Map '{mapLabel}' requests decoration theme '{requestedThemeId}', " +
                $"which is not present in the theme catalog ({catalog.Packs.Count} theme(s) loaded). " +
                "Rendering undecorated map geometry.";
            EmitWarning(missingWarning, warn);
            sw.Stop();
            info = new DecorRuntimeResolveInfo
            {
                ShouldRender = true,
                CacheHit = false,
                CachePopulated = false,
                ThemeId = requestedThemeId,
                VariantId = recipe.VariantId?.Trim() ?? string.Empty,
                Warning = missingWarning,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
            return null;
        }

        string? warning = null;
        string requestedVariant = recipe.VariantId?.Trim() ?? string.Empty;
        DecorVariantSpec? resolvedVariantSpec = theme.FindVariant(requestedVariant);
        if (resolvedVariantSpec is null)
        {
            resolvedVariantSpec = theme.DefaultVariant;
            if (!string.IsNullOrEmpty(requestedVariant))
            {
                warning =
                    $"[DecorRuntimePolicy] Map '{mapLabel}' requests unknown variant '{requestedVariant}' " +
                    $"for theme '{theme.Id}'; falling back to default variant '{resolvedVariantSpec?.Id ?? string.Empty}'.";
                EmitWarning(warning, warn);
            }
        }
        string expectedVariantId = resolvedVariantSpec?.Id ?? string.Empty;

        // 3. Compute exact P6 cache keys: (mapHash, recipeFingerprint, themeContentHash).
        string mapHash = documentHashBeforeCollision ?? VmapBuildCache.ComputeDocumentHash(doc);
        string recipeFp = ComputeRecipeFingerprint(doc.Decor);
        string themeHash = theme.ComputeContentHash();
        string cacheRecipeHash = ComputeRecipeThemeHash(doc.Decor, theme, catalog, recipeFp, themeHash, MapLighting.Read(doc).Path);
        bool requireCompositeHash = MapLighting.Read(doc).Path != LightingPath.Legacy || recipe.RoomOverrides.Any(static ro => ro is not null && !string.IsNullOrWhiteSpace(ro.ThemeId));

        // 4. Fast P6 VmapBakedCache.DecorBlob lookup (in-memory first, then on-disk baked.vcache).
        if (bakedCache is not null
            && TryReadValidatedCachedSolution(
                bakedCache, mapHash, cacheRecipeHash, theme.Id, expectedVariantId, recipe.Seed, themeHash,
                requireCompositeHash, out DecorSolution? memHit, out _))
        {
            sw.Stop();
            info = new DecorRuntimeResolveInfo
            {
                ShouldRender = true,
                CacheHit = true,
                CachePopulated = false,
                ThemeId = theme.Id,
                VariantId = memHit.VariantId,
                MapHash = mapHash,
                RecipeFingerprint = recipeFp,
                ThemeContentHash = themeHash,
                CacheRecipeHash = cacheRecipeHash,
                Warning = warning,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
            return memHit;
        }

        VmapBakedCache? diskBaked = null;
        if (!string.IsNullOrWhiteSpace(cacheDir)
            && VmapBuildCache.TryLoadBaked(cacheDir, mapHash, expectedRecipeHash: null, out diskBaked, out _))
        {
            if (TryReadValidatedCachedSolution(
                diskBaked, mapHash, cacheRecipeHash, theme.Id, expectedVariantId, recipe.Seed, themeHash,
                requireCompositeHash, out DecorSolution? diskHit, out _))
            {
                bool mirrored = false;
                if (populateCache && bakedCache is not null)
                {
                    UpdateMemoryCache(bakedCache, diskHit, mapHash, cacheRecipeHash);
                    if (diskBaked.TryGetBlob(DecorRadiance.Blob, out byte[]? diskRad))
                        bakedCache.SetBlob(DecorRadiance.Blob, diskRad, diskBaked.GetBlobVersion(DecorRadiance.Blob));
                    mirrored = true;
                }

                sw.Stop();
                info = new DecorRuntimeResolveInfo
                {
                    ShouldRender = true,
                    CacheHit = true,
                    CachePopulated = mirrored,
                    ThemeId = theme.Id,
                    VariantId = diskHit.VariantId,
                    MapHash = mapHash,
                    RecipeFingerprint = recipeFp,
                    ThemeContentHash = themeHash,
                    CacheRecipeHash = cacheRecipeHash,
                    Warning = warning,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                };
                return diskHit;
            }
        }

        // 5. Cache miss -> deterministic interpret + solve (with D14 fairness remediation).
        beforeSolving?.Invoke();
        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        DecorSolution solved = DecorSolver.Solve(
            doc,
            interpreted,
            theme,
            recipeOverride: null,
            fields: null,
            themeCatalog: catalog,
            fairnessSettings: fairnessSettings);

        bool populated = false;
        if (populateCache)
        {
            var lighting = MapLighting.Read(doc);
            bool bakeRadiance = lighting.Path == LightingPath.Enhanced
                && lighting.Quality > 0
                && !doc.Decor.Recipe.KeepCustomLights;
            byte[]? bakedRadianceBytes = null;
            int bakedRadianceVersion = 0;

            if (bakedCache is not null)
            {
                try
                {
                    UpdateMemoryCache(bakedCache, solved, mapHash, cacheRecipeHash);
                    if (bakeRadiance)
                    {
                        DecorRadiance.Bake(bakedCache, DecorSkinBatcher.Build(doc, solved.Surfaces).ToArray(), solved, lighting.Quality);
                        if (bakedCache.TryGetBlob(DecorRadiance.Blob, out byte[]? radBytes))
                        {
                            bakedRadianceBytes = radBytes;
                            bakedRadianceVersion = bakedCache.GetBlobVersion(DecorRadiance.Blob);
                        }
                    }
                    populated = true;
                }
                catch (IOException ex)
                {
                    // An oversized result is still playable. Leave any previous cache with its old key.
                    string saveWarn = $"[DecorRuntimePolicy] Could not cache decoration: {ex.Message}";
                    warning = warning is null ? saveWarn : warning + " " + saveWarn;
                    EmitWarning(saveWarn, warn);
                }
            }

            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                try
                {
                    VmapBakedCache toSave = BuildUpdatedBakedCache(diskBaked, mapHash, cacheRecipeHash, solved);
                    if (bakeRadiance)
                    {
                        if (bakedRadianceBytes is not null)
                            toSave.SetBlob(DecorRadiance.Blob, bakedRadianceBytes, bakedRadianceVersion);
                        else
                            DecorRadiance.Bake(toSave, DecorSkinBatcher.Build(doc, solved.Surfaces).ToArray(), solved, lighting.Quality);
                    }
                    VmapBuildCache.SaveBaked(cacheDir, mapHash, toSave);
                    populated = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    string saveWarn = $"[DecorRuntimePolicy] Could not write P6 decor cache to '{cacheDir}': {ex.Message}";
                    warning = warning is null ? saveWarn : warning + " " + saveWarn;
                    EmitWarning(saveWarn, warn);
                }
            }
        }

        sw.Stop();
        info = new DecorRuntimeResolveInfo
        {
            ShouldRender = true,
            CacheHit = false,
            CachePopulated = populated,
            ThemeId = theme.Id,
            VariantId = solved.VariantId,
            MapHash = mapHash,
            RecipeFingerprint = recipeFp,
            ThemeContentHash = themeHash,
            CacheRecipeHash = cacheRecipeHash,
            Warning = warning,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            InterpretedMap = interpreted,
        };
        return solved;
    }

    private static void UpdateMemoryCache(VmapBakedCache cache, DecorSolution solution, string hash, string recipe)
    {
        // Encode before changing the previous good entry. Never re-label lightmaps
        // or occluders from a different document with a fresh decoration hash.
        byte[] bytes = DecorCacheCodec.Encode(solution);
        if (cache.DocumentHash != hash)
        {
            cache.Blobs.Clear();
            cache.BlobVersions.Clear();
        }
        cache.Blobs.Remove(DecorRadiance.Blob);
        cache.BlobVersions.Remove(DecorRadiance.Blob);
        cache.SetBlob(VmapBakedCache.DecorBlob, bytes, DecorCacheCodec.FormatVersion);
        cache.DocumentHash = hash;
        cache.RecipeHash = recipe;
    }

    internal static VmapBakedCache BuildUpdatedBakedCache(
        VmapBakedCache? existingSameDoc,
        string mapHash,
        string cacheRecipeHash,
        DecorSolution solution)
    {
        var baked = new VmapBakedCache
        {
            DocumentHash = mapHash,
            RecipeHash = cacheRecipeHash,
        };

        if (existingSameDoc is not null && string.Equals(existingSameDoc.DocumentHash, mapHash, StringComparison.Ordinal))
        {
            foreach (KeyValuePair<string, byte[]> kv in existingSameDoc.Blobs)
            {
                if (kv.Key is VmapBakedCache.DecorBlob or DecorRadiance.Blob)
                    continue;
                baked.SetBlob(kv.Key, kv.Value, existingSameDoc.GetBlobVersion(kv.Key));
            }
        }

        DecorCacheCodec.WriteToBakedCache(baked, solution);
        return baked;
    }

    /// <summary>
    /// Store <paramref name="solution"/> (and <see cref="DecorRadiance.Blob"/> when Enhanced reflections apply)
    /// into <paramref name="cache"/> under the canonical document and recipe-theme keys so runtime
    /// <see cref="ResolveForRuntime"/> hits both blobs immediately. Preserves unrelated same-document blobs
    /// such as lightmaps and occluders.
    /// </summary>
    public static bool TryPopulateBakedCache(
        VmapBakedCache cache,
        VmapDocument doc,
        DecorThemeCatalog catalog,
        DecorSolution solution,
        string documentHash,
        DecorRadiance? precomputedRadiance = null,
        IReadOnlyList<DecorSkinBatch>? skins = null,
        Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentException.ThrowIfNullOrEmpty(documentHash);

        var lighting = MapLighting.Read(doc);
        if (lighting.Path == LightingPath.Q3Map2 || !ShouldRenderDecoration(doc))
            return false;

        DecorRecipeState recipe = doc.Decor.Recipe;
        string requestedThemeId = recipe.ThemeId.Trim();
        if (!catalog.TryGetById(requestedThemeId, out DecorThemePack theme))
            return false;

        DecorVariantSpec? resolvedVariantSpec = theme.FindVariant(recipe.VariantId?.Trim() ?? string.Empty) ?? theme.DefaultVariant;
        string expectedVariantId = resolvedVariantSpec?.Id ?? string.Empty;
        string themeHash = theme.ComputeContentHash();

        if (!string.Equals(solution.ThemeId, theme.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(solution.VariantId, expectedVariantId, StringComparison.OrdinalIgnoreCase)
            || solution.Seed != recipe.Seed
            || !string.Equals(solution.ThemeContentHash, themeHash, StringComparison.Ordinal))
        {
            return false;
        }

        string recipeFp = ComputeRecipeFingerprint(doc.Decor);
        string cacheRecipeHash = ComputeRecipeThemeHash(doc.Decor, theme, catalog, recipeFp, themeHash, lighting.Path);
        try
        {
            UpdateMemoryCache(cache, solution, documentHash, cacheRecipeHash);
        }
        catch (IOException ex)
        {
            EmitWarning($"[DecorRuntimePolicy] Could not encode decoration cache: {ex.Message}", warn);
            return false;
        }

        if (lighting.Path == LightingPath.Enhanced && lighting.Quality > 0 && !recipe.KeepCustomLights)
        {
            if (precomputedRadiance is not null)
                DecorRadiance.Write(cache, precomputedRadiance, solution, lighting.Quality);
            else
                DecorRadiance.Bake(cache, skins ?? DecorSkinBatcher.Build(doc, solution.Surfaces).ToArray(), solution, lighting.Quality);
        }
        return true;
    }

    private static bool TryReadValidatedCachedSolution(
        VmapBakedCache cache,
        string expectedMapHash,
        string expectedCacheRecipeHash,
        string expectedThemeId,
        string expectedVariantId,
        int expectedSeed,
        string expectedThemeContentHash,
        bool requireCompositeHash,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? rejectReason)
    {
        solution = null;

        if (!string.Equals(cache.DocumentHash, expectedMapHash, StringComparison.Ordinal))
        {
            rejectReason = "DocumentHash mismatch.";
            return false;
        }

        bool recipeHashMatches = string.Equals(cache.RecipeHash, expectedCacheRecipeHash, StringComparison.Ordinal)
            || (!requireCompositeHash && string.Equals(cache.RecipeHash, expectedThemeContentHash, StringComparison.Ordinal));
        if (!recipeHashMatches)
        {
            rejectReason = "RecipeHash mismatch.";
            return false;
        }

        if (!DecorCacheCodec.TryReadFromBakedCache(cache, out DecorSolution? decoded, out string? decodeError))
        {
            rejectReason = decodeError ?? "DecorBlob decode failed.";
            return false;
        }

        if (!string.Equals(decoded.ThemeId, expectedThemeId, StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "Cached ThemeId mismatch.";
            return false;
        }
        if (!string.Equals(decoded.VariantId, expectedVariantId, StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "Cached VariantId mismatch.";
            return false;
        }
        if (decoded.Seed != expectedSeed)
        {
            rejectReason = "Cached Seed mismatch.";
            return false;
        }
        if (!string.Equals(decoded.ThemeContentHash, expectedThemeContentHash, StringComparison.Ordinal))
        {
            rejectReason = "Cached ThemeContentHash mismatch.";
            return false;
        }

        solution = decoded;
        rejectReason = null;
        return true;
    }

    private static void WriteNullableFloat(BufferedHash hasher, float? value)
    {
        DecorDeterministicHash.WriteBool(hasher, value.HasValue);
        if (value.HasValue)
            DecorDeterministicHash.WriteFloat(hasher, value.Value);
    }

    private static void EmitWarning(string message, Action<string>? warn)
    {
        if (warn is not null)
            warn(message);
        else
            Log.Warn(message);
    }
}

/// <summary>
/// Options controlling a headless procedural decoration run via <see cref="DecorHeadlessRunner"/>
/// (shared by <c>./vx decorate</c> and unit tests).
/// </summary>
public sealed class DecorHeadlessOptions
{
    public string? InputPath { get; set; }
    public string? StyleId { get; set; }
    public string? VariantId { get; set; }
    public int? Seed { get; set; }
    public float? Detail { get; set; }
    public float? Wear { get; set; }
    public float? Clutter { get; set; }
    public float? Greenery { get; set; }
    public float? LightWarmth { get; set; }
    public float? Brightness { get; set; }
    public DecorDistrictMode? Districts { get; set; }
    public float? TeamColours { get; set; }
    public bool? KeepItems { get; set; }
    public bool? KeepCustomTextures { get; set; }
    public bool? KeepCustomLights { get; set; }
    public string? Lighting { get; set; }
    public bool BakeMaterialsToFaces { get; set; }
    public bool BakeOccluders { get; set; } = true;
    public bool WriteBakedCache { get; set; }
    public string? BakedCacheDir { get; set; }
    public string? DataRoot { get; set; }
    public string? ThemesDir { get; set; }
    public string? UserThemesDir { get; set; }
    public string? OutPath { get; set; }
    public bool InPlace { get; set; }
    public bool ListStyles { get; set; }
    public DecorFairnessSettings? FairnessSettings { get; set; }
}

/// <summary>
/// Structured outcome returned by <see cref="DecorHeadlessRunner.Run"/> for both CLI presentation and unit testing.
/// </summary>
public sealed class DecorHeadlessResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public bool IsListStyles { get; init; }

    public IReadOnlyList<DecorThemePack> Styles { get; init; } = Array.Empty<DecorThemePack>();
    public IReadOnlyList<DecorThemeLoadError> CatalogLoadErrors { get; init; } = Array.Empty<DecorThemeLoadError>();

    public string InputPath { get; init; } = string.Empty;
    public string InputKind { get; init; } = string.Empty;
    public string MapName { get; init; } = string.Empty;
    public string ThemeId { get; init; } = string.Empty;
    public string ThemeDisplayName { get; init; } = string.Empty;
    public string VariantId { get; init; } = string.Empty;
    public int Seed { get; init; }

    public int RoomCount { get; init; }
    public int SurfaceCount { get; init; }
    public int FeatureCount { get; init; }
    public int SolvedSurfaceCount { get; init; }
    public int PieceCount { get; init; }
    public int LightCount { get; init; }
    public int OrphanedOverrideCount { get; init; }
    public int BakedFaceCount { get; init; }
    public int BakedBlendMapCount { get; init; }
    public int OccluderVertexCount { get; init; }
    public int OccluderTriangleCount { get; init; }

    public bool FairnessPassed { get; init; }
    public int FairnessRemediatedCount { get; init; }
    public int FairnessDroppedCount { get; init; }
    public string FairnessSummary { get; init; } = string.Empty;

    public string DocumentHash { get; init; } = string.Empty;
    public string InterpretedMapFingerprint { get; init; } = string.Empty;
    public string RecipeFingerprint { get; init; } = string.Empty;
    public string ThemeContentHash { get; init; } = string.Empty;
    public string SolutionFingerprint { get; init; } = string.Empty;
    public double ElapsedMs { get; init; }

    public string? WrittenVmapPath { get; init; }
    public string? WrittenBakedCachePath { get; init; }
    public IReadOnlyList<string> WrittenFiles { get; init; } = Array.Empty<string>();

    public VmapDocument? Document { get; init; }
    public InterpretedMap? InterpretedMap { get; init; }
    public DecorSolution? Solution { get; init; }
}

/// <summary>
/// Reusable headless decoration pipeline shared by <c>./vx decorate</c> (backlog D20) and xUnit tests.
/// Loads <c>.vmap</c> (text or legacy package), <c>.bsp</c> (<see cref="BspToVmap"/>), or <c>.map</c>
/// (<see cref="MapSourceReader"/>), updates <see cref="VmapDecorState.Recipe"/>, runs
/// <see cref="MapInterpreter"/> -&gt; <see cref="DecorSolver"/> -&gt; <see cref="DecorFairnessChecker"/>,
/// optionally bakes materials onto brush faces, atomically writes the output <c>.vmap</c>, and optionally
/// writes a P6 <c>baked.vcache</c> carrying the deterministic <see cref="VmapBakedCache.DecorBlob"/>.
/// </summary>
public static class DecorHeadlessRunner
{
    private static readonly byte[] IbspMagic = "IBSP"u8.ToArray();

    /// <summary>Run the headless decoration pipeline (or <c>--list-styles</c>) using <paramref name="options"/>.</summary>
    public static DecorHeadlessResult Run(DecorHeadlessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var sw = Stopwatch.StartNew(); // capture-audit: elapsed time for the headless report
        var warnings = new List<string>();

        // Resolve theme directories and load catalog.
        if (!TryResolveThemesDir(options.ThemesDir, out string resolvedThemesDir, out string? themesErr))
        {
            sw.Stop();
            return Fail(exitCode: 1, errorMessage: themesErr!, elapsedMs: sw.Elapsed.TotalMilliseconds, warnings: warnings);
        }

        DecorThemeCatalog catalog = LoadCatalog(resolvedThemesDir, options.UserThemesDir);
        for (int i = 0; i < catalog.LoadErrors.Count; i++)
            warnings.Add($"Theme load error ({catalog.LoadErrors[i].SourcePath}): {catalog.LoadErrors[i].Reason}");

        // --list-styles mode does not require an input map.
        if (options.ListStyles)
        {
            sw.Stop();
            return new DecorHeadlessResult
            {
                Success = true,
                ExitCode = 0,
                IsListStyles = true,
                Styles = catalog.Packs,
                CatalogLoadErrors = catalog.LoadErrors,
                Warnings = warnings,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
        }

        // Validate input/output flags.
        if (string.IsNullOrWhiteSpace(options.InputPath))
        {
            sw.Stop();
            return Fail(2, "Missing input map path (<map.vmap|map.bsp|map.map>).", sw.Elapsed.TotalMilliseconds, warnings);
        }

        if (options.InPlace && !string.IsNullOrWhiteSpace(options.OutPath))
        {
            sw.Stop();
            return Fail(2, "Cannot combine --in-place with --out <path>.", sw.Elapsed.TotalMilliseconds, warnings);
        }

        if (!ValidateDials(options, out string? dialErr))
        {
            sw.Stop();
            return Fail(2, dialErr!, sw.Elapsed.TotalMilliseconds, warnings);
        }

        // Load input map (.vmap, .bsp, or .map).
        VmapDocument doc;
        string inputKind;
        try
        {
            doc = LoadDocument(options.InputPath, out inputKind, warnings,
                dataRoot: options.DataRoot);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or AssetParseException or InvalidDataException)
        {
            sw.Stop();
            return Fail(1, $"Failed to load '{options.InputPath}': {ex.Message}", sw.Elapsed.TotalMilliseconds, warnings);
        }

        string? effectiveOutPath = null;
        if (!string.IsNullOrWhiteSpace(options.OutPath))
        {
            effectiveOutPath = options.OutPath.Trim();
        }
        else if (options.InPlace)
        {
            if (!string.Equals(inputKind, "vmap", StringComparison.Ordinal) || Directory.Exists(options.InputPath))
            {
                sw.Stop();
                return Fail(
                    2,
                    $"--in-place is only supported for single-file .vmap inputs (got {inputKind} at '{options.InputPath}'). Pass --out <path.vmap> instead.",
                    sw.Elapsed.TotalMilliseconds,
                    warnings);
            }
            effectiveOutPath = options.InputPath;
        }

        // Resolve requested style id (CLI --style wins; otherwise preserve map's existing recipe theme).
        string previousThemeId = doc.Decor.Recipe.ThemeId?.Trim() ?? string.Empty;
        string styleId = !string.IsNullOrWhiteSpace(options.StyleId)
            ? options.StyleId.Trim()
            : previousThemeId;

        if (string.IsNullOrWhiteSpace(styleId))
        {
            sw.Stop();
            return Fail(
                2,
                "No --style specified and input map has no existing decoration recipe. Use --list-styles to see available styles.",
                sw.Elapsed.TotalMilliseconds,
                warnings);
        }

        if (!catalog.TryGetById(styleId, out DecorThemePack theme))
        {
            string available = catalog.Packs.Count > 0
                ? string.Join(", ", catalog.Packs.Select(static p => p.Id))
                : "(none loaded)";
            sw.Stop();
            return Fail(
                1,
                $"Unknown decoration style '{styleId}'. Available styles: {available}",
                sw.Elapsed.TotalMilliseconds,
                warnings);
        }

        // Resolve variant id (fail cleanly on explicit invalid variant).
        string resolvedVariantId;
        if (!string.IsNullOrWhiteSpace(options.VariantId))
        {
            DecorVariantSpec? requested = theme.FindVariant(options.VariantId.Trim());
            if (requested is null)
            {
                string validVariants = theme.Variants.Count > 0
                    ? string.Join(", ", theme.Variants.Select(static v => v.Id))
                    : "(none)";
                sw.Stop();
                return Fail(
                    1,
                    $"Unknown variant '{options.VariantId.Trim()}' for style '{theme.Id}'. Valid variants: {validVariants}",
                    sw.Elapsed.TotalMilliseconds,
                    warnings);
            }
            resolvedVariantId = requested.Id;
        }
        else if (string.Equals(previousThemeId, theme.Id, StringComparison.OrdinalIgnoreCase)
                 && !string.IsNullOrWhiteSpace(doc.Decor.Recipe.VariantId)
                 && theme.FindVariant(doc.Decor.Recipe.VariantId) is { } existingVariant)
        {
            resolvedVariantId = existingVariant.Id;
        }
        else
        {
            resolvedVariantId = theme.DefaultVariant?.Id ?? string.Empty;
        }

        if (options.Lighting is { } lighting)
        {
            if (!MapLighting.TryParse(lighting, out _) || doc.Worldspawn() is not { } world)
                return Fail(2, $"Expected worldspawn and --lighting {MapLighting.Usage}", sw.Elapsed.TotalMilliseconds, warnings);
            world.Fields[MapLighting.Key] = lighting;
        }

        if (MapLighting.Read(doc).Path == LightingPath.Q3Map2)
            return Fail(2, "Generated decoration requires --lighting enhanced or legacy.", sw.Elapsed.TotalMilliseconds, warnings);

        // Update doc.Decor.Recipe deterministically.
        DecorRecipeState recipe = doc.Decor.Recipe;
        recipe.ThemeId = theme.Id;
        recipe.VariantId = resolvedVariantId;
        if (options.Seed.HasValue)
            recipe.Seed = options.Seed.Value;
        if (options.Detail.HasValue)
            recipe.Detail = options.Detail.Value;
        if (options.Wear.HasValue)
            recipe.Wear = options.Wear.Value;
        if (options.Clutter.HasValue)
            recipe.Clutter = options.Clutter.Value;
        if (options.Greenery.HasValue)
            recipe.Greenery = options.Greenery.Value;
        if (options.LightWarmth.HasValue)
            recipe.LightWarmth = options.LightWarmth.Value;
        if (options.Brightness.HasValue)
            recipe.Brightness = Math.Clamp(options.Brightness.Value, 0.1f, 2.5f);
        if (options.Districts is { } districts)
            recipe.Districts = districts;
        if (options.TeamColours is { } teamColours)
            recipe.TeamColours = Math.Clamp(teamColours, 0f, 1f);
        if (options.KeepItems.HasValue)
            recipe.KeepItems = options.KeepItems.Value;
        if (options.KeepCustomTextures.HasValue)
            recipe.KeepCustomTextures = options.KeepCustomTextures.Value;
        if (options.KeepCustomLights.HasValue)
            recipe.KeepCustomLights = options.KeepCustomLights.Value;
        doc.Decor.BumpDecorVersion();

        // Run MapInterpreter -> DecorSolver (which automatically runs DecorFairnessChecker).
        InterpretedMap interpreted = MapInterpreter.Interpret(doc);
        DecorSolution solution = DecorSolver.Solve(
            doc,
            interpreted,
            theme,
            recipeOverride: null,
            fields: null,
            themeCatalog: catalog,
            fairnessSettings: options.FairnessSettings);

        // Optional face-material bake before computing final docHash & writing outputs so baked.vcache matches disk .vmap.
        int bakedFaceCount = 0;
        int bakedBlendMapCount = 0;
        if (options.BakeMaterialsToFaces)
        {
            BakeDecorMaterialsOp bakeOp = DecorFreezeOps.BuildBakeMaterialsToMapOp(doc, solution);
            bakeOp.Apply(doc);
            bakedFaceCount = bakeOp.BakedFaceCount;
            bakedBlendMapCount = bakeOp.BakedBlendMapCount;
        }

        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        string recipeFp = DecorRuntimePolicy.ComputeRecipeFingerprint(doc.Decor);
        string themeHash = theme.ComputeContentHash();
        string cacheRecipeHash = DecorRuntimePolicy.ComputeRecipeThemeHash(doc.Decor, theme, catalog, recipeFp, themeHash, MapLighting.Read(doc).Path);

        var writtenFiles = new List<string>(2);
        string? writtenVmapPath = null;
        string? writtenBakedCachePath = null;
        int occluderVertexCount = 0;
        int occluderTriangleCount = 0;

        try
        {
            if (!string.IsNullOrEmpty(effectiveOutPath))
            {
                VmapPackage.Write(doc, effectiveOutPath);
                writtenVmapPath = effectiveOutPath;
                writtenFiles.Add(effectiveOutPath);
            }

            bool writeCache = options.WriteBakedCache || !string.IsNullOrWhiteSpace(options.BakedCacheDir);
            if (writeCache)
            {
                string cacheDir = !string.IsNullOrWhiteSpace(options.BakedCacheDir)
                    ? options.BakedCacheDir.Trim()
                    : VmapBuildCache.CacheDirFor(effectiveOutPath ?? options.InputPath);

                VmapBuildCache.TryLoadBaked(cacheDir, docHash, expectedRecipeHash: null, out VmapBakedCache? existingBaked, out _);
                VmapBakedCache updatedBaked = DecorRuntimePolicy.BuildUpdatedBakedCache(existingBaked, docHash, cacheRecipeHash, solution);
                if (options.BakeOccluders)
                {
                    VmapOccluderBakeResult occ = VmapOccluderBaker.Bake(doc);
                    if (!occ.IsEmpty)
                    {
                        updatedBaked.Blobs[VmapBakedCache.OccludersBlob] = occ.EncodeBlob();
                        updatedBaked.BlobVersions[VmapBakedCache.OccludersBlob] = VmapBuildCache.OccluderBlobVersion;
                        occluderVertexCount = occ.VertexCount;
                        occluderTriangleCount = occ.TriangleCount;
                    }
                    else
                    {
                        updatedBaked.Blobs.Remove(VmapBakedCache.OccludersBlob);
                        updatedBaked.BlobVersions.Remove(VmapBakedCache.OccludersBlob);
                    }
                }
                // The explicit offline bake has the document, recipe and CPU
                // atlas. Avoid synthesizing every reflection ray on each launch.
                var settings = MapLighting.Read(doc);
                if (settings.Path == LightingPath.Enhanced && settings.Quality > 0 && !doc.Decor.Recipe.KeepCustomLights)
                    DecorRadiance.Bake(updatedBaked, DecorSkinBatcher.Build(doc, solution.Surfaces).ToArray(), solution, settings.Quality);
                VmapBuildCache.SaveBaked(cacheDir, docHash, updatedBaked);

                writtenBakedCachePath = VmapBuildCache.BakedPath(cacheDir);
                writtenFiles.Add(writtenBakedCachePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sw.Stop();
            return Fail(1, $"Failed to write output: {ex.Message}", sw.Elapsed.TotalMilliseconds, warnings);
        }

        bool fairnessPassed = solution.Fairness.Passed;
        if (!fairnessPassed)
        {
            warnings.Add($"Fairness check reported unresolved warning(s): {solution.Fairness.SummaryBadge}");
        }

        sw.Stop();
        string mapName = !string.IsNullOrWhiteSpace(doc.Manifest?.Name)
            ? doc.Manifest.Name
            : Path.GetFileNameWithoutExtension(options.InputPath);

        return new DecorHeadlessResult
        {
            Success = fairnessPassed,
            ExitCode = fairnessPassed ? 0 : 3,
            ErrorMessage = fairnessPassed ? null : $"Fairness check failed: {solution.Fairness.SummaryBadge}",
            Warnings = warnings,
            IsListStyles = false,
            Styles = catalog.Packs,
            CatalogLoadErrors = catalog.LoadErrors,
            InputPath = options.InputPath,
            InputKind = inputKind,
            MapName = mapName,
            ThemeId = theme.Id,
            ThemeDisplayName = theme.DisplayName,
            VariantId = solution.VariantId,
            Seed = solution.Seed,
            RoomCount = interpreted.Rooms.Count,
            SurfaceCount = interpreted.Surfaces.Count,
            FeatureCount = interpreted.Features.Count,
            SolvedSurfaceCount = solution.Surfaces.Count,
            PieceCount = solution.Pieces.Count,
            LightCount = solution.Lights.Count,
            OrphanedOverrideCount = solution.OrphanedOverrides.Count,
            BakedFaceCount = bakedFaceCount,
            BakedBlendMapCount = bakedBlendMapCount,
            OccluderVertexCount = occluderVertexCount,
            OccluderTriangleCount = occluderTriangleCount,
            FairnessPassed = fairnessPassed,
            FairnessRemediatedCount = solution.Fairness.RemediatedCount,
            FairnessDroppedCount = solution.Fairness.DroppedCount,
            FairnessSummary = solution.Fairness.SummaryBadge,
            DocumentHash = docHash,
            InterpretedMapFingerprint = solution.InterpretedMapFingerprint,
            RecipeFingerprint = recipeFp,
            ThemeContentHash = themeHash,
            SolutionFingerprint = solution.SolutionFingerprint,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            WrittenVmapPath = writtenVmapPath,
            WrittenBakedCachePath = writtenBakedCachePath,
            WrittenFiles = writtenFiles,
            Document = doc,
            InterpretedMap = interpreted,
            Solution = solution,
        };
    }

    /// <summary>Load a <see cref="DecorThemeCatalog"/> from shipped and optional user theme directories.</summary>
    public static DecorThemeCatalog LoadCatalog(string? themesDir, string? userThemesDir = null)
    {
        var dirs = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(themesDir))
            dirs.Add(themesDir.Trim());
        if (!string.IsNullOrWhiteSpace(userThemesDir))
            dirs.Add(userThemesDir.Trim());
        return dirs.Count > 0 ? DecorThemeCatalog.LoadFromDirectories(dirs) : DecorThemeCatalog.Empty;
    }

    /// <summary>
    /// Load a <see cref="VmapDocument"/> from a <c>.vmap</c> (text file or legacy package directory/zip),
    /// compiled <c>.bsp</c> (<see cref="BspToVmap"/>), or NetRadiant <c>.map</c> (<see cref="MapSourceReader"/>).
    /// </summary>
    public static VmapDocument LoadDocument(string inputPath, out string inputKind, IList<string>? warnings = null,
        bool preserveCompilerSource = false, string? dataRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPath);

        if (Directory.Exists(inputPath))
        {
            inputKind = "vmap";
            return VmapPackage.Read(inputPath);
        }

        if (!File.Exists(inputPath))
            throw new FileNotFoundException($"Input map file not found: '{inputPath}'.", inputPath);

        string ext = Path.GetExtension(inputPath);
        string mapName = Path.GetFileNameWithoutExtension(inputPath);

        if (string.Equals(ext, ".vmap", StringComparison.OrdinalIgnoreCase))
        {
            inputKind = "vmap";
            return VmapPackage.Read(inputPath);
        }

        if (string.Equals(ext, ".bsp", StringComparison.OrdinalIgnoreCase))
        {
            inputKind = "bsp";
            byte[] bytes = File.ReadAllBytes(inputPath);
            BspData bsp = BspReader.Read(bytes);
            return BspToVmap.Import(bsp, mapName: mapName, sourcePath: InGamePath(mapName), sourceHash: VmapPackage.HashBytes(bytes));
        }

        if (string.Equals(ext, ".map", StringComparison.OrdinalIgnoreCase))
        {
            inputKind = "map";
            string text = File.ReadAllText(inputPath, Encoding.UTF8);
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            using var files = new VortexArena.Formats.Vfs.VirtualFileSystem();
            MapTextureSizes? sizes = dataRoot != null && files.MountContentRoot(dataRoot)
                ? new MapTextureSizes(files, warnings: warnings) : null;
            return MapSourceReader.Read(
                text,
                mapName: mapName,
                sourcePath: inputPath,
                sourceHash: VmapPackage.HashBytes(utf8),
                textureSize: sizes == null ? null : sizes.Resolve,
                warnings: warnings,
                preserveCompilerSource: preserveCompilerSource);
        }

        // Extension-agnostic content sniff fallback.
        byte[] sniffBytes = File.ReadAllBytes(inputPath);
        if (VmapText.LooksLikeVmapText(sniffBytes)
            || (sniffBytes.Length >= 2 && sniffBytes[0] == (byte)'P' && sniffBytes[1] == (byte)'K'))
        {
            inputKind = "vmap";
            return VmapPackage.Read(sniffBytes);
        }

        if (sniffBytes.Length >= IbspMagic.Length && sniffBytes.AsSpan(0, IbspMagic.Length).SequenceEqual(IbspMagic))
        {
            inputKind = "bsp";
            BspData bsp = BspReader.Read(sniffBytes);
            return BspToVmap.Import(bsp, mapName: mapName, sourcePath: InGamePath(mapName), sourceHash: VmapPackage.HashBytes(sniffBytes));
        }

        throw new AssetParseException(
            $"Unsupported map format for '{inputPath}' (expected .vmap, .bsp, or .map).");
    }

    // Where the game finds a compiled map. The path on this disk would mean nothing to the players of the new one.
    private static string InGamePath(string mapName) => $"maps/{mapName}.bsp";

    private static bool TryResolveThemesDir(string? explicitThemesDir, out string resolved, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(explicitThemesDir))
        {
            string trimmed = explicitThemesDir.Trim();
            if (!Directory.Exists(trimmed))
            {
                resolved = string.Empty;
                error = $"Themes directory not found: '{trimmed}'.";
                return false;
            }
            resolved = trimmed;
            error = null;
            return true;
        }

        foreach (string probeStart in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(probeStart))
                continue;
            var dir = new DirectoryInfo(probeStart);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "data", "decor", "themes");
                if (Directory.Exists(candidate))
                {
                    resolved = candidate;
                    error = null;
                    return true;
                }
                dir = dir.Parent;
            }
        }

        resolved = string.Empty;
        error = "Could not locate shipped themes directory ('data/decor/themes'). Pass --themes-dir <dir>.";
        return false;
    }

    private static bool ValidateDials(DecorHeadlessOptions options, out string? error)
    {
        if (!ValidateUnitDial("detail", options.Detail, 0f, 1f, out error)) return false;
        if (!ValidateUnitDial("wear", options.Wear, 0f, 1f, out error)) return false;
        if (!ValidateUnitDial("clutter", options.Clutter, 0f, 1f, out error)) return false;
        if (!ValidateUnitDial("greenery", options.Greenery, 0f, 1f, out error)) return false;
        if (!ValidateUnitDial("warmth", options.LightWarmth, -1f, 1f, out error)) return false;
        if (!ValidateUnitDial("brightness", options.Brightness, 0f, 2.5f, out error)) return false;
        if (!ValidateUnitDial("team-colours", options.TeamColours, 0f, 1f, out error)) return false;
        return true;
    }

    private static bool ValidateUnitDial(string name, float? value, float min, float max, out string? error)
    {
        if (!value.HasValue)
        {
            error = null;
            return true;
        }
        float v = value.Value;
        if (!float.IsFinite(v) || v < min || v > max)
        {
            error = $"Invalid --{name} value '{v}' (expected a finite number between {min} and {max}).";
            return false;
        }
        error = null;
        return true;
    }

    private static DecorHeadlessResult Fail(int exitCode, string errorMessage, double elapsedMs, IReadOnlyList<string> warnings)
        => new()
        {
            Success = false,
            ExitCode = exitCode,
            ErrorMessage = errorMessage,
            Warnings = warnings,
            ElapsedMs = elapsedMs,
        };
}
