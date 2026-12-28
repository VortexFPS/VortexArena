using Godot;
using VortexArena.Common.Services;
using VortexArena.Game.Client;
using VortexArena.Legacy.Presentation;

namespace VortexArena.Game.Legacy;

/// <summary>
/// Draws the screen blur a stock Xonotic client program asks for (<see cref="LegacyPostProcess"/>): when hurt, if
/// the player turned <c>hud_damage_blur</c> on, and under water. It lies over the 3D view and under the program's
/// own 2D drawing, as DarkPlaces' post-processing does.
///
/// <para>The rectangle is made on the first frame that has a blur: a material that samples the screen costs a copy
/// of the picture each frame just by being in the tree (see <see cref="MotionBlurOverlay"/>).</para>
/// </summary>
public sealed partial class LegacyPostProcessOverlay : CanvasLayer
{
    private static readonly StringName RadiusUniform = "blur_radius", AlphaUniform = "blur_alpha";

    private ShaderMaterial? _material;

    public LegacyPostProcessOverlay()
    {
        Layer = 1;          // the program's 2D drawing is on 5
        Visible = false;
    }

    /// <summary>Once a frame, after the client program ran.</summary>
    public void Tick(ICvarService session)
    {
        using var _scope = FrameProfiler.Scope("legacy.postprocess");
        bool blurred = LegacyPostProcess.ReadBlur(session, out float radius, out float alpha);
        if (blurred)
        {
            ShaderMaterial material = _material ??= Build();
            material.SetShaderParameter(RadiusUniform, radius);
            material.SetShaderParameter(AlphaUniform, alpha);
        }
        CanvasLayerDetach.SetActive(this, blurred);
    }

    private ShaderMaterial Build()
    {
        var material = new ShaderMaterial { Shader = new Shader { Code = ShaderCode } };
        var rect = new ColorRect { Name = "Blur", Material = material, MouseFilter = Control.MouseFilterEnum.Ignore };
        rect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(rect);
        return material;
    }

    // Five more samples in a ring of blur_radius pixels, each weighted by blur_alpha: DarkPlaces' USERVEC1 blur.
    private const string ShaderCode = @"// VortexArena legacy screen blur (r_glsl_postprocess_uservec1).
shader_type canvas_item;
uniform sampler2D screen : hint_screen_texture, filter_linear;
uniform float blur_radius = 0.0;
uniform float blur_alpha = 0.0;

void fragment() {
    vec2 px = SCREEN_PIXEL_SIZE * blur_radius;
    vec3 sum = texture(screen, SCREEN_UV + px * vec2(-0.987688, -0.156434)).rgb;
    sum += texture(screen, SCREEN_UV + px * vec2(-0.156434, -0.891007)).rgb;
    sum += texture(screen, SCREEN_UV + px * vec2( 0.891007, -0.453990)).rgb;
    sum += texture(screen, SCREEN_UV + px * vec2( 0.707107,  0.707107)).rgb;
    sum += texture(screen, SCREEN_UV + px * vec2(-0.453990,  0.891007)).rgb;
    COLOR = vec4((texture(screen, SCREEN_UV).rgb + sum * blur_alpha) / (1.0 + 5.0 * blur_alpha), 1.0);
}
";
}
