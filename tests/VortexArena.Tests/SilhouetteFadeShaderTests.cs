using VortexArena.Formats.Materials;
using Xunit;
using Cull = VortexArena.Formats.Materials.SilhouetteFadeShaderGen.Cull;

namespace VortexArena.Tests;

/// <summary>The depth pass under a fading third-person body. What Godot makes of it is in the class comment.</summary>
public class SilhouetteFadeShaderTests
{
    [Theory]
    [InlineData(Cull.Back, false, "cull_back")]
    [InlineData(Cull.Front, false, "cull_front")]
    [InlineData(Cull.Disabled, false, "cull_disabled")]
    [InlineData(Cull.Disabled, true, "cull_disabled")]
    public void ThePassWritesDepthAndNoColour(Cull cull, bool cutout, string mode)
    {
        string code = SilhouetteFadeShaderGen.Code(cull, cutout);
        string modes = code.Split('\n').Single(line => line.StartsWith("render_mode", StringComparison.Ordinal));
        Assert.Contains("depth_draw_always", modes);
        Assert.Contains("shadows_disabled", modes);
        Assert.Contains(mode, modes);
        Assert.Contains("ALPHA = 0.0;", code);
        Assert.Equal(cutout, code.Contains("discard", StringComparison.Ordinal));
        // Godot 4.6 rebuilds shadow maps for shaders that move with TIME; and prepass alpha would enter them.
        Assert.DoesNotContain("TIME", code);
        Assert.DoesNotContain("depth_prepass_alpha", code);
        Assert.DoesNotContain("ALPHA_SCISSOR_THRESHOLD", code);
        Assert.DoesNotContain("depth_test_disabled", code);
    }

    [Fact]
    public void EveryPartsDepthIsDrawnBeforeAnyPartsColour()
    {
        Assert.True(SilhouetteFadeShaderGen.DepthPriority < SilhouetteFadeShaderGen.ColourPriority);
        Assert.True(SilhouetteFadeShaderGen.ColourPriority < SilhouetteFadeShaderGen.BlendedPriority);
        Assert.InRange(SilhouetteFadeShaderGen.BlendedPriority, -128, 127); // Material.RenderPriority
    }

    [Fact]
    public void TheDepthSitsJustBehindTheSkin()
    {
        // Reversed Z, infinite-ish far plane: z = near / distance, so the bias is a share of the distance.
        float distance = 200f;
        float behind = distance / (1f - SilhouetteFadeShaderGen.DepthBias) - distance;
        Assert.InRange(behind, 0.001f, 0.1f); // thinner than an eyelid
        Assert.Contains("POSITION.z *= 0.9998;", SilhouetteFadeShaderGen.Code(Cull.Back, false));
    }

    [Fact]
    public void ThePassMovesVerticesAsTheSkinShadersDo()
    {
        const string morph = "VERTEX = mix(VERTEX, CUSTOM0.xyz, morph_amount)";
        const string place = "PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0)";
        string depth = SilhouetteFadeShaderGen.Code(Cull.Back, false);
        Assert.Contains(morph, depth);
        Assert.Contains(place, depth);
        foreach (string file in new[] { "PlayerSkinShader.cs", "ForgeSkinShader.cs" })
            Assert.Contains(place, Skin(file));
    }

    [Fact]
    public void SkinsAreSolidAndGlowsAreNot()
    {
        // The whole file, C# included: it holds every variant of the skin shader.
        string skin = Skin("PlayerSkinShader.cs");
        Assert.DoesNotContain("blend_add", skin);
        Assert.False(SilhouetteFadeShaderGen.BlendsByItself("shader_type spatial;\nvoid fragment() {\n  ALBEDO = vec3(1.0);\n}"));
        Assert.Equal(Cull.Back, SilhouetteFadeShaderGen.CullOf("shader_type spatial;"));
        Assert.Equal(0f, SilhouetteFadeShaderGen.CutoffOf("shader_type spatial;"));
        Assert.True(SilhouetteFadeShaderGen.CutoffOf(skin) > 0f, "PlayerSkinShader's cut-out test changed: update CutoffOf");

        Assert.True(SilhouetteFadeShaderGen.BlendsByItself("shader_type spatial;\nrender_mode blend_add;\n"));
        Assert.True(SilhouetteFadeShaderGen.BlendsByItself("void fragment() {\n  ALPHA = 0.5;\n}"));
        Assert.True(SilhouetteFadeShaderGen.BlendsByItself("void fragment() {\n  ALPHA *= 0.5;\n}"));
        Assert.False(SilhouetteFadeShaderGen.BlendsByItself("// ALPHA = 0.5;\nvoid fragment() { if (ALPHA == 1.0) {} }"));
        // Hair with soft edges is mostly solid and hides what is behind it.
        Assert.False(SilhouetteFadeShaderGen.BlendsByItself("ALPHA = cover;\nALPHA_SCISSOR_THRESHOLD = 0.2;"));
        Assert.True(SilhouetteFadeShaderGen.CutoffOf("ALPHA = cover;\nALPHA_SCISSOR_THRESHOLD = 0.2;") > 0f);
        Assert.True(SilhouetteFadeShaderGen.CutoffOf("if (texture(albedo_tex, UV).a < 0.4) discard;") > 0f);
    }

    // The test project cannot load Godot's types, so the game's shaders are read as text.
    private static string Skin(string file)
        => File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "loaders", file));
}
