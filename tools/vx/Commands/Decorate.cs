using System.Globalization;
using System.Text.Json;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;

namespace Vx.Commands;

/// <summary>
/// <c>vx decorate</c> — headless procedural map decoration CLI (backlog D20, overhaul plan §11, §12, §15 O5-B).
///
/// <para>Thin CLI wrapper over <see cref="DecorHeadlessRunner"/>: parses command-line options, lists all shipped
/// <c>.vtheme</c> styles (<c>--list-styles</c>), or runs <c>MapInterpreter</c> -&gt; <c>DecorSolver</c> -&gt;
/// <c>DecorFairnessChecker</c> on a <c>.vmap</c>, <c>.bsp</c>, or <c>.map</c> file, updating the map's saved
/// decoration recipe and optionally baking materials or writing a P6 <c>baked.vcache</c>.</para>
/// </summary>
internal static class Decorate
{
    private const int JsonSchemaVersion = 1;

    internal static int Run(string[] args, bool json)
    {
        if (args.Length == 0 || args.Any(static a => a is "--help" or "-h"))
        {
            PrintUsage();
            return 0;
        }

        if (args[0] is "--audit-maps" or "--profile-pairs")
            return DecorAudit.Run(args, json);

        if (!TryParseArgs(args, out DecorHeadlessOptions options, out string? parseError))
        {
            if (json)
            {
                EmitJsonError(parseError!, exitCode: 2);
            }
            else
            {
                Console.Error.WriteLine($"vx decorate: {parseError}");
                Console.Error.WriteLine("Run `./vx decorate --help` for usage.");
            }
            return 2;
        }

        options.DataRoot = Path.Combine(Env.RepoRoot, "data");
        if (string.IsNullOrWhiteSpace(options.ThemesDir))
        {
            string repoThemes = Path.Combine(Env.RepoRoot, "data", "decor", "themes");
            if (Directory.Exists(repoThemes))
                options.ThemesDir = repoThemes;
        }

        DecorHeadlessResult result = DecorHeadlessRunner.Run(options);

        if (result.IsListStyles)
        {
            if (json)
                EmitListStylesJson(result);
            else
                PrintStylesTable(result);
            return result.ExitCode;
        }

        if (!result.Success && result.Solution is null)
        {
            if (json)
                EmitJsonError(result.ErrorMessage ?? "Decoration failed.", result.ExitCode);
            else
                Console.Error.WriteLine($"vx decorate: {result.ErrorMessage}");
            return result.ExitCode;
        }

        if (json)
            EmitRunSummaryJson(result);
        else
            PrintRunSummary(result);

        return result.ExitCode;
    }

    private static bool TryParseArgs(string[] args, out DecorHeadlessOptions options, out string? error)
    {
        options = new DecorHeadlessOptions();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (string.IsNullOrEmpty(raw))
                continue;

            if (!raw.StartsWith('-'))
            {
                if (!string.IsNullOrEmpty(options.InputPath))
                {
                    error = $"Unexpected positional argument '{raw}' (input map already set to '{options.InputPath}').";
                    return false;
                }
                options.InputPath = raw;
                continue;
            }

            string flag = raw;
            string? inlineVal = null;
            int eq = raw.IndexOf('=');
            if (eq > 0)
            {
                flag = raw[..eq];
                inlineVal = raw[(eq + 1)..];
            }

            switch (flag)
            {
                case "--list-styles":
                    options.ListStyles = true;
                    break;

                case "--style":
                case "--theme":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? styleVal, out error))
                        return false;
                    options.StyleId = styleVal;
                    break;

                case "--variant":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? variantVal, out error))
                        return false;
                    options.VariantId = variantVal;
                    break;

                case "--seed":
                    if (!TryConsumeInt(args, ref i, flag, inlineVal, out int seedVal, out error))
                        return false;
                    options.Seed = seedVal;
                    break;

                case "--detail":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float detailVal, out error))
                        return false;
                    options.Detail = detailVal;
                    break;

                case "--wear":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float wearVal, out error))
                        return false;
                    options.Wear = wearVal;
                    break;

                case "--clutter":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float clutterVal, out error))
                        return false;
                    options.Clutter = clutterVal;
                    break;

                case "--greenery":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float greeneryVal, out error))
                        return false;
                    options.Greenery = greeneryVal;
                    break;

                case "--warmth":
                case "--light-warmth":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float warmthVal, out error))
                        return false;
                    options.LightWarmth = warmthVal;
                    break;

                case "--brightness":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float brightVal, out error))
                        return false;
                    options.Brightness = brightVal;
                    break;

                case "--districts":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? districtsVal, out error))
                        return false;
                    if (!Enum.TryParse(districtsVal, ignoreCase: true, out DecorDistrictMode districts) || !Enum.IsDefined(districts) || int.TryParse(districtsVal, out _))
                    {
                        error = $"Unknown way to divide a map: '{districtsVal}'. Use one of {string.Join(", ", Enum.GetNames<DecorDistrictMode>()).ToLowerInvariant()}.";
                        return false;
                    }
                    options.Districts = districts;
                    break;

                case "--team-colors":
                case "--team-colours":
                    if (!TryConsumeFloat(args, ref i, flag, inlineVal, out float teamVal, out error))
                        return false;
                    options.TeamColours = teamVal;
                    break;

                case "--keep-items":
                    if (!TryConsumeOptionalBool(args, ref i, flag, inlineVal, defaultTrue: true, out bool keepItems, out error))
                        return false;
                    options.KeepItems = keepItems;
                    break;

                case "--no-keep-items":
                    options.KeepItems = false;
                    break;

                case "--keep-custom-textures":
                    if (!TryConsumeOptionalBool(args, ref i, flag, inlineVal, defaultTrue: true, out bool keepTex, out error))
                        return false;
                    options.KeepCustomTextures = keepTex;
                    break;

                case "--lighting":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? lighting, out error))
                        return false;
                    options.Lighting = lighting;
                    break;

                case "--keep-custom-lights":
                    if (!TryConsumeOptionalBool(args, ref i, flag, inlineVal, defaultTrue: true, out bool keepLights, out error))
                        return false;
                    options.KeepCustomLights = keepLights;
                    break;

                case "--out":
                case "-o":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? outVal, out error))
                        return false;
                    options.OutPath = outVal;
                    break;

                case "--in-place":
                    options.InPlace = true;
                    break;

                case "--bake-cache":
                    options.WriteBakedCache = true;
                    if (inlineVal is not null)
                    {
                        if (string.IsNullOrWhiteSpace(inlineVal))
                        {
                            error = "--bake-cache directory cannot be empty.";
                            return false;
                        }
                        options.BakedCacheDir = inlineVal;
                    }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        options.BakedCacheDir = args[++i];
                    }
                    break;

                case "--bake-materials":
                    options.BakeMaterialsToFaces = true;
                    break;

                case "--no-occluders":
                    options.BakeOccluders = false;
                    break;

                case "--themes-dir":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? themesDir, out error))
                        return false;
                    options.ThemesDir = themesDir;
                    break;

                case "--user-themes-dir":
                    if (!TryConsumeValue(args, ref i, flag, inlineVal, out string? userThemesDir, out error))
                        return false;
                    options.UserThemesDir = userThemesDir;
                    break;

                default:
                    error = $"Unknown option '{raw}'.";
                    return false;
            }
        }

        return true;
    }

    private static bool TryConsumeValue(
        string[] args, ref int index, string flag, string? inlineVal, out string? value, out string? error)
    {
        if (inlineVal is not null)
        {
            if (string.IsNullOrWhiteSpace(inlineVal))
            {
                value = null;
                error = $"Option '{flag}' requires a non-empty value.";
                return false;
            }
            value = inlineVal;
            error = null;
            return true;
        }

        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Option '{flag}' requires a value.";
            return false;
        }

        value = args[++index];
        error = null;
        return true;
    }

    private static bool TryConsumeInt(
        string[] args, ref int index, string flag, string? inlineVal, out int value, out string? error)
    {
        value = 0;
        if (!TryConsumeValue(args, ref index, flag, inlineVal, out string? raw, out error))
            return false;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = $"Invalid integer for '{flag}': '{raw}'.";
            return false;
        }
        return true;
    }

    private static bool TryConsumeFloat(
        string[] args, ref int index, string flag, string? inlineVal, out float value, out string? error)
    {
        value = 0f;
        if (!TryConsumeValue(args, ref index, flag, inlineVal, out string? raw, out error))
            return false;

        if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !float.IsFinite(value))
        {
            error = $"Invalid number for '{flag}': '{raw}'.";
            return false;
        }
        return true;
    }

    private static bool TryConsumeOptionalBool(
        string[] args, ref int index, string flag, string? inlineVal, bool defaultTrue, out bool value, out string? error)
    {
        error = null;
        if (inlineVal is not null)
            return TryParseBool(flag, inlineVal, out value, out error);

        if (index + 1 < args.Length && IsBoolLiteral(args[index + 1]))
            return TryParseBool(flag, args[++index], out value, out error);

        value = defaultTrue;
        return true;
    }

    private static bool IsBoolLiteral(string s)
        => s.Equals("true", StringComparison.OrdinalIgnoreCase)
        || s.Equals("false", StringComparison.OrdinalIgnoreCase)
        || s is "1" or "0"
        || s.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || s.Equals("no", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseBool(string flag, string raw, out bool value, out string? error)
    {
        if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1" || raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            error = null;
            return true;
        }
        if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw == "0" || raw.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            error = null;
            return true;
        }
        value = false;
        error = $"Invalid boolean for '{flag}': '{raw}' (expected true/false or 1/0).";
        return false;
    }

    private static void PrintStylesTable(DecorHeadlessResult result)
    {
        Console.WriteLine($"Available decoration styles ({result.Styles.Count}) — runtime policy {DecorRuntimePolicy.PolicyId} (map recipe decides, no player override):");
        Console.WriteLine();

        int idWidth = Math.Max(8, result.Styles.Select(static s => s.Id.Length).DefaultIfEmpty(8).Max());
        int nameWidth = Math.Max(12, result.Styles.Select(static s => s.DisplayName.Length).DefaultIfEmpty(12).Max());
        int catWidth = Math.Max(10, result.Styles.Select(static s => s.Category.ToString().Length).DefaultIfEmpty(10).Max());

        Console.WriteLine($"  {"STYLE".PadRight(idWidth)}  {"NAME".PadRight(nameWidth)}  {"CATEGORY".PadRight(catWidth)}  VARIANTS");
        Console.WriteLine($"  {new string('-', idWidth)}  {new string('-', nameWidth)}  {new string('-', catWidth)}  {new string('-', 32)}");

        foreach (DecorThemePack pack in result.Styles)
        {
            string variants = pack.Variants.Count > 0
                ? string.Join(", ", pack.Variants.Select(static v => v.Id))
                : "(default)";
            Console.WriteLine($"  {pack.Id.PadRight(idWidth)}  {pack.DisplayName.PadRight(nameWidth)}  {pack.Category.ToString().PadRight(catWidth)}  {variants}");
            if (!string.IsNullOrWhiteSpace(pack.Description))
                Console.WriteLine($"  {new string(' ', idWidth)}  {pack.Description}");
        }

        if (result.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Warnings:");
            foreach (string w in result.Warnings)
                Console.WriteLine($"  - {w}");
        }
    }

    private static void PrintRunSummary(DecorHeadlessResult r)
    {
        Console.WriteLine("Vortex Arena — Headless Procedural Decoration (D20)");
        Console.WriteLine(new string('-', 64));
        Console.WriteLine($"  {"Map",-20} {r.MapName} ({r.InputKind}: {r.InputPath})");
        Console.WriteLine($"  {"Style / Variant",-20} {r.ThemeId} ({r.ThemeDisplayName}) / {(string.IsNullOrEmpty(r.VariantId) ? "default" : r.VariantId)}");
        Console.WriteLine($"  {"Seed / Policy",-20} {r.Seed}  |  {DecorRuntimePolicy.PolicyId} (map decides, no player override)");
        Console.WriteLine($"  {"Interpreted",-20} {r.RoomCount} rooms, {r.SurfaceCount} surface runs, {r.FeatureCount} features");
        Console.WriteLine($"  {"Solved",-20} {r.SolvedSurfaceCount} surfaces, {r.PieceCount} pieces, {r.LightCount} lights ({r.OrphanedOverrideCount} orphaned)");
        if (r.BakedFaceCount > 0 || r.BakedBlendMapCount > 0)
            Console.WriteLine($"  {"Baked Materials",-20} {r.BakedFaceCount} faces, {r.BakedBlendMapCount} blend maps");
        if (r.OccluderTriangleCount > 0)
            Console.WriteLine($"  {"Baked Occluders",-20} {r.OccluderVertexCount} verts, {r.OccluderTriangleCount} tris (P4)");
        Console.WriteLine($"  {"Fairness",-20} {(r.FairnessPassed ? "PASS" : "FAIL")} ({r.FairnessSummary}; remediated={r.FairnessRemediatedCount}, dropped={r.FairnessDroppedCount})");
        Console.WriteLine($"  {"Document SHA-256",-20} {r.DocumentHash}");
        Console.WriteLine($"  {"Solution SHA-256",-20} {r.SolutionFingerprint}");
        Console.WriteLine($"  {"Elapsed",-20} {r.ElapsedMs.ToString("F1", CultureInfo.InvariantCulture)} ms");

        if (r.WrittenFiles.Count > 0)
        {
            Console.WriteLine($"  {"Written Files",-20} {r.WrittenFiles[0]}");
            for (int i = 1; i < r.WrittenFiles.Count; i++)
                Console.WriteLine($"  {"",-20} {r.WrittenFiles[i]}");
        }
        else
        {
            Console.WriteLine($"  {"Written Files",-20} (none — pass --out <path.vmap>, --in-place, or --bake-cache <dir>)");
        }

        if (r.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Warnings:");
            foreach (string w in r.Warnings)
                Console.WriteLine($"  - {w}");
        }
    }

    private static void EmitListStylesJson(DecorHeadlessResult result)
    {
        var payload = new
        {
            schema = JsonSchemaVersion,
            command = "decorate",
            action = "list-styles",
            policy = DecorRuntimePolicy.PolicyId,
            allow_player_override = DecorRuntimePolicy.AllowPlayerOverride,
            ok = result.Success,
            count = result.Styles.Count,
            elapsed_ms = Math.Round(result.ElapsedMs, 2),
            styles = result.Styles.Select(static s => new
            {
                id = s.Id,
                display_name = s.DisplayName,
                category = s.Category.ToString(),
                asset_source = s.AssetSource.ToString(),
                variants = s.Variants.Select(static v => new { id = v.Id, display_name = v.DisplayName }).ToArray(),
                description = s.Description,
                tags = s.Tags,
            }).ToArray(),
            warnings = result.Warnings,
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void EmitRunSummaryJson(DecorHeadlessResult r)
    {
        var payload = new
        {
            schema = JsonSchemaVersion,
            command = "decorate",
            action = "decorate",
            policy = DecorRuntimePolicy.PolicyId,
            allow_player_override = DecorRuntimePolicy.AllowPlayerOverride,
            ok = r.Success,
            exit_code = r.ExitCode,
            error = r.ErrorMessage,
            map = r.MapName,
            input_path = r.InputPath,
            input_kind = r.InputKind,
            style = r.ThemeId,
            display_name = r.ThemeDisplayName,
            variant = r.VariantId,
            seed = r.Seed,
            rooms = r.RoomCount,
            surfaces = r.SurfaceCount,
            features = r.FeatureCount,
            solved_surfaces = r.SolvedSurfaceCount,
            pieces = r.PieceCount,
            lights = r.LightCount,
            orphaned_overrides = r.OrphanedOverrideCount,
            baked_faces = r.BakedFaceCount,
            baked_blend_maps = r.BakedBlendMapCount,
            occluder_vertices = r.OccluderVertexCount,
            occluder_triangles = r.OccluderTriangleCount,
            fairness = new
            {
                passed = r.FairnessPassed,
                remediated = r.FairnessRemediatedCount,
                dropped = r.FairnessDroppedCount,
                summary = r.FairnessSummary,
            },
            document_hash = r.DocumentHash,
            interpreted_map_fingerprint = r.InterpretedMapFingerprint,
            recipe_fingerprint = r.RecipeFingerprint,
            theme_content_hash = r.ThemeContentHash,
            solution_fingerprint = r.SolutionFingerprint,
            elapsed_ms = Math.Round(r.ElapsedMs, 2),
            written_vmap = r.WrittenVmapPath,
            written_baked_cache = r.WrittenBakedCachePath,
            written_files = r.WrittenFiles,
            warnings = r.Warnings,
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void EmitJsonError(string message, int exitCode)
    {
        var payload = new
        {
            schema = JsonSchemaVersion,
            command = "decorate",
            ok = false,
            exit_code = exitCode,
            error = message,
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            vx decorate — headless procedural map decoration (D20, policy O5-B)

            Usage:
              ./vx decorate --audit-maps [report-directory] [--solve] [--json]
              ./vx decorate --profile-pairs <new-directory> <map1,map2,...> [--json]
              ./vx decorate --list-styles [--themes-dir <dir>] [--user-themes-dir <dir>] [--json]
              ./vx decorate <map.vmap|map.bsp|map.map> --style <id> [options]

            Options:
              --audit-maps [dir]       Verify locked packs and inventory every map. Optionally save per-map JSON.
              --solve                  Also run high-detail generation and check meshes, skins and fairness.
              --list-styles            List all available .vtheme styles, categories, variants, and descriptions.
              --style <id>             Decoration theme id (required unless input .vmap already has a recipe).
              --variant <v>            Theme variant id (defaults to theme's first variant).
              --seed <n>               Deterministic recipe seed integer (default: 1).
              --detail <0..1>          Architectural geometry detail dial.
              --wear <0..1>            Weathering / grime / wear dial.
              --clutter <0..1>         Prop / clutter density dial.
              --greenery <0..1>        Moss / vines / foliage dial.
              --warmth <-1..1>         Lighting warmth shift (-1 cool .. 0 neutral .. +1 warm).
              --brightness <0.1..2.5>  Overall lighting intensity multiplier (default: 1.0).
              --districts <mode>       Which rooms share a district: auto, area, room, floor, ceiling, quadrant, side, single.
              --team-colors <0..1>     How strongly the sides of a team map wear their colors (default: 0.6).
              --keep-items [bool]      Preserve gameplay item presentation (default: true).
              --keep-custom-textures [bool]
                                       Preserve hand-textured non-greybox brush faces.
              --lighting "enhanced [spacing [rays [lights [shadows [quality 0..2]]]]]" | legacy
              --keep-custom-lights [bool]
                                       Preserve authored map light entities in rooms that have them.
              --out <path.vmap>        Write updated .vmap atomically to <path.vmap>.
              --in-place               Atomically overwrite the input .vmap file.
              --bake-cache [dir]       Write P6 baked.vcache with the deterministic "decor" and P4
                                       "occluders" blobs (defaults to <out>.cache when dir is omitted).
              --no-occluders           Skip baking P4 Godot occluders into baked.vcache.
              --bake-materials         Bake resolved theme materials & blend masks onto map brush faces.
              --themes-dir <dir>       Override shipped themes directory (default: data/decor/themes).
              --user-themes-dir <dir>  Optional user override themes directory.
              --json                   Emit machine-readable JSON output.

            Policy (O5-B):
              The map's saved decoration recipe decides for every player with no client override.
            """);
    }
}
