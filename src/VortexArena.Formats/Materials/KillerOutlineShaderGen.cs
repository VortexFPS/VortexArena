namespace VortexArena.Formats.Materials;

/// <summary>
/// The two passes that light the player who killed you, walls or not: a thin wash over the figure and a crisp line
/// around it. Both are drawn on top of everything with the depth test off.
///
/// <para>A character is a dozen overlapping meshes, and with no depth test every one of them would be blended on
/// top of the others and outlined inside the body. The stencil buffer prevents both. Each pass draws only where the
/// stencil is not yet marked and marks what it draws, so every pixel is blended once. All of the figure's washes run
/// first (<see cref="WashPriority"/>; Godot sorts blended surfaces by priority before distance), which leaves the
/// line only the pixels outside the whole figure.</para>
///
/// <para>Godot 4.6 clears the stencil with the depth buffer each frame, and a shader that reads it has to be in the
/// blended pass, which writing ALPHA puts it in. Such a shader never enters a shadow map either.</para>
/// </summary>
public static class KillerOutlineShaderGen
{
    /// <summary>Above the faded body of the third-person camera (<see cref="SilhouetteFadeShaderGen"/>).</summary>
    public const int WashPriority = 110;
    public const int LinePriority = 111;

    /// <summary>The mark in the stencil. Nothing else in the game uses the stencil buffer.</summary>
    public const int StencilMark = 77;

    /// <summary>Line width in pixels of a 1080-line picture; it scales with the resolution.</summary>
    public const float LineWidth = 3f;

    public static string Code(bool line)
        => "shader_type spatial;\n"
            + "render_mode unshaded, shadows_disabled, fog_disabled, blend_mix, depth_draw_never, depth_test_disabled, cull_disabled;\n"
            + "stencil_mode read, write, compare_not_equal, " + StencilMark + ";\n"
            + "uniform vec4 tint : source_color = vec4(1.0, 0.07, 0.12, 1.0);\n"
            + "uniform float strength = 0.0;\n"
            + "uniform float morph_amount = 0.0;\n"
            + "void vertex() {\n"
            + "    if (morph_amount > 0.0) VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);\n"
            + "    vec4 clip = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n"
            + (line
                // Pushed out along the normal as it appears on screen, by the same number of pixels at any distance.
                ? "    vec2 out_dir = (PROJECTION_MATRIX * vec4(MODELVIEW_NORMAL_MATRIX * NORMAL, 0.0)).xy * VIEWPORT_SIZE;\n"
                  + "    float len = length(out_dir);\n"
                  + "    if (len > 0.0001) clip.xy += out_dir / len * (" + LineWidth.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                  + " * VIEWPORT_SIZE.y / 1080.0) * 2.0 / VIEWPORT_SIZE * clip.w;\n"
                : "")
            + "    POSITION = clip;\n"
            + "}\n"
            + "void fragment() {\n"
            + "    ALBEDO = tint.rgb;\n"
            + "    ALPHA = clamp(strength, 0.0, 1.0) * " + (line ? "0.95" : "0.28") + ";\n"
            + "}\n";
}
