using System;
using System.Globalization;
using System.Text;

namespace VortexArena.Engine.Rendering;

/// <summary>
/// Writes the canvas shader of the damage edge effect, one per style so neither pays for the other.
///
/// <para>A pixel in the clear middle ends with an alpha of 0 before anything is sampled: what was on the screen stays
/// there bit for bit. Outside it the blur and the color split start from nothing, so no seam shows. The samples are in
/// a branch, which rules out <c>texture()</c>: it needs derivatives, hence <c>textureLod</c>.</para>
/// </summary>
public static class DamageEdgeShader
{
    public const string ClearRadius = "clear_radius", BlurPx = "blur_px", ChromaPx = "chroma_px", Tint = "tint",
        Hit0 = "hit0", Hit1 = "hit1", Hit2 = "hit2";

    /// <summary>Screen samples per edge pixel. The middle takes none.</summary>
    public const int ChromaticSamples = 9, RadialSamples = 13;

    /// <summary>The shader for a style, or nothing for <see cref="DamageEdgeStyle.Off"/>.</summary>
    public static string Code(DamageEdgeStyle style) => style switch
    {
        DamageEdgeStyle.ChromaticPulse => Build(style, ChromaticBlur(), "vec3(0.62, 0.05, 0.07)", "vec3(0.95, 0.22, 0.18)"),
        DamageEdgeStyle.RadialBlur => Build(style, GaussianBlur(), "vec3(0.50, 0.02, 0.05)", "vec3(1.0, 0.16, 0.12)"),
        _ => "",
    };

    private static string Build(DamageEdgeStyle style, string blur, string tintColor, string arcColor)
    {
        bool chromatic = style == DamageEdgeStyle.ChromaticPulse;
        string thickness = chromatic
            ? $"{F(DamageEdgeMath.CrescentThickness)} * along"
            : F(DamageEdgeMath.ThinArcThickness);
        string fade = chromatic ? "smoothstep(0.0, 0.25, along)" : "along";
        return $@"// VortexArena damage edges, style {(int)style} ({DamageEdgeSettings.StyleCvar}). Generated in C#.
shader_type canvas_item;
render_mode unshaded;
uniform sampler2D screen : hint_screen_texture, repeat_disable, filter_linear;
uniform float {ClearRadius} = {F(DamageEdgeSettings.DefaultRadius)};
uniform float {BlurPx} = 0.0;
{(chromatic ? $"uniform float {ChromaPx} = 0.0;\n" : "")}uniform float {Tint} = 0.0;
// A hit: direction (y down), opacity, cosine of half its width.
uniform vec4 {Hit0} = vec4(0.0);
uniform vec4 {Hit1} = vec4(0.0);
uniform vec4 {Hit2} = vec4(0.0);

float arc(vec2 dir, float r, float aa, vec4 hit) {{
    float along = smoothstep(hit.w, 1.0, dot(dir, hit.xy));
    float room = 1.0 - {ClearRadius};
    float outer = {ClearRadius} + room * {F(DamageEdgeMath.ArcOuter)};
    float inner = outer - room * {thickness};
    float band = smoothstep(inner - aa, inner + aa, r) * (1.0 - smoothstep(outer - aa, outer + aa, r));
    return band * hit.z * {fade};
}}

void fragment() {{
    vec2 p = SCREEN_UV * 2.0 - vec2(1.0);
    float r = length(p);
    float aa = max(fwidth(r), 0.0001);
    if (r <= {ClearRadius}) {{
        COLOR = vec4(0.0);
    }} else {{
        float edge = smoothstep({ClearRadius}, {F(DamageEdgeMath.OuterRadius)}, r);
        vec2 dir = normalize(p / SCREEN_PIXEL_SIZE);
        // Pixels are meant at 1080p, so the effect looks the same at every resolution.
        float scale = clamp(1.0 / (SCREEN_PIXEL_SIZE.y * 1080.0), 0.5, 2.0) * edge;
{blur}
        color = mix(color, {tintColor}, {Tint} * edge);
        float hits = max(arc(dir, r, aa, {Hit0}), max(arc(dir, r, aa, {Hit1}), arc(dir, r, aa, {Hit2})));
        color = mix(color, {arcColor}, hits);
        COLOR = vec4(color, 1.0);
    }}
}}
".Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    // One line of samples towards the middle serves both the blur and the split: each color weighs the same samples
    // around a center of its own, red outwards and blue inwards.
    private static string ChromaticBlur() => $@"        float blur = {BlurPx} * scale;
        float shift = {ChromaPx} * scale;
        float width = max(blur, shift * 0.5) + 0.001;
        vec2 line = dir * SCREEN_PIXEL_SIZE;
        vec3 sum = vec3(0.0);
        vec3 weights = vec3(0.0);
        for (int i = -{ChromaticSamples / 2}; i <= {ChromaticSamples / 2}; i++) {{
            float at = float(i) / {F(ChromaticSamples / 2)} * (blur + shift);
            vec3 w = max(vec3(0.0), vec3(1.0) - abs(vec3(at) - vec3(shift, 0.0, -shift)) / width);
            sum += textureLod(screen, SCREEN_UV + line * at, 0.0).rgb * w;
            weights += w;
        }}
        vec3 color = sum / weights;";

    // The pixel and two rings of six, weighted by a Gaussian whose deviation is half the outer ring's radius.
    private static string GaussianBlur()
    {
        const int perRing = (RadialSamples - 1) / 2;
        float inner = MathF.Exp(-0.5f), outer = MathF.Exp(-2f), total = 1f + perRing * (inner + outer);
        var code = new StringBuilder();
        code.Append($"        vec2 px = SCREEN_PIXEL_SIZE * {BlurPx} * scale;\n");
        code.Append($"        vec3 color = textureLod(screen, SCREEN_UV, 0.0).rgb * {F(1f / total)};\n");
        for (int ring = 1; ring <= 2; ring++)
            for (int i = 0; i < perRing; i++)
            {
                float turn = MathF.Tau * (i + (ring == 1 ? 0.5f : 0f)) / perRing;
                float x = MathF.Cos(turn) * ring * 0.5f, y = MathF.Sin(turn) * ring * 0.5f;
                code.Append($"        color += textureLod(screen, SCREEN_UV + px * vec2({F(x)}, {F(y)}), 0.0).rgb * {F((ring == 1 ? inner : outer) / total)};\n");
            }
        return code.ToString().TrimEnd('\n');
    }

    /// <summary>A float literal: always a dot, never an exponent.</summary>
    private static string F(float v) => v.ToString("0.0######", CultureInfo.InvariantCulture);
}
