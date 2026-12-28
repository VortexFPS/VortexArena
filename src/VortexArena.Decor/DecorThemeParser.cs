using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Thrown when a <c>.vtheme</c> text file is syntactically malformed or uses an unsupported format version.
/// Always carries the 1-based <see cref="LineNumber"/> where parsing failed.
/// </summary>
public sealed class DecorThemeParseException : Exception
{
    public DecorThemeParseException(int lineNumber, string message)
        : base($"vtheme: line {lineNumber}: {message}")
    {
        LineNumber = lineNumber;
    }

    public int LineNumber { get; }
}

/// <summary>
/// Deterministic parser and serializer for data-only <c>.vtheme</c> files (backlog D11).
/// Uses Quake/Vmap-style brace blocks, invariant culture round-trip floats, line-numbered errors,
/// and strict nesting/size bounds with zero code execution.
/// </summary>
public static class DecorThemeParser
{
    /// <summary>Current <c>.vtheme</c> text format version.</summary>
    public const int FormatVersion = 1;

    /// <summary>Canonical header magic written on line 1 of every <c>.vtheme</c> file.</summary>
    public const string Magic = "// vtheme";

    /// <summary>Defensive input size cap (4 MB) for data-only theme text files.</summary>
    public const int MaxTextBytes = 4 * 1024 * 1024;

    private readonly record struct Token(string Value, int Line, bool Quoted);

    // =============================================================================================
    //  Serialization
    // =============================================================================================

    /// <summary>
    /// Serialize a <see cref="DecorThemePack"/> to canonical, human-readable, byte-deterministic <c>.vtheme</c> text.
    /// </summary>
    public static string Serialize(DecorThemePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);

        var sb = new StringBuilder(4096);
        sb.Append(Magic).Append(' ').Append(FormatVersion).Append('\n');
        sb.Append("theme ").Append(Quote(pack.Id)).Append(" {\n");

        sb.Append("  display_name ").Append(Quote(pack.DisplayName)).Append('\n');
        sb.Append("  version ").Append(pack.Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("  category ").Append(pack.Category.ToString()).Append('\n');
        sb.Append("  asset_source ").Append(pack.AssetSource.ToString()).Append('\n');

        if (!string.IsNullOrEmpty(pack.Description))
            sb.Append("  description ").Append(Quote(pack.Description)).Append('\n');

        if (pack.Tags.Count > 0)
        {
            sb.Append("  tags");
            for (int i = 0; i < pack.Tags.Count; i++)
                sb.Append(' ').Append(Quote(pack.Tags[i]));
            sb.Append('\n');
        }

        sb.Append("\n  gameplay_keep {\n");
        sb.Append("    keep_collision ").Append(Bool(pack.GameplayKeep.KeepCollision)).Append('\n');
        sb.Append("    keep_items ").Append(Bool(pack.GameplayKeep.KeepItems)).Append('\n');
        sb.Append("    keep_custom_textures ").Append(Bool(pack.GameplayKeep.KeepCustomTextures)).Append('\n');
        sb.Append("    keep_custom_lights ").Append(Bool(pack.GameplayKeep.KeepCustomLights)).Append('\n');
        sb.Append("  }\n");

        if (pack.Materials.Count > 0)
        {
            sb.Append("\n  materials {\n");
            foreach (SurfaceRole role in pack.Materials.Keys.OrderBy(r => (int)r))
                WriteRoleMaterial(sb, "    ", role, pack.Materials[role]);
            sb.Append("  }\n");
        }

        for (int i = 0; i < pack.Variants.Count; i++)
        {
            DecorVariantSpec v = pack.Variants[i];
            sb.Append("\n  variant ").Append(Quote(v.Id)).Append(" {\n");
            sb.Append("    display_name ").Append(Quote(v.DisplayName)).Append('\n');
            if (!v.GlobalGrade.IsIdentity)
                WriteGrade(sb, "    ", v.GlobalGrade);
            sb.Append("    dirt_bias ").Append(F(v.DirtBias)).Append('\n');
            sb.Append("    wear_bias ").Append(F(v.WearBias)).Append('\n');
            sb.Append("    greenery_bias ").Append(F(v.GreeneryBias)).Append('\n');
            sb.Append("    light_warmth ").Append(F(v.LightWarmth)).Append('\n');
            sb.Append("    brightness ").Append(F(v.Brightness)).Append('\n');
            sb.Append("    sun_color ").Append(Vec3(v.SunColor)).Append('\n');
            sb.Append("    sun_direction ").Append(Vec3(v.SunDirection)).Append('\n');
            sb.Append("    ambient_color ").Append(Vec3(v.AmbientColor)).Append('\n');
            sb.Append("    fog_color ").Append(Vec3(v.FogColor)).Append('\n');
            sb.Append("    fog_density ").Append(F(v.FogDensity)).Append('\n');
            if (!string.IsNullOrEmpty(v.SkyId))
                sb.Append("    sky ").Append(Quote(v.SkyId)).Append('\n');

            if (v.MaterialOverrides.Count > 0)
            {
                sb.Append("    overrides {\n");
                foreach (SurfaceRole role in v.MaterialOverrides.Keys.OrderBy(r => (int)r))
                    WriteRoleMaterial(sb, "      ", role, v.MaterialOverrides[role]);
                sb.Append("    }\n");
            }

            foreach (var (district, paint) in v.Paint.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                sb.Append("    paint ").Append(Quote(district)).Append(" {\n");
                foreach (var (name, color) in paint.Colours)
                    if (color is { } c) sb.Append("      ").Append(name).Append(' ').Append(Vec3(c)).Append('\n');
                sb.Append("    }\n");
            }

            sb.Append("  }\n");
        }

        if (pack.Ground != new DecorGroundSpec())
        {
            sb.Append("\n  ground {\n");
            sb.Append("    rock ").Append(Vec3(pack.Ground.Rock)).Append('\n');
            sb.Append("    soil ").Append(Vec3(pack.Ground.Soil)).Append('\n');
            sb.Append("    cover ").Append(F(pack.Ground.Cover)).Append('\n');
            sb.Append("    grain ").Append(F(pack.Ground.Grain)).Append('\n');
            sb.Append("  }\n");
        }

        if (pack.Water != new DecorWaterSpec())
        {
            sb.Append("\n  water {\n");
            sb.Append("    body ").Append(Vec3(pack.Water.Body)).Append('\n');
            sb.Append("    clarity ").Append(F(pack.Water.Clarity)).Append('\n');
            sb.Append("  }\n");
        }

        if (pack.Craft != new DecorCraftSpec())
        {
            sb.Append("\n  craft {\n");
            foreach (var (name, style) in new[] { ("like", pack.Craft.Like), ("lamps", pack.Craft.Lamps), ("crest", pack.Craft.Crest), ("paint", pack.Craft.Paint) })
                if (style.Length > 0) sb.Append("    ").Append(name).Append(' ').Append(Quote(style)).Append('\n');
            foreach (var (name, set) in new[] { ("walls", pack.Craft.Walls), ("floors", pack.Craft.Floors) })
                if (set != DecorMaterialSet.None) sb.Append("    ").Append(name).Append(' ').Append(set.ToString()).Append('\n');
            sb.Append("  }\n");
        }

        foreach (var d in pack.Districts)
        {
            sb.Append("\n  district ").Append(Quote(d.Id)).Append(" {\n");
            sb.Append("    display_name ").Append(Quote(d.DisplayName)).Append('\n');
            foreach (var (name, color) in new[] { ("wall", d.Wall), ("dado", d.Dado), ("frame", d.Frame),
                ("metal", d.Metal), ("accent", d.Accent), ("light", d.Light) })
                sb.Append("    ").Append(name).Append(' ').Append(Vec3(color)).Append('\n');
            sb.Append("    bays ").Append(F(d.Bays)).Append('\n');
            sb.Append("    motif ").Append(d.Motif.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("    paving ").Append(d.Paving.ToString()).Append('\n');
            sb.Append("    floor ").Append(Vec3(d.Floor)).Append('\n');
            sb.Append("    tile ").Append(Vec3(d.Tile)).Append('\n');
            sb.Append("    soffit ").Append(d.Soffit.ToString()).Append('\n');
            sb.Append("  }\n");
        }

        if (pack.KitRules.Count > 0)
        {
            sb.Append("\n  kit {\n");
            for (int i = 0; i < pack.KitRules.Count; i++)
            {
                DecorKitRule r = pack.KitRules[i];
                sb.Append("    rule ").Append(Quote(r.RuleId)).Append(" {\n");
                sb.Append("      kind ").Append(r.Kind.ToString()).Append('\n');
                sb.Append("      target ").Append(r.TargetClass.ToString()).Append('\n');
                sb.Append("      profile ").Append(Quote(r.ProfileOrModuleId)).Append('\n');
                sb.Append("      material_role ").Append(r.MaterialRole.ToString()).Append('\n');
                sb.Append("      secondary_role ").Append(r.SecondaryRole.ToString()).Append('\n');
                sb.Append("      relief_depth ").Append(F(r.ReliefDepth)).Append('\n');
                sb.Append("      width ").Append(F(r.Width)).Append('\n');
                sb.Append("      height ").Append(F(r.Height)).Append('\n');
                sb.Append("      spacing ").Append(F(r.Spacing)).Append('\n');
                sb.Append("      min_span ").Append(F(r.MinSpan)).Append('\n');
                sb.Append("      max_span ").Append(F(r.MaxSpan)).Append('\n');
                sb.Append("      min_height ").Append(F(r.MinHeightAboveFloor)).Append('\n');
                sb.Append("      density_weight ").Append(F(r.DensityWeight)).Append('\n');
                sb.Append("      dial ").Append(r.ScaleDial.ToString()).Append('\n');
                sb.Append("      dial_sensitivity ").Append(F(r.DialSensitivity)).Append('\n');
                sb.Append("      soft ").Append(Bool(r.SoftPiece)).Append('\n');
                sb.Append("      emits_light ").Append(Bool(r.EmitsLight)).Append('\n');
                if (r.EmitsLight || r.TargetClass == DecorTargetClass.Panel)
                    sb.Append("      light_color ").Append(Vec3(r.LightColor)).Append('\n');
                if (r.EmitsLight)
                {
                    sb.Append("      light_intensity ").Append(F(r.LightIntensity)).Append('\n');
                    sb.Append("      light_radius ").Append(F(r.LightRadius)).Append('\n');
                }
                if (!string.IsNullOrEmpty(r.PlainReason))
                    sb.Append("      reason ").Append(Quote(r.PlainReason)).Append('\n');
                sb.Append("    }\n");
            }
            sb.Append("  }\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    private static void WriteRoleMaterial(StringBuilder sb, string indent, SurfaceRole role, DecorRoleMaterialSpec spec)
    {
        sb.Append(indent).Append("role ").Append(role.ToString()).Append(" {\n");
        string inner = indent + "  ";
        sb.Append(inner).Append("base_texture ").Append(Quote(spec.BaseTexture)).Append('\n');
        sb.Append(inner).Append("tex_scale ").Append(F(spec.TexScale)).Append('\n');
        if (!spec.BaseGrade.IsIdentity)
            WriteGrade(sb, inner, spec.BaseGrade);

        for (int i = 0; i < spec.OverlayLayers.Count; i++)
        {
            DecorMaterialLayerSpec l = spec.OverlayLayers[i];
            sb.Append(inner).Append("layer {\n");
            string li = inner + "  ";
            sb.Append(li).Append("texture ").Append(Quote(l.Texture)).Append('\n');
            sb.Append(li).Append("channel ").Append(l.Channel.ToString()).Append('\n');
            sb.Append(li).Append("blend ").Append(l.BlendMode.ToString()).Append('\n');
            sb.Append(li).Append("strength ").Append(F(l.Strength)).Append('\n');
            sb.Append(li).Append("contrast ").Append(F(l.Contrast)).Append('\n');
            sb.Append(li).Append("scale ").Append(F(l.Scale)).Append('\n');
            sb.Append(li).Append("height_min ").Append(F(l.HeightMin)).Append('\n');
            sb.Append(li).Append("height_max ").Append(F(l.HeightMax)).Append('\n');
            if (!l.Grade.IsIdentity)
                WriteGrade(sb, li, l.Grade);
            sb.Append(inner).Append("}\n");
        }

        sb.Append(indent).Append("}\n");
    }

    private static void WriteGrade(StringBuilder sb, string indent, DecorColorGrade grade)
    {
        sb.Append(indent).Append("grade {\n");
        string inner = indent + "  ";
        sb.Append(inner).Append("tint ").Append(Vec3(grade.TintRgb)).Append('\n');
        sb.Append(inner).Append("hue_shift ").Append(F(grade.HueShiftDeg)).Append('\n');
        sb.Append(inner).Append("saturation ").Append(F(grade.Saturation)).Append('\n');
        sb.Append(inner).Append("contrast ").Append(F(grade.Contrast)).Append('\n');
        sb.Append(inner).Append("brightness ").Append(F(grade.Brightness)).Append('\n');
        sb.Append(indent).Append("}\n");
    }

    private static string Bool(bool v) => v ? "true" : "false";

    private static string F(float v)
    {
        if (v == 0f)
            v = 0f; // normalize -0f to +0f for deterministic text
        return v.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string Vec3(Vector3 v) => $"{F(v.X)} {F(v.Y)} {F(v.Z)}";

    private static string Quote(string? s)
    {
        s ??= string.Empty;
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    // =============================================================================================
    //  Parsing
    // =============================================================================================

    /// <summary>
    /// Parse a <c>.vtheme</c> text document into a <see cref="DecorThemePack"/>.
    /// Throws <see cref="DecorThemeParseException"/> with the 1-based line number on any syntax error.
    /// </summary>
    public static DecorThemePack Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxTextBytes)
            throw new DecorThemeParseException(1, $"theme text exceeds maximum size of {MaxTextBytes} characters");

        List<Token> tokens = Tokenize(text, out int? headerVersion, out int headerLine);
        if (headerVersion.HasValue && (headerVersion.Value < 1 || headerVersion.Value > FormatVersion))
        {
            throw new DecorThemeParseException(
                headerLine,
                $"format version {headerVersion.Value} is not supported (supported: 1..{FormatVersion})");
        }

        var cursor = new Cursor(tokens);
        if (cursor.AtEnd)
            throw new DecorThemeParseException(1, "empty .vtheme file; expected 'theme \"<id>\" { ... }'");

        Token head = cursor.Next();
        if (head.Quoted || !string.Equals(head.Value, "theme", StringComparison.Ordinal))
            throw new DecorThemeParseException(head.Line, $"expected 'theme' block, got '{head.Value}'");

        string id = cursor.ReadString("theme id");
        cursor.Expect("{");

        string displayName = string.Empty;
        int version = 1;
        DecorThemeCategory category = DecorThemeCategory.Minimal;
        DecorAssetSource assetSource = DecorAssetSource.ShippedOnly;
        string description = string.Empty;
        var tags = new List<string>();
        var gameplayKeep = DecorGameplayKeepDefaults.Default;
        var materials = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>();
        var variants = new List<DecorVariantSpec>();
        var kitRules = new List<DecorKitRule>();
        var districts = new List<DecorDistrict>();
        var ground = new DecorGroundSpec();
        var water = new DecorWaterSpec();
        var craft = new DecorCraftSpec();

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(head.Line, "unterminated 'theme' block (missing '}')");

            Token key = cursor.Next();
            if (key.Quoted)
                throw new DecorThemeParseException(key.Line, $"expected directive name, got quoted string \"{key.Value}\"");

            switch (key.Value)
            {
                case "display_name":
                    displayName = cursor.ReadString("display_name");
                    break;
                case "version":
                    version = cursor.ReadInt("version");
                    break;
                case "category":
                    category = cursor.ReadEnum<DecorThemeCategory>("category");
                    break;
                case "asset_source":
                    assetSource = cursor.ReadEnum<DecorAssetSource>("asset_source");
                    break;
                case "description":
                    description = cursor.ReadString("description");
                    break;
                case "tags":
                    while (!cursor.AtEnd && cursor.Peek().Line == key.Line)
                    {
                        Token t = cursor.Peek();
                        if (!t.Quoted && (t.Value == "{" || t.Value == "}"))
                            break;
                        tags.Add(cursor.Next().Value);
                    }
                    break;
                case "gameplay_keep":
                    gameplayKeep = ParseGameplayKeep(ref cursor, key.Line);
                    break;
                case "materials":
                    ParseMaterialsBlock(ref cursor, key.Line, materials);
                    break;
                case "variant":
                    variants.Add(ParseVariant(ref cursor, key.Line));
                    break;
                case "kit":
                    ParseKitBlock(ref cursor, key.Line, kitRules);
                    break;
                case "district":
                    districts.Add(ParseDistrict(ref cursor, key.Line));
                    break;
                case "ground":
                    ground = ParseGround(ref cursor, key.Line);
                    break;
                case "water":
                    water = ParseWater(ref cursor, key.Line);
                    break;
                case "craft":
                    craft = ParseCraft(ref cursor, key.Line);
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown theme directive '{key.Value}'");
            }
        }

        if (!cursor.AtEnd)
        {
            Token extra = cursor.Peek();
            throw new DecorThemeParseException(extra.Line, $"unexpected token '{extra.Value}' after end of theme block");
        }

        return new DecorThemePack
        {
            Id = id,
            DisplayName = displayName,
            Version = version,
            Category = category,
            Description = description,
            AssetSource = assetSource,
            Tags = tags,
            Materials = materials,
            Variants = variants,
            KitRules = kitRules,
            Districts = districts,
            Ground = ground,
            Water = water,
            Craft = craft,
            GameplayKeep = gameplayKeep,
        };
    }

    private static DecorGameplayKeepDefaults ParseGameplayKeep(ref Cursor cursor, int blockLine)
    {
        cursor.Expect("{");
        bool keepCollision = true;
        bool keepItems = true;
        bool keepCustomTextures = false;
        bool keepCustomLights = false;

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'gameplay_keep' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "keep_collision":
                    keepCollision = cursor.ReadBool("keep_collision");
                    break;
                case "keep_items":
                    keepItems = cursor.ReadBool("keep_items");
                    break;
                case "keep_custom_textures":
                    keepCustomTextures = cursor.ReadBool("keep_custom_textures");
                    break;
                case "keep_custom_lights":
                    keepCustomLights = cursor.ReadBool("keep_custom_lights");
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown gameplay_keep directive '{key.Value}'");
            }
        }

        return new DecorGameplayKeepDefaults(keepCollision, keepItems, keepCustomTextures, keepCustomLights);
    }

    private static void ParseMaterialsBlock(
        ref Cursor cursor,
        int blockLine,
        Dictionary<SurfaceRole, DecorRoleMaterialSpec> target)
    {
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated materials block");

            Token key = cursor.Next();
            if (key.Quoted || !string.Equals(key.Value, "role", StringComparison.Ordinal))
                throw new DecorThemeParseException(key.Line, $"expected 'role', got '{key.Value}'");

            SurfaceRole role = cursor.ReadEnum<SurfaceRole>("surface role");
            if (target.ContainsKey(role))
                throw new DecorThemeParseException(key.Line, $"duplicate material definition for role '{role}'");

            target[role] = ParseRoleMaterial(ref cursor, role, key.Line);
        }
    }

    private static DecorRoleMaterialSpec ParseRoleMaterial(ref Cursor cursor, SurfaceRole role, int blockLine)
    {
        cursor.Expect("{");
        string baseTexture = string.Empty;
        float texScale = 1f;
        DecorColorGrade baseGrade = DecorColorGrade.Identity;
        var layers = new List<DecorMaterialLayerSpec>();

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, $"unterminated 'role {role}' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "base_texture":
                    baseTexture = cursor.ReadString("base_texture");
                    break;
                case "tex_scale":
                    texScale = cursor.ReadFloat("tex_scale");
                    break;
                case "grade":
                    baseGrade = ParseGrade(ref cursor, key.Line);
                    break;
                case "layer":
                    layers.Add(ParseMaterialLayer(ref cursor, key.Line));
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown role material directive '{key.Value}'");
            }
        }

        return new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = baseTexture,
            BaseGrade = baseGrade,
            TexScale = texScale,
            OverlayLayers = layers,
        };
    }

    private static DecorMaterialLayerSpec ParseMaterialLayer(ref Cursor cursor, int blockLine)
    {
        cursor.Expect("{");
        string texture = string.Empty;
        WeatheringChannel channel = WeatheringChannel.Dirt;
        VmapBlend blend = VmapBlend.Vertex;
        float strength = 0.5f;
        float contrast = 1f;
        float scale = 1f;
        float heightMin = 0f;
        float heightMax = 0f;
        DecorColorGrade grade = DecorColorGrade.Identity;

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'layer' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "texture":
                    texture = cursor.ReadString("texture");
                    break;
                case "channel":
                    channel = cursor.ReadEnum<WeatheringChannel>("channel");
                    break;
                case "blend":
                    blend = cursor.ReadEnum<VmapBlend>("blend");
                    break;
                case "strength":
                    strength = cursor.ReadFloat("strength");
                    break;
                case "contrast":
                    contrast = cursor.ReadFloat("contrast");
                    break;
                case "scale":
                    scale = cursor.ReadFloat("scale");
                    break;
                case "height_min":
                    heightMin = cursor.ReadFloat("height_min");
                    break;
                case "height_max":
                    heightMax = cursor.ReadFloat("height_max");
                    break;
                case "grade":
                    grade = ParseGrade(ref cursor, key.Line);
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown layer directive '{key.Value}'");
            }
        }

        return new DecorMaterialLayerSpec
        {
            Texture = texture,
            Channel = channel,
            BlendMode = blend,
            Strength = strength,
            Contrast = contrast,
            Scale = scale,
            HeightMin = heightMin,
            HeightMax = heightMax,
            Grade = grade,
        };
    }

    private static DecorColorGrade ParseGrade(ref Cursor cursor, int blockLine)
    {
        cursor.Expect("{");
        Vector3 tint = Vector3.One;
        float hueShift = 0f;
        float saturation = 1f;
        float contrast = 1f;
        float brightness = 1f;

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'grade' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "tint":
                    tint = cursor.ReadColorVec3("tint");
                    break;
                case "hue_shift":
                    hueShift = cursor.ReadFloat("hue_shift");
                    break;
                case "saturation":
                    saturation = cursor.ReadFloat("saturation");
                    break;
                case "contrast":
                    contrast = cursor.ReadFloat("contrast");
                    break;
                case "brightness":
                    brightness = cursor.ReadFloat("brightness");
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown grade directive '{key.Value}'");
            }
        }

        return new DecorColorGrade(tint, hueShift, saturation, contrast, brightness);
    }

    private static DecorVariantSpec ParseVariant(ref Cursor cursor, int blockLine)
    {
        string id = cursor.ReadString("variant id");
        cursor.Expect("{");

        string displayName = string.Empty;
        DecorColorGrade globalGrade = DecorColorGrade.Identity;
        float dirtBias = 1f;
        float wearBias = 1f;
        float greeneryBias = 1f;
        float lightWarmth = 0f;
        float brightness = 1f;
        Vector3 sunColor = Vector3.Zero;
        Vector3 sunDirection = new(0.5f, -0.3f, 0.81f);
        Vector3 ambientColor = new(0.12f, 0.12f, 0.14f);
        Vector3 fogColor = Vector3.Zero;
        float fogDensity = 0f;
        string skyId = string.Empty;
        var overrides = new Dictionary<SurfaceRole, DecorRoleMaterialSpec>();
        var paint = new Dictionary<string, DecorDistrictPaint>(StringComparer.OrdinalIgnoreCase);

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, $"unterminated 'variant \"{id}\"' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "display_name":
                    displayName = cursor.ReadString("display_name");
                    break;
                case "grade":
                    globalGrade = ParseGrade(ref cursor, key.Line);
                    break;
                case "dirt_bias":
                    dirtBias = cursor.ReadFloat("dirt_bias");
                    break;
                case "wear_bias":
                    wearBias = cursor.ReadFloat("wear_bias");
                    break;
                case "greenery_bias":
                    greeneryBias = cursor.ReadFloat("greenery_bias");
                    break;
                case "light_warmth":
                    lightWarmth = cursor.ReadFloat("light_warmth");
                    break;
                case "brightness":
                    brightness = cursor.ReadFloat("brightness");
                    break;
                case "sun_color":
                    sunColor = cursor.ReadColorVec3("sun_color");
                    break;
                case "sun_direction":
                    sunDirection = cursor.ReadVec3("sun_direction");
                    break;
                case "ambient_color":
                    ambientColor = cursor.ReadColorVec3("ambient_color");
                    break;
                case "fog_color":
                    fogColor = cursor.ReadColorVec3("fog_color");
                    break;
                case "fog_density":
                    fogDensity = cursor.ReadFloat("fog_density");
                    break;
                case "sky":
                    skyId = cursor.ReadString("sky");
                    break;
                case "overrides":
                    ParseMaterialsBlock(ref cursor, key.Line, overrides);
                    break;
                case "paint":
                    string district = cursor.ReadString("district id");
                    if (!paint.TryAdd(district, ParsePaint(ref cursor, key.Line, district)))
                        throw new DecorThemeParseException(key.Line, $"district '{district}' is painted twice in one variant");
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown variant directive '{key.Value}'");
            }
        }

        return new DecorVariantSpec
        {
            Id = id,
            DisplayName = displayName,
            GlobalGrade = globalGrade,
            DirtBias = dirtBias,
            WearBias = wearBias,
            GreeneryBias = greeneryBias,
            LightWarmth = lightWarmth,
            Brightness = brightness,
            SunColor = sunColor,
            SunDirection = sunDirection,
            AmbientColor = ambientColor,
            FogColor = fogColor,
            FogDensity = fogDensity,
            SkyId = skyId,
            MaterialOverrides = overrides,
            Paint = paint,
        };
    }

    private static DecorDistrictPaint ParsePaint(ref Cursor cursor, int blockLine, string district)
    {
        var paint = new DecorDistrictPaint();
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd) throw new DecorThemeParseException(blockLine, $"unterminated 'paint \"{district}\"' block");
            Token key = cursor.Next();
            paint = key.Value switch
            {
                "wall" => paint with { Wall = cursor.ReadColorVec3("wall") },
                "dado" => paint with { Dado = cursor.ReadColorVec3("dado") },
                "frame" => paint with { Frame = cursor.ReadColorVec3("frame") },
                "metal" => paint with { Metal = cursor.ReadColorVec3("metal") },
                "accent" => paint with { Accent = cursor.ReadColorVec3("accent") },
                "light" => paint with { Light = cursor.ReadColorVec3("light") },
                "floor" => paint with { Floor = cursor.ReadColorVec3("floor") },
                "tile" => paint with { Tile = cursor.ReadColorVec3("tile") },
                _ => throw new DecorThemeParseException(key.Line, $"unknown paint directive '{key.Value}'"),
            };
        }
        return paint;
    }

    private static DecorGroundSpec ParseGround(ref Cursor cursor, int blockLine)
    {
        var ground = new DecorGroundSpec();
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'ground' block");
            Token key = cursor.Next();
            ground = key.Value switch
            {
                "rock" => ground with { Rock = cursor.ReadColorVec3("rock") },
                "soil" => ground with { Soil = cursor.ReadColorVec3("soil") },
                "cover" => ground with { Cover = cursor.ReadFloat("cover") },
                "grain" => ground with { Grain = cursor.ReadFloat("grain") },
                _ => throw new DecorThemeParseException(key.Line, $"unknown ground directive '{key.Value}'"),
            };
        }
        return ground;
    }

    private static DecorWaterSpec ParseWater(ref Cursor cursor, int blockLine)
    {
        var water = new DecorWaterSpec();
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'water' block");
            Token key = cursor.Next();
            water = key.Value switch
            {
                "body" => water with { Body = cursor.ReadColorVec3("body") },
                "clarity" => water with { Clarity = cursor.ReadFloat("clarity") },
                _ => throw new DecorThemeParseException(key.Line, $"unknown water directive '{key.Value}'"),
            };
        }
        return water;
    }

    private static DecorCraftSpec ParseCraft(ref Cursor cursor, int blockLine)
    {
        var craft = new DecorCraftSpec();
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'craft' block");
            Token key = cursor.Next();
            craft = key.Value switch
            {
                "like" => craft with { Like = cursor.ReadString("like") },
                "lamps" => craft with { Lamps = cursor.ReadString("lamps") },
                "crest" => craft with { Crest = cursor.ReadString("crest") },
                "paint" => craft with { Paint = cursor.ReadString("paint") },
                "walls" => craft with { Walls = cursor.ReadEnum<DecorMaterialSet>("walls") },
                "floors" => craft with { Floors = cursor.ReadEnum<DecorMaterialSet>("floors") },
                _ => throw new DecorThemeParseException(key.Line, $"unknown craft directive '{key.Value}'"),
            };
        }
        return craft;
    }

    private static DecorDistrict ParseDistrict(ref Cursor cursor, int blockLine)
    {
        var district = new DecorDistrict { Id = cursor.ReadString("district id") };
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, $"unterminated 'district \"{district.Id}\"' block");
            Token key = cursor.Next();
            district = key.Value switch
            {
                "display_name" => district with { DisplayName = cursor.ReadString("display_name") },
                "wall" => district with { Wall = cursor.ReadColorVec3("wall") },
                "dado" => district with { Dado = cursor.ReadColorVec3("dado") },
                "frame" => district with { Frame = cursor.ReadColorVec3("frame") },
                "metal" => district with { Metal = cursor.ReadColorVec3("metal") },
                "accent" => district with { Accent = cursor.ReadColorVec3("accent") },
                "light" => district with { Light = cursor.ReadColorVec3("light") },
                "bays" => district with { Bays = cursor.ReadFloat("bays") },
                "motif" => district with { Motif = cursor.ReadInt("motif") },
                "paving" => district with { Paving = cursor.ReadEnum<DecorPaving>("paving") },
                "floor" => district with { Floor = cursor.ReadColorVec3("floor") },
                "tile" => district with { Tile = cursor.ReadColorVec3("tile") },
                "soffit" => district with { Soffit = cursor.ReadEnum<DecorPaving>("soffit") },
                _ => throw new DecorThemeParseException(key.Line, $"unknown district directive '{key.Value}'"),
            };
        }
        return district;
    }

    private static void ParseKitBlock(ref Cursor cursor, int blockLine, List<DecorKitRule> rules)
    {
        cursor.Expect("{");
        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, "unterminated 'kit' block");

            Token key = cursor.Next();
            if (key.Quoted || !string.Equals(key.Value, "rule", StringComparison.Ordinal))
                throw new DecorThemeParseException(key.Line, $"expected 'rule', got '{key.Value}'");

            rules.Add(ParseKitRule(ref cursor, key.Line));
        }
    }

    private static DecorKitRule ParseKitRule(ref Cursor cursor, int blockLine)
    {
        string ruleId = cursor.ReadString("rule id");
        cursor.Expect("{");

        DecorKitRuleKind kind = DecorKitRuleKind.Sweep;
        DecorTargetClass target = DecorTargetClass.WallFoot;
        string profile = string.Empty;
        SurfaceRole matRole = SurfaceRole.Trim;
        SurfaceRole secRole = SurfaceRole.Detail;
        float reliefDepth = 6f;
        float width = 16f;
        float height = 16f;
        float spacing = 0f;
        float minSpan = 0f;
        float maxSpan = 0f;
        float minHeight = 0f;
        float densityWeight = 1f;
        DecorDialKind dial = DecorDialKind.Detail;
        float dialSensitivity = 1f;
        bool soft = false;
        bool emitsLight = false;
        Vector3 lightColor = Vector3.One;
        float lightIntensity = 0f;
        float lightRadius = 0f;
        string reason = string.Empty;

        while (!cursor.TryConsume("}"))
        {
            if (cursor.AtEnd)
                throw new DecorThemeParseException(blockLine, $"unterminated 'rule \"{ruleId}\"' block");

            Token key = cursor.Next();
            switch (key.Value)
            {
                case "kind":
                    kind = cursor.ReadEnum<DecorKitRuleKind>("kind");
                    break;
                case "target":
                    target = cursor.ReadEnum<DecorTargetClass>("target");
                    break;
                case "profile":
                    profile = cursor.ReadString("profile");
                    break;
                case "material_role":
                    matRole = cursor.ReadEnum<SurfaceRole>("material_role");
                    break;
                case "secondary_role":
                    secRole = cursor.ReadEnum<SurfaceRole>("secondary_role");
                    break;
                case "relief_depth":
                    reliefDepth = cursor.ReadFloat("relief_depth");
                    break;
                case "width":
                    width = cursor.ReadFloat("width");
                    break;
                case "height":
                    height = cursor.ReadFloat("height");
                    break;
                case "spacing":
                    spacing = cursor.ReadFloat("spacing");
                    break;
                case "min_span":
                    minSpan = cursor.ReadFloat("min_span");
                    break;
                case "max_span":
                    maxSpan = cursor.ReadFloat("max_span");
                    break;
                case "min_height":
                    minHeight = cursor.ReadFloat("min_height");
                    break;
                case "density_weight":
                    densityWeight = cursor.ReadFloat("density_weight");
                    break;
                case "dial":
                    dial = cursor.ReadEnum<DecorDialKind>("dial");
                    break;
                case "dial_sensitivity":
                    dialSensitivity = cursor.ReadFloat("dial_sensitivity");
                    break;
                case "soft":
                    soft = cursor.ReadBool("soft");
                    break;
                case "emits_light":
                    emitsLight = cursor.ReadBool("emits_light");
                    break;
                case "light_color":
                    lightColor = cursor.ReadColorVec3("light_color");
                    break;
                case "light_intensity":
                    lightIntensity = cursor.ReadFloat("light_intensity");
                    break;
                case "light_radius":
                    lightRadius = cursor.ReadFloat("light_radius");
                    break;
                case "reason":
                    reason = cursor.ReadString("reason");
                    break;
                default:
                    throw new DecorThemeParseException(key.Line, $"unknown rule directive '{key.Value}'");
            }
        }

        return new DecorKitRule
        {
            RuleId = ruleId,
            Kind = kind,
            TargetClass = target,
            ProfileOrModuleId = profile,
            MaterialRole = matRole,
            SecondaryRole = secRole,
            ReliefDepth = reliefDepth,
            Width = width,
            Height = height,
            Spacing = spacing,
            MinSpan = minSpan,
            MaxSpan = maxSpan,
            MinHeightAboveFloor = minHeight,
            DensityWeight = densityWeight,
            ScaleDial = dial,
            DialSensitivity = dialSensitivity,
            SoftPiece = soft,
            EmitsLight = emitsLight,
            LightColor = lightColor,
            LightIntensity = lightIntensity,
            LightRadius = lightRadius,
            PlainReason = reason,
        };
    }

    // =============================================================================================
    //  Tokenizer & Cursor
    // =============================================================================================

    private static List<Token> Tokenize(string text, out int? headerVersion, out int headerLine)
    {
        headerVersion = null;
        headerLine = 1;
        var tokens = new List<Token>(256);
        var sb = new StringBuilder(64);
        int line = 1;
        int i = 0;

        if (text.Length > 0 && text[0] == '\uFEFF')
            i = 1;

        while (i < text.Length)
        {
            char c = text[i];

            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comments: // ... or # ... (note: #RRGGBB hex colours are NOT comments!)
            if ((c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                || (c == '#' && !LooksLikeHexColor(text, i)))
            {
                int start = i;
                while (i < text.Length && text[i] != '\n')
                    i++;
                if (!headerVersion.HasValue && tokens.Count == 0 && c == '/')
                {
                    string comment = text[start..i].Trim();
                    string[] parts = comment.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[0] == "//" && parts[1] == "vtheme")
                    {
                        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                            throw new DecorThemeParseException(line, $"unreadable .vtheme version '{parts[2]}'");
                        headerVersion = ver;
                        headerLine = line;
                    }
                }
                continue;
            }

            if (c == '{' || c == '}')
            {
                tokens.Add(new Token(c == '{' ? "{" : "}", line, Quoted: false));
                i++;
                continue;
            }

            if (c == '"')
            {
                int startLine = line;
                i++;
                sb.Clear();
                bool closed = false;
                while (i < text.Length)
                {
                    char ch = text[i++];
                    if (ch == '\n')
                        throw new DecorThemeParseException(startLine, "unterminated quoted string");
                    if (ch == '\\')
                    {
                        if (i >= text.Length)
                            throw new DecorThemeParseException(startLine, "unterminated escape sequence");
                        char esc = text[i++];
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '"' => '"',
                            '\\' => '\\',
                            _ => esc,
                        });
                        continue;
                    }
                    if (ch == '"')
                    {
                        closed = true;
                        break;
                    }
                    sb.Append(ch);
                }
                if (!closed)
                    throw new DecorThemeParseException(startLine, "unterminated quoted string");
                tokens.Add(new Token(sb.ToString(), startLine, Quoted: true));
                continue;
            }

            int tokStart = i;
            while (i < text.Length
                && !char.IsWhiteSpace(text[i])
                && text[i] != '{'
                && text[i] != '}'
                && text[i] != '"'
                && !(text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/'))
            {
                i++;
            }
            tokens.Add(new Token(text[tokStart..i], line, Quoted: false));
        }

        return tokens;
    }

    private static bool LooksLikeHexColor(string text, int index)
    {
        if (index + 7 > text.Length || text[index] != '#')
            return false;
        for (int k = 1; k <= 6; k++)
        {
            char h = text[index + k];
            bool hex = (h >= '0' && h <= '9') || (h >= 'a' && h <= 'f') || (h >= 'A' && h <= 'F');
            if (!hex)
                return false;
        }
        return index + 7 == text.Length || char.IsWhiteSpace(text[index + 7]) || text[index + 7] == '}';
    }

    private struct Cursor
    {
        private readonly List<Token> _tokens;
        private int _pos;

        public Cursor(List<Token> tokens)
        {
            _tokens = tokens;
            _pos = 0;
        }

        public readonly bool AtEnd => _pos >= _tokens.Count;

        public readonly int LastLine => _tokens.Count == 0
            ? 1
            : _tokens[Math.Clamp(_pos - 1, 0, _tokens.Count - 1)].Line;

        public readonly Token Peek() => _tokens[_pos];

        public Token Next()
        {
            if (AtEnd)
                throw new DecorThemeParseException(LastLine, "unexpected end of file");
            return _tokens[_pos++];
        }

        public bool TryConsume(string literal)
        {
            if (!AtEnd && !_tokens[_pos].Quoted && string.Equals(_tokens[_pos].Value, literal, StringComparison.Ordinal))
            {
                _pos++;
                return true;
            }
            return false;
        }

        public void Expect(string literal)
        {
            if (AtEnd)
                throw new DecorThemeParseException(LastLine, $"expected '{literal}', reached end of file");
            Token t = Next();
            if (t.Quoted || !string.Equals(t.Value, literal, StringComparison.Ordinal))
                throw new DecorThemeParseException(t.Line, $"expected '{literal}', got '{t.Value}'");
        }

        public string ReadString(string field)
        {
            if (AtEnd)
                throw new DecorThemeParseException(LastLine, $"missing value for '{field}'");
            Token t = Next();
            if (!t.Quoted && (t.Value == "{" || t.Value == "}"))
                throw new DecorThemeParseException(t.Line, $"missing value for '{field}', got '{t.Value}'");
            return t.Value;
        }

        public int ReadInt(string field)
        {
            Token t = Next();
            if (!int.TryParse(t.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                throw new DecorThemeParseException(t.Line, $"invalid integer '{t.Value}' for '{field}'");
            return v;
        }

        public float ReadFloat(string field)
        {
            Token t = Next();
            if (!float.TryParse(t.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                throw new DecorThemeParseException(t.Line, $"invalid number '{t.Value}' for '{field}'");
            return v;
        }

        public bool ReadBool(string field)
        {
            Token t = Next();
            return t.Value.ToLowerInvariant() switch
            {
                "true" or "on" or "1" => true,
                "false" or "off" or "0" => false,
                _ => throw new DecorThemeParseException(t.Line, $"invalid boolean '{t.Value}' for '{field}'"),
            };
        }

        public TEnum ReadEnum<TEnum>(string field) where TEnum : struct, Enum
        {
            Token t = Next();
            if (int.TryParse(t.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new DecorThemeParseException(t.Line, $"expected named {typeof(TEnum).Name} value for '{field}', got numeric '{t.Value}'");
            if (!Enum.TryParse<TEnum>(t.Value, ignoreCase: true, out TEnum value) || !Enum.IsDefined(value))
                throw new DecorThemeParseException(t.Line, $"unknown {typeof(TEnum).Name} value '{t.Value}' for '{field}'");
            return value;
        }

        public Vector3 ReadVec3(string field)
        {
            float x = ReadFloat(field + ".x");
            float y = ReadFloat(field + ".y");
            float z = ReadFloat(field + ".z");
            return new Vector3(x, y, z);
        }

        public Vector3 ReadColorVec3(string field)
        {
            if (!AtEnd && _tokens[_pos].Value.StartsWith('#'))
            {
                Token t = Next();
                if (!DecorColorGrade.TryParseHexRgb(t.Value, out Vector3 hexRgb))
                    throw new DecorThemeParseException(t.Line, $"invalid hex colour '{t.Value}' for '{field}'");
                return hexRgb;
            }
            return ReadVec3(field);
        }
    }
}
