using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Godot;

namespace VortexArena.Game.Decor;

public static partial class EditorDecorShader
{
    // The full shader draws every finish of every style, and each pixel carried the registers and texture reads of all
    // of them. The switches of a material never change once a map is decorated, so its shader is written again with
    // those switches as constants and the compiler drops what this material does not use.
    private static readonly Regex Switch = new(@"^uniform (bool|int) (\w+)(?: = (\w+))?;[^\n]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // Every shader costs a map about 0.14 s to load. Keep per-count uniforms dynamic when non-zero;
    // paving is specialised per active pattern (~1-2 per map) so floor/ceiling shaders drop the 13 unused
    // paving branches (including the 9-tap Voronoi loop) and lower 4K fragment register pressure.
    private static readonly HashSet<string> Counts = ["jamb_count", "capture_count", "natural"];

    private static readonly Dictionary<string, Shader> ExactShaders = new();

    // Read once for each full shader. Searching the whole text for every material took a map a second or two to load.
    private static readonly Dictionary<Shader, (string Code, (bool Flag, string Name, StringName Param, string Preset)[] Switches)> WholeShaders = new();
    private static readonly StringName WholeMeta = "decor_whole";

    /// <summary>Number of different shaders the decorated maps of this session needed.</summary>
    internal static int ExactCount => ExactShaders.Count;

    /// <summary>Give <paramref name="mat"/> the shader for exactly its own switches. Call it when they are all set.</summary>
    internal static void Specialise(ShaderMaterial mat)
    {
        if (mat.HasMeta(WholeMeta)) return;
        Shader whole = mat.Shader;
        if (whole != FixedLitInstance && whole != LitInstance && whole != DoubleSidedLitInstance) return;
        if (!WholeShaders.TryGetValue(whole, out var text))
        {
            string all = whole.Code;
            var found = new List<(bool, string, StringName, string)>();
            foreach (Match m in Switch.Matches(all))
                found.Add((m.Groups[1].Value == "bool", m.Groups[2].Value, m.Groups[2].Value, m.Groups[3].Value));
            WholeShaders[whole] = text = (all, found.ToArray());
        }
        var values = new Dictionary<string, string>(text.Switches.Length);
        foreach (var (flag, name, param, preset) in text.Switches)
        {
            Variant set = mat.GetShaderParameter(param);
            values[name] = set.VariantType == Variant.Type.Nil ? preset
                : flag ? (set.AsBool() ? "true" : "false") : set.AsInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        string Value(string name, string preset) => values.TryGetValue(name, out string? value) ? value : preset;
        float FloatParam(StringName param, float fallback)
        {
            Variant v = mat.GetShaderParameter(param);
            return v.VariantType == Variant.Type.Nil ? fallback : (float)v.AsDouble();
        }
        // Derive compile-time dead-fetch guards for fully covered procedural skins (zero pixel change).
        float finishDetail = FloatParam(FinishDetailParam, 0f);
        float alphaCutoff = FloatParam(AlphaCutoffParam, 0f);
        float normalStrength = FloatParam(NormalStrengthParam, 0f);
        float glowEnergy = FloatParam(GlowEnergyParam, 0f);
        bool fullCover = Value("vertex_tint", "false") == "false"
            && Value("has_material_set", "false") == "true"
            && Value("overlay_mode", "0") == "0"
            && alphaCutoff <= 0f
            && Value("use_triplanar_overlays", "false") == "true"
            && Value("use_world_mask", "false") == "false"
            && (Value("natural", "0") != "0" || (Value("finish_family", "0") != "0" && finishDetail >= 0.55f));
        values["full_material_cover"] = fullCover ? "true" : "false";
        values["has_normal_map"] = (!fullCover && normalStrength > 1e-4f) ? "true" : "false";
        values["has_glow_map"] = (!fullCover && glowEnergy > 1e-4f) ? "true" : "false";

        bool coated = Value("layer0_enabled", "false") == "true" || Value("layer1_enabled", "false") == "true" || Value("layer2_enabled", "false") == "true";
        bool Open(string name, string value) => Counts.Contains(name) ? value != "0"
            : coated && name.StartsWith("layer", System.StringComparison.Ordinal) && (name.EndsWith("_enabled", System.StringComparison.Ordinal) || name.EndsWith("_blend_mode", System.StringComparison.Ordinal));
        var key = new StringBuilder(whole == FixedLitInstance ? "f" : whole == LitInstance ? "l" : "d");
        foreach (var (_, name, _, _) in text.Switches)
            key.Append(' ').Append(name).Append('=').Append(Open(name, values[name]) ? "?" : values[name]);
        string id = key.ToString();
        if (!ExactShaders.TryGetValue(id, out var shader))
        {
            string exact = Switch.Replace(text.Code, m =>
            {
                string name = m.Groups[2].Value;
                return Open(name, values[name]) ? m.Value : $"const {m.Groups[1].Value} {name} = {values[name]};";
            });
            // The surface works out its own constant light and the room it mirrors, for less than the engine's general
            // code. With no light but the baked one there are no highlights to draw either.
            string less = Value("baked_light", "false") == "true" ? "ambient_light_disabled, specular_disabled"
                : Value("own_ambient", "false") == "true" ? "ambient_light_disabled" : "";
            if (less.Length != 0)
                exact = exact.Replace("depth_draw_opaque;\n", $"depth_draw_opaque, {less};\n#define DECOR_OWN_AMBIENT\n");
            ExactShaders[id] = shader = new Shader { Code = exact };
        }
        mat.SetMeta(WholeMeta, whole);
        mat.Shader = shader;
    }

    /// <summary>Return <paramref name="mat"/> to the shader that reads its switches while it draws.</summary>
    internal static void Generalise(ShaderMaterial mat)
    {
        if (!mat.HasMeta(WholeMeta)) return;
        mat.Shader = (Shader)mat.GetMeta(WholeMeta);
        mat.RemoveMeta(WholeMeta);
    }
}
