namespace VortexArena.Formats.Materials;

/// <summary>
/// The depth-only pass that makes a faded player read as one flat cut-out.
///
/// <para>Godot 4.6 moves every surface of an instance with <c>Transparency &gt; 0</c> into its alpha list
/// (render_forward_clustered.cpp, <c>fade_alpha &lt; FADE_ALPHA_PASS_THRESHOLD</c>) and turns depth writes off for
/// it (scene_shader_forward_clustered.cpp, <c>DEPTH_DRAW_OPAQUE</c>). With no depth, every layer of a character
/// blends over the one behind it: eyelids through the head, the far arm through the chest. This pass writes the
/// depth of the whole character first and no colour, so afterwards only the nearest surface at each pixel passes
/// the depth test and is blended once.</para>
///
/// <para>The alpha list is sorted by material priority before distance, so all of a character's meshes finish
/// <see cref="DepthPriority"/> before any of them starts <see cref="ColourPriority"/>. Both lie above everything
/// else in the game, so rockets, smoke and water behind the player are already in the picture when it is blended
/// over them. The pass never enters a shadow map (it reads as alpha), and uses neither TIME nor a displaced
/// shadow vertex.</para>
/// </summary>
public static class SilhouetteFadeShaderGen
{
    /// <summary>The depth pass of every part of the character.</summary>
    public const int DepthPriority = 100;
    /// <summary>The character's ordinary materials.</summary>
    public const int ColourPriority = 101;
    /// <summary>Parts that were see-through to begin with (glows, additive trims): blended last, never in depth.</summary>
    public const int BlendedPriority = 102;

    /// <summary>How much further away the written depth is than the surface, as a share of its distance.
    /// The colour pass may round differently (StandardMaterial3D has its own vertex code) and must not lose to
    /// the surface's own depth. Under a tenth of a unit at any chase distance, so no inner layer gets through.</summary>
    public const float DepthBias = 0.0002f;

    public enum Cull { Back, Front, Disabled }

    /// <summary>The source for one culling mode, optionally with the alpha cut-out of the material it stands for.</summary>
    public static string Code(Cull cull, bool cutout)
    {
        string mode = cull switch { Cull.Front => "cull_front", Cull.Disabled => "cull_disabled", _ => "cull_back" };
        return "shader_type spatial;\n"
            + "render_mode unshaded, shadows_disabled, fog_disabled, blend_mix, depth_draw_always, " + mode + ";\n"
            + "uniform float morph_amount = 0.0;\n"
            + (cutout
                ? "uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;\n"
                  + "uniform float cutoff = 0.5;\nuniform float cutout_alpha = 1.0;\n"
                : "")
            + "void vertex() {\n"
            // The same arithmetic as PlayerSkinShader, ForgeSkinShader and Md3MorphShader, so the depths agree.
            + "    if (morph_amount > 0.0) VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount);\n"
            + "    POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n"
            // Reversed Z: a smaller z is further away.
            + "    POSITION.z *= " + (1f - DepthBias).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + ";\n"
            + "}\n"
            + "void fragment() {\n"
            + (cutout ? "    if (texture(albedo_tex, UV).a * cutout_alpha < cutoff) discard;\n" : "")
            + "    ALBEDO = vec3(0.0);\n"
            + "    ALPHA = 0.0;\n"
            + "}\n";
    }

    /// <summary>The culling a spatial shader asks for. A shader that says nothing culls back faces.</summary>
    public static Cull CullOf(string code)
        => code.Contains("cull_disabled", System.StringComparison.Ordinal) ? Cull.Disabled
         : code.Contains("cull_front", System.StringComparison.Ordinal) ? Cull.Front : Cull.Back;

    /// <summary>The texture alpha below which a skin shader leaves a hole, 0 when it has none.</summary>
    public static float CutoffOf(string code)
    {
        // Player Forge hair: soft edges, solid from a little above its scissor threshold.
        if (code.Contains("ALPHA_SCISSOR_THRESHOLD", System.StringComparison.Ordinal)) return 0.4f;
        // PlayerSkinShader's cut-out skins.
        return code.Contains("texture(albedo_tex, UV).a < 0.4", System.StringComparison.Ordinal) ? 0.4f : 0f;
    }

    /// <summary>Whether a shader's own surfaces are blended, so they have no place in the character's depth.</summary>
    public static bool BlendsByItself(string code)
    {
        if (code.Contains("blend_add", System.StringComparison.Ordinal) || code.Contains("blend_sub", System.StringComparison.Ordinal)
            || code.Contains("blend_mul", System.StringComparison.Ordinal) || code.Contains("blend_premul_alpha", System.StringComparison.Ordinal))
            return true;
        if (code.Contains("ALPHA_SCISSOR_THRESHOLD", System.StringComparison.Ordinal))
            return false;
        // Comments in the skin shaders discuss ALPHA at length; only an assignment outside one counts.
        foreach (string raw in code.Split('\n'))
        {
            string line = raw;
            int comment = line.IndexOf("//", System.StringComparison.Ordinal);
            if (comment >= 0) line = line[..comment];
            line = line.Trim();
            if (line.StartsWith("ALPHA", System.StringComparison.Ordinal) && line[5..].TrimStart() is { Length: > 1 } rest
                && (rest[0] == '=' && rest[1] != '=' || rest[1] == '=' && rest[0] is '*' or '+' or '-'))
                return true;
        }
        return false;
    }
}
